namespace GemTrace;

public class Mod : BasicMod
{
    public Mod() : base() => Setup("GemTrace", new PatchClass(this));

    internal static void Log(string message) => ModManager.Log($"[GemTrace] {message}", ModManager.LogLevel.Info);
}

public class Settings
{
    /// <summary>Character names to trace (no '+'). Nobody else is ever logged; empty = trace nobody.</summary>
    public List<string> Players { get; set; } = new();

    /// <summary>How often the summary line is written: credited kills vs gem rolls reached, per traced character.</summary>
    public int SummaryMinutes { get; set; } = 5;
}

[HarmonyPatch]
public class PatchClass(BasicMod mod, string settingsName = "Settings.json") : BasicPatch<Settings>(mod, settingsName)
{
    internal static Settings Current => Settings ?? new Settings();

    public override Task OnWorldOpen()
    {
        Settings = SettingsContainer?.Settings ?? new Settings();
        Trace.Start(Current.SummaryMinutes);
        Mod.Log($"Ready. Tracing: {string.Join(", ", Current.Players)}. Read-only; changes nothing.");
        return base.OnWorldOpen();
    }

    public override void Stop()
    {
        Trace.Stop();
        Mod.Log("Stopped.");
        base.Stop();
    }

    internal static bool IsTraced(Player? p) =>
        p != null && Current.Players.Any(n => string.Equals(n, p.Name.TrimStart('+'), StringComparison.OrdinalIgnoreCase));
}
