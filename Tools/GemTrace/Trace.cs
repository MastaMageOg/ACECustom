namespace GemTrace;

/// <summary>
/// Read-only hooks around the school gem path for the traced characters. Every hook only reads and logs; none changes an
/// argument, a result or any game state, and each is wrapped so a fault here can never reach the game code.
///
///   KILL    TriuneEarning.OnCreatureKilled (postfix): a kill by a traced character (the top damager) that passed its death-side
///           checks (its week count was taken); the own-tier check comes later, on the player's thread.
///   GEM     SchoolGems.AddToCorpse (prefix + postfix): a roll left gems in his corpse - one line with every check's value.
///           An eligible roll that misses logs nothing (counted in the summary); a check that stops the roll logs BLOCKED
///           (the first 3 of each reason, then only counts).
///   OPEN    Corpse.Open (postfix): only when his own corpse holds a gem, or a gem made there is MISSING.
///   PICKUP  SchoolGems.CrumbleOnPickup (postfix): a school gem taken from a corpse - crumbled or not (the pickup itself
///           can still fail after this check, e.g. a full pack).
///   USE     SchoolGems.TryUse (postfix): a school gem used - the count after.
///   GONE    WorldObject.Destroy (prefix): a gem the traced character earned is destroyed, or a corpse is destroyed with one inside.
///   SUMMARY every N minutes: credited kills vs rolls reached vs gems made, and credited kills that never reached the roll.
/// </summary>
[HarmonyPatch]
internal static class Trace
{
    private static readonly HashSet<uint> GemWcids = new() { 777700052, 777700057, 777700062, 777700067 };
    private const char Sep = '\u0001';

    private sealed class Counts
    {
        public int Kills, Rolls, Eligible, Gems, Opens, OpensWithGem, Never;
        public double Expected;   // sum of the per-kill chances over eligible rolls (one school each)
        public readonly ConcurrentDictionary<string, int> Blocked = new();
    }
    private static readonly ConcurrentDictionary<string, Counts> PerPlayer = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Victim guid -> (who, when, victim name): credited kills waiting to reach the roll.</summary>
    private static readonly ConcurrentDictionary<uint, (string Who, DateTime At, string Victim)> Pending = new();

    /// <summary>Corpse guid -> gem guids put in it for a traced character (to tell later if a gem went missing).</summary>
    private static readonly ConcurrentDictionary<uint, (string Who, uint[] Gems)> GemCorpses = new();

    private static Timer? summary;

