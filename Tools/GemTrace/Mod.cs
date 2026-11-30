namespace GemTrace;

/// <summary>GemTrace: a read-only diagnostic mod that traces the school gem path for the characters in Settings.json.</summary>
public class Mod : BasicMod
{
    /// <summary>Registers the mod with ACE.Shared under the name GemTrace.</summary>
    public Mod() : base() => Setup("GemTrace", new PatchClass(this));

    /// <summary>Writes one [GemTrace] line to the server log at Info.</summary>
    /// <param name="message">The line.</param>
    internal static void Log(string message) => ModManager.Log($"[GemTrace] {message}", ModManager.LogLevel.Info);
}

/// <summary>Settings.json: who is traced and how often the summary is written.</summary>
public class Settings
{
    /// <summary>Character names to trace (no '+'). Nobody else is ever logged; empty = trace nobody.</summary>
    public List<string> Players { get; set; } = new();

    /// <summary>How often the summary line is written: credited kills vs gem rolls reached, per traced character.</summary>
    public int SummaryMinutes { get; set; } = 5;
}

/// <summary>The mod's lifecycle (ACE.Shared BasicPatch): loads Settings.json and starts and stops the trace.</summary>
[HarmonyPatch]
public class PatchClass(BasicMod mod, string settingsName = "Settings.json") : BasicPatch<Settings>(mod, settingsName)
{
    /// <summary>The loaded settings, or the defaults (trace nobody) before they load.</summary>
    internal static Settings Current => Settings ?? new Settings();

    /// <summary>Loads the settings and starts the trace once the world is open.</summary>
    /// <returns>The base task.</returns>
    public override Task OnWorldOpen()
    {
        Settings = SettingsContainer?.Settings ?? new Settings();
        Trace.Start(Current.SummaryMinutes);
        Mod.Log($"Ready. Tracing: {string.Join(", ", Current.Players)}. Read-only; changes nothing.");
        return base.OnWorldOpen();
    }

    /// <summary>Stops the trace (writing a last summary) when the mod is disabled or the server stops.</summary>
    public override void Stop()
    {
        Trace.Stop();
        Mod.Log("Stopped.");
        base.Stop();
    }

    /// <summary>Is this player one of the characters named in Settings.json (compared without an admin's '+')?</summary>
    /// <param name="p">The player, or null.</param>
    /// <returns>True for a traced character.</returns>
    internal static bool IsTraced(Player? p) => p?.Name != null && IsTracedName(p.Name.TrimStart('+'));

    /// <summary>Is this name (without '+') one of the characters in Settings.json? Null-safe: it runs outside the hooks'
    /// exception wrapper, on hot paths, so a missing or null list traces nobody instead of throwing.</summary>
    /// <param name="name">The character name without a leading '+'.</param>
    /// <returns>True for a traced character.</returns>
    internal static bool IsTracedName(string? name)
    {
        var players = Current.Players;
        if (name == null || players == null) return false;
        foreach (var n in players)   // a plain loop: no closure or delegate on this hot path
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Is anyone traced at all? The hot-path hooks return at once when not (the default: an empty list).</summary>
    internal static bool AnyTraced => Current.Players is { Count: > 0 };
}
