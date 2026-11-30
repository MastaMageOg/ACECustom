# GemTrace (diagnostic mod)

Read-only Harmony mod that traces the attack school gem path (Gem of War / Void / Melee / Missile Augmentation) for the
characters named in `Settings.json`. It changes nothing: every hook only reads state and writes to the server log, and
each hook is wrapped so a fault in it can never reach game code. Nobody outside `Players` is ever logged.

Written to answer "this player gets credited kills but never a gem".

## What it logs (`[GemTrace]` lines in ACE_Log.txt)

| Line | When |
|---|---|
| `GEM ELIGIBLE <player> ... -> <gem>#<guid> earner=<guid> tier=<n>` | a roll left gems in the player's corpse (one line per such roll, with every check's value) |
| `BLOCKED (<reason>) <player> ...` | a check stopped the roll; the first 3 of each reason in full, then only counted |
| `OPEN <player> corpse=... gems=[...]` | the player opens their own corpse and it holds a gem; `MISSING` if a gem made there is gone |
| `PICKUP` / `USE` | the player takes a school gem from a corpse (crumbled or not; the pickup can still fail after, e.g. a full pack), or uses one |
| `GONE ...` | a gem the player earned is destroyed (with the calling methods), or a corpse is destroyed with the gem inside |
| `PATCHES on <method>: <owners>` | once at start: every Harmony patch on the gem path, by owner (another mod on the same path) |
| `SUMMARY <player>: credited kills=… T11+ corpses rolled=… eligible=… expected gems=… gems made=… opens=… blocked: … never reached the roll: …` | every `SummaryMinutes`; all running totals |

An eligible roll that misses logs nothing; it is only counted (and its chance added to `expected gems`).

Reasons in `BLOCKED` follow `SchoolGems.AddToCorpse`'s own order: no corpse, corpse has no KillerId, gems off at this
tier, no tier row / 0 points, kill pays no XP/lum, corpse owner offline, corpse owner is another player, logging out /
mule / olthoi, aug move pending, own tier != kill tier, chance 0 (weekly band), no school in range.

`credited kills` in the summary are kills `TriuneEarning.OnCreatureKilled` took for the player (its death-side checks
passed); its own-tier check runs later, on the player's thread.

## Build

```
dotnet build -c Release -p:AceBin=<the ACE.Server bin folder of the build it will run on>
```

Output in `bin\Release`: `GemTrace.dll`, `ACE.Shared.dll`, `Meta.json`, `Settings.json`.

## Run (no restart)

1. Copy the four files into `<ModsDirectory>\GemTrace\` (`ModsDirectory` is in the server's `Config.js`). On Linux the
   files must be readable by the user the server runs as.
2. In game (Developer+): `/mod find`, then `/mod list` shows `GemTrace ... Active`.
3. Read: `grep -h GemTrace ACE_Log.txt | tail -40`.
4. Stop: `/mod disable GemTrace`.

A loaded mod's DLL stays locked and a re-enable reuses the loaded assembly, so a code change needs a server restart
(or a copy built under another assembly name).