    /// <summary>Starts the summary timer and writes the one-time report of other patches on the gem path.</summary>
    /// <param name="minutes">Minutes between summary lines, held to 1-120.</param>
    internal static void Start(int minutes)
    {
        var period = TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 120));
        summary = new Timer(_ => Safe(WriteSummary), null, period, period);
        Safe(ReportOtherPatches);
    }

    /// <summary>Once at start: every Harmony patch any mod has on the gem path, by owner - so another mod that skips or
    /// changes these methods shows up by name.</summary>
    private static void ReportOtherPatches()
    {
        var targets = new (Type Type, string Name)[]
        {
            (typeof(SchoolGems), nameof(SchoolGems.AddToCorpse)), (typeof(Creature), "GenerateTreasure"), (typeof(Creature), "CreateCorpse"),
            (typeof(Container), nameof(Container.TryAddToInventory)), (typeof(TriuneEarning), nameof(TriuneEarning.OnCreatureKilled)),
            (typeof(Corpse), nameof(Corpse.Open)), (typeof(SchoolGems), nameof(SchoolGems.TryUse)), (typeof(SchoolGems), nameof(SchoolGems.CrumbleOnPickup)),
        };
        foreach (var (type, name) in targets)
            foreach (var m in AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name))
            {
                var info = Harmony.GetPatchInfo(m);
                var owners = info == null ? "none" : string.Join(", ", info.Owners.Distinct());
                Mod.Log($"PATCHES on {type.Name}.{name}({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))}): {owners}");
            }
    }

    /// <summary>Stops the summary timer and writes a last summary.</summary>
    internal static void Stop()
    {
        summary?.Dispose();
        summary = null;
        Safe(WriteSummary);
    }

    /// <summary>The counters of one traced character, made on first use.</summary>
    /// <param name="who">The character name without '+'.</param>
    /// <returns>That character's counters.</returns>
    private static Counts For(string who) => PerPlayer.GetOrAdd(who, _ => new Counts());

    /// <summary>A character's name as Settings.json names it (an admin's '+' removed).</summary>
    /// <param name="p">The player.</param>
    /// <returns>The name without a leading '+'.</returns>
    private static string Who(Player p) => p.Name.TrimStart('+');

    /// <summary>Runs a hook body; any exception is logged and swallowed so it never reaches game code.</summary>
    /// <param name="a">The hook body.</param>
    private static void Safe(Action a)
    {
        try { a(); }
        catch (Exception ex) { Mod.Log($"hook error (ignored, game unaffected): {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The school gems in a container, as name#guid, comma separated (empty when none).</summary>
    /// <param name="c">The container (a corpse).</param>
    /// <returns>The list text.</returns>
    private static string Gems(Container c) =>
        string.Join(",", c.Inventory.Values.Where(i => GemWcids.Contains(i.WeenieClassId)).Select(i => $"{i.Name}#0x{i.Guid.Full:X8}"));

    // ---- KILL ----------------------------------------------------------------------------------------------------------

    /// <summary>KILL: counts a kill OnCreatureKilled took (TriuneWeekKillsAtDeath set) for a traced top damager (or pet owner); remembers
    /// it until its gem roll is seen.</summary>
    /// <param name="victim">The creature that died.</param>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(TriuneEarning), nameof(TriuneEarning.OnCreatureKilled))]
    public static void KillPost(Creature victim)
    {
        // every death passes through here: nothing is allocated unless someone is traced and the kill was counted
        // (OnCreatureKilled sets TriuneWeekKillsAtDeath only once every one of its checks passed)
        if (!PatchClass.AnyTraced || victim == null || victim is Player || !victim.TriuneWeekKillsAtDeath.HasValue) return;
        Safe(() =>
        {
            var p = victim.DamageHistory?.TopDamager?.TryGetPetOwnerOrAttacker() as Player;
            if (!PatchClass.IsTraced(p)) return;
            Interlocked.Increment(ref For(Who(p!)).Kills);
            Pending[victim.Guid.Full] = (Who(p!), DateTime.UtcNow, victim.Name);
        });
    }

    // ---- ROLL ----------------------------------------------------------------------------------------------------------

    /// <summary>ROLL, before: for a traced corpse owner or credited killer, evaluates the checks AddToCorpse makes, counts the
    /// roll as eligible or blocked (first failing check) and hands the details to the postfix.</summary>
    /// <param name="victim">The creature whose corpse is being filled.</param>
    /// <param name="corpse">The corpse (null for a no-corpse death).</param>
    /// <param name="__state">Out: who, block reason (empty = eligible) and the detail line; null when not traced.</param>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(SchoolGems), nameof(SchoolGems.AddToCorpse))]
    public static void RollPre(Creature victim, Corpse corpse, out string? __state)
    {
        __state = null;
        // every corpse on the server passes through here: no work at all unless someone is traced
        if (!PatchClass.AnyTraced || victim == null || victim is Player) return;
        string? state = null;
        Safe(() =>
        {
            // the drop goes to the corpse's KillerId (read first, it is cheap); only when that is not a traced player is the
            // damage history's top damager (who got the kill credit) read, to catch a corpse that went to someone else
            var owner = corpse?.KillerId is uint k ? PlayerManager.GetOnlinePlayer(new ObjectGuid(k)) : null;
            var credited = PatchClass.IsTraced(owner) ? owner : victim.DamageHistory?.TopDamager?.TryGetPetOwnerOrAttacker() as Player;
            var p = PatchClass.IsTraced(owner) ? owner : PatchClass.IsTraced(credited) ? credited : null;
            if (p == null) return;

            // only Zone Control T11+ kills can roll a gem: other corpses are not counted (they would swamp the counts)
            var killTier = TierRewardScale.KillTier(victim);
            if (killTier < TriuneEarning.DripMinTier) return;

            var who = Who(p);
            Pending.TryRemove(victim.Guid.Full, out _);
            Interlocked.Increment(ref For(who).Rolls);

            var cfg = TriuneEarning.Current;
            var row = cfg.Tiers.FirstOrDefault(r => r.Tier == killTier);
            var killsBefore = victim.TriuneWeekKillsAtDeath ?? TriuneEarning.WeekKills(p, cfg);
            var chance = row == null ? 0.0 : TriuneEarning.GemChance(row, killsBefore);
            var floor = TriuneEarning.GemFloor(cfg, killTier);
            var ceiling = TriuneEarning.GemCeiling(cfg, killTier);
            var schools = string.Join(" ", SchoolGems.Schools.Select(s =>
            {
                var pow = SchoolGems.Power(p, s);
                return $"{s.Name}={pow}{(SchoolGems.Qualifies(pow, floor, ceiling) ? "*" : "")}";
            }));

            // the same checks AddToCorpse makes, in its order: the first one that fails is why no gem can drop
            string? block =
                corpse == null ? "no corpse"
                : corpse.KillerId == null ? "corpse has no KillerId"
                : !cfg.GemsEnabled || !SchoolGems.GemsDropAt(cfg, killTier) ? "gems off at this tier"
                : row == null || row.Points <= 0 ? "no tier row / 0 points"
                : !BountyManager.PaysBounty(victim) ? "kill pays no XP/lum"
                : owner == null ? "corpse owner offline"
                : !PatchClass.IsTraced(owner) ? "corpse owner is another player"
                : p.IsLoggingOut || p.IsMule || p.IsOlthoiPlayer ? "logging out / mule / olthoi"
                : AugMove.AwaitsMove(p) ? "aug move pending"
                : TierRewardScale.OwnTier(p) != killTier ? $"own tier {TierRewardScale.OwnTier(p)} != kill tier {killTier}"
                : !(chance > 0) ? "chance 0 (weekly band)"
                : !SchoolGems.Schools.Any(s => SchoolGems.Qualifies(SchoolGems.Power(p, s), floor, ceiling)) ? "no school in range"
                : null;
            var qualifying = block == null ? SchoolGems.Schools.Count(s => SchoolGems.Qualifies(SchoolGems.Power(p, s), floor, ceiling)) : 0;
            var c = For(who);
            if (block == null)
            {
                Interlocked.Increment(ref c.Eligible);
                lock (c) c.Expected += chance * qualifying;
            }
            else
                c.Blocked.AddOrUpdate(block, 1, (_, n) => n + 1);

            var sb = new StringBuilder();
            sb.Append(block == null ? "ELIGIBLE " : $"BLOCKED ({block}) ");
            sb.Append($"{who} victim={victim.Name} 0x{victim.Guid.Full:X8}");
            sb.Append($" corpse={(corpse == null ? "NULL" : $"0x{corpse.Guid.Full:X8}")} corpseKiller={(corpse?.KillerId is uint kk ? $"0x{kk:X8}" : "NULL")}");
            sb.Append($" ownerIsTraced={PatchClass.IsTraced(owner)} creditedIsTraced={PatchClass.IsTraced(credited)}");
            sb.Append($" gemsOn={cfg.GemsEnabled} dripOn={cfg.DripEnabled} dropsAt={SchoolGems.GemsDropAt(cfg, killTier)}");
            sb.Append($" killTier={killTier} ownTier={TierRewardScale.OwnTier(p)} points={row?.Points.ToString() ?? "NOROW"}");
            sb.Append($" paysBounty={BountyManager.PaysBounty(victim)} mule={p.IsMule} loggingOut={p.IsLoggingOut} awaitsMove={AugMove.AwaitsMove(p)}");
            sb.Append($" killsBefore={killsBefore:0} (atDeath={(victim.TriuneWeekKillsAtDeath.HasValue ? "y" : "n")}) chance={chance:0.000000}");
            sb.Append($" range=[{floor},{ceiling}) {schools} (*=rolls)");
            sb.Append($" corpseItems={corpse?.Inventory.Count.ToString() ?? "-"}");
            // who | block reason ("" = eligible) | the line - passed whole, so a name with a space is never split
            state = who + Sep + (block ?? "") + Sep + sb.ToString();
        });
        __state = state;
    }

    /// <summary>ROLL, after: logs GEM when a school gem is now in the corpse, or the first 3 BLOCKED lines per reason;
    /// an eligible roll that missed is only counted.</summary>
    /// <param name="victim">The creature whose corpse was filled.</param>
    /// <param name="corpse">The corpse (null for a no-corpse death).</param>
    /// <param name="__state">What the prefix handed over; null when not traced.</param>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(SchoolGems), nameof(SchoolGems.AddToCorpse))]
    public static void RollPost(Creature victim, Corpse corpse, string? __state)
    {
        if (__state == null) return;   // not traced: nothing allocated
        Safe(() =>
        {
        var gems = corpse == null ? new List<WorldObject>()
            : corpse.Inventory.Values.Where(i => GemWcids.Contains(i.WeenieClassId)).ToList();
        var parts = __state.Split(Sep);
        if (parts.Length != 3) return;
        var (who, reason, line) = (parts[0], parts[1], parts[2]);
        if (gems.Count > 0)
        {
            // the roll left gems in the corpse: one line for this roll (everything else is in the summary)
            Interlocked.Add(ref For(who).Gems, gems.Count);
            GemCorpses[corpse!.Guid.Full] = (who, gems.Select(g => g.Guid.Full).ToArray());
            Mod.Log($"GEM {line} -> {string.Join(",", gems.Select(g => $"{g.Name}#0x{g.Guid.Full:X8} earner=0x{(g.AllowedActivator ?? 0):X8} tier={g.GetProperty(PropertyInt.EarnedGemTier)}"))}");
        }
        else if (reason.Length > 0)
        {
            // a check stopped the roll: the first 3 of each reason in full, then only the count in the summary
            if (For(who).Blocked.TryGetValue(reason, out var n) && n <= 3)
                Mod.Log(line);
        }
        // eligible and the roll missed: nothing here (the summary carries the count and the expected gems)
        });
    }

    // ---- OPEN ----------------------------------------------------------------------------------------------------------

    /// <summary>OPEN: when a traced character opens their own corpse, logs its gems if it holds one, or MISSING when a gem
    /// made there is no longer in it.</summary>
    /// <param name="__instance">The corpse.</param>
    /// <param name="player">Who opened it.</param>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(Corpse), nameof(Corpse.Open), new[] { typeof(Player) })]
    public static void OpenPost(Corpse __instance, Player player)
    {
        if (__instance == null || !PatchClass.IsTraced(player)) return;   // runs for every corpse open: filter before any allocation
        Safe(() =>
        {
            // a refused open (someone else has it open) leaves the viewer unchanged: only his own, real opens count
            if (__instance.KillerId != player.Guid.Full || __instance.Viewer != player.Guid.Full) return;
            var c = For(Who(player));
            Interlocked.Increment(ref c.Opens);
            var gems = Gems(__instance);
            if (gems.Length > 0) Interlocked.Increment(ref c.OpensWithGem);
            if (GemCorpses.TryGetValue(__instance.Guid.Full, out var made))
            {
                var missing = made.Gems.Where(g => !__instance.Inventory.ContainsKey(new ObjectGuid(g))).ToList();
                Mod.Log($"OPEN {Who(player)} corpse=0x{__instance.Guid.Full:X8} items={__instance.Inventory.Count} gems=[{gems}]"
                    + (missing.Count > 0 ? $" MISSING {string.Join(",", missing.Select(g => $"0x{g:X8}"))} (made here, not in the corpse now)" : ""));
            }
            else if (gems.Length > 0)
                Mod.Log($"OPEN {Who(player)} corpse=0x{__instance.Guid.Full:X8} items={__instance.Inventory.Count} gems=[{gems}] (not seen at the roll)");
        });
    }

    // ---- PICKUP / USE --------------------------------------------------------------------------------------------------

    /// <summary>PICKUP: logs a traced character picking up a school gem, and whether it crumbled.</summary>
    /// <param name="player">Who picked it up.</param>
    /// <param name="item">The item picked up.</param>
    /// <param name="itemRootOwner">Where it came from (null = the ground).</param>
    /// <param name="__result">True when the gem crumbled.</param>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(SchoolGems), nameof(SchoolGems.CrumbleOnPickup))]
    public static void PickupPost(Player player, WorldObject item, Container itemRootOwner, bool __result) => Safe(() =>
    {
        if (!PatchClass.IsTraced(player) || item == null || !GemWcids.Contains(item.WeenieClassId)) return;
        Mod.Log($"PICKUP {Who(player)} {item.Name}#0x{item.Guid.Full:X8} from={itemRootOwner?.Name ?? "?"} 0x{(itemRootOwner?.Guid.Full ?? 0):X8} crumbled={__result}");
    });

    /// <summary>USE: logs a traced character using a school gem and the school's count after.</summary>
    /// <param name="player">Who used it.</param>
    /// <param name="gem">The gem.</param>
    /// <param name="__result">True when TryUse handled the gem.</param>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(SchoolGems), nameof(SchoolGems.TryUse))]
    public static void UsePost(Player player, WorldObject gem, bool __result) => Safe(() =>
    {
        if (!PatchClass.IsTraced(player) || gem == null) return;
        var s = SchoolGems.ForGem(gem.WeenieClassId);
        Mod.Log($"USE {Who(player)} {gem.Name}#0x{gem.Guid.Full:X8} stamped={SchoolGems.Stamp(gem) != null} handled={__result} {(s == null ? "" : $"{s.Name} now {SchoolGems.Total(player, s)}")}");
    });

    // ---- GONE ----------------------------------------------------------------------------------------------------------

    /// <summary>GONE: logs a corpse destroyed with a traced character's gem still inside, or a gem they earned being destroyed
    /// (with the calling methods). Every other object returns after one type or weenie class check.</summary>
    /// <param name="__instance">The object being destroyed.</param>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(WorldObject), nameof(WorldObject.Destroy))]
    public static void DestroyPre(WorldObject __instance)
    {
        // every object on the server passes through here: the cheap filter runs before any allocation
        if (__instance == null || __instance.IsDestroyed) return;   // a repeat Destroy returns early in the original too
        if (__instance is Corpse) { if (!GemCorpses.ContainsKey(__instance.Guid.Full)) return; }   // lock-free read
        else if (!GemWcids.Contains(__instance.WeenieClassId)) return;
        Safe(() =>
        {
            if (__instance is Corpse c)
            {
                if (!GemCorpses.TryRemove(c.Guid.Full, out var made)) return;
                var left = c.Inventory.Values.Where(i => made.Gems.Contains(i.Guid.Full)).ToList();
                if (left.Count > 0)
                    Mod.Log($"GONE {made.Who} corpse=0x{c.Guid.Full:X8} destroyed (rot/unload) with its gem still inside: {string.Join(",", left.Select(g => $"{g.Name}#0x{g.Guid.Full:X8}"))}");
                return;
            }
            // "Earned by <name>." as SchoolGems.AddToCorpse writes it - an admin's name keeps its '+'
            var earnedBy = __instance.GetProperty(PropertyString.LongDesc) ?? "";
            if (!earnedBy.StartsWith("Earned by ", StringComparison.Ordinal) || !earnedBy.EndsWith(".", StringComparison.Ordinal)) return;
            var name = earnedBy.Substring(10, earnedBy.Length - 11).TrimStart('+');
            if (!PatchClass.IsTracedName(name)) return;
            var where = __instance.Container != null ? $"in {__instance.Container.Name} 0x{__instance.Container.Guid.Full:X8}" : "not in a container";
            var self = typeof(Trace).Assembly;
            var stack = string.Join(" < ", new System.Diagnostics.StackTrace(false).GetFrames()
                .Select(f => f.GetMethod()).Where(m => m != null && m.DeclaringType?.Assembly != self).Take(6).Select(m => m!.Name));
            Mod.Log($"GONE gem {__instance.Name}#0x{__instance.Guid.Full:X8} ({earnedBy}) destroyed {where}; called from {stack}");
        });
    }

    // ---- SUMMARY -------------------------------------------------------------------------------------------------------

    /// <summary>SUMMARY: one line per traced character with running totals - credited kills, T11+ corpses rolled, eligible,
    /// expected and made gems, opens, blocked reasons, and credited kills that never reached the roll within 60 s (moved
    /// from the waiting list into that total).</summary>
    private static void WriteSummary()
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-60);
        var stale = Pending.Where(kv => kv.Value.At < cutoff).ToList();
        foreach (var kv in stale)
            if (Pending.TryRemove(kv.Key, out _))
                Interlocked.Increment(ref For(kv.Value.Who).Never);   // a running total, like every other count
        foreach (var name in PatchClass.Current.Players)
        {
            var c = For(name);
            var never = stale.Where(s => s.Value.Who.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            double expected; lock (c) expected = c.Expected;
            var blocked = c.Blocked.IsEmpty ? "none" : string.Join("; ", c.Blocked.Select(kv => $"{kv.Key} x{kv.Value}"));
            Mod.Log($"SUMMARY {name}: credited kills={c.Kills} T11+ corpses rolled={c.Rolls} eligible={c.Eligible} expected gems={expected:0.00} gems made={c.Gems}"
                + $" | own-corpse opens={c.Opens} (with a gem: {c.OpensWithGem}) | blocked: {blocked}"
                + $" | credited kills that never reached the roll: {c.Never}"
                + (never.Count > 0 ? $" (this window e.g. {string.Join(", ", never.Take(3).Select(s => $"{s.Value.Victim} 0x{s.Key:X8}"))})" : ""));
        }
    }
}
