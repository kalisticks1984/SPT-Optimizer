# SPT Optimizer

A performance patch for single-player Tarkov (SPT 4.1.6). The goal is a steady 160 FPS on a Ryzen 5 3600 /
RTX 2070 / 64 GB machine wherever that's possible. Tarkov is limited by its main thread (bots, animation, draw
calls), so most of the work goes there.

> **Status: early test build.** 0.1.4 compiles against SPT 4.1.6 and its startup is checked offline (see Test below),
> but it has not been played in game yet. **0.1.0 to 0.1.3 never started** (an invalid config section name made the
> plugin stop before installing anything), so this is the first version that actually does anything. If something
> misbehaves, turn that switch off and open an issue with your `BepInEx/LogOutput.log`.
>
> A working install logs `SPT Optimizer 0.1.4 loaded: N patches installed` in `BepInEx/LogOutput.log`.

Every optimization has its own switch in the BepInEx config (`com.sptoptimizer.client.cfg`, or F12 in game with
Configuration Manager). A patch that can't find its target logs a warning and stays off.

**Why CPU and GPU usage look low:** Tarkov's game logic runs on one main thread, and Unity's API can only be used
from that thread. When that thread is the limit, one core runs flat out (a 6-core/12-thread CPU then shows roughly
40-50% overall) and the GPU waits for it. A mod can't spread that thread across cores; it raises FPS (and with it
CPU/GPU use) by cutting what the main thread does each frame. That's what most of the switches below do, and why
GPU-only settings are left alone.

Graphics caps are applied at runtime only; the game's settings files are never written. Set a cap to 0 to use the
game's own value.

**Co-op note:** bot AI runs on the raid host. A player who joins someone else's raid sees bots as network puppets, so
the bot AI savings only help the host (or a solo player). Rendering, scope and graphics savings help everyone.

## What it does (client plugin 0.1.4)

| Setting | Default | What it does |
| --- | --- | --- |
| Overlay key | Insert | FPS, frame time, 1% / 0.1% lows, worst frame, bots alive, GC counts, and what each patch did. |
| Log raid benchmarks | on | At the end of each raid, appends a line to `BepInEx/SPT-Optimizer/benchmarks.csv`: map, length, average FPS, lows, bot counts and which switches were on. Use it to compare before/after on the same map. |
| Spike profiler | on (threshold 25 ms) | Times the main game and SAIN systems every frame. When a frame takes at least 25 ms and twice the typical frame, it records what each system took and whether a garbage collection ran. At the end of each raid: `BepInEx/SPT-Optimizer/spikes.csv` plus a summary line in the BepInEx log. A spike with little time in the timed systems points at rendering, physics, shader compilation or GC. |
| Bot vision raycasts on worker threads | on | BSG's vision runs two synchronous raycasts on the main thread for every bot, enemy and visible body part (line of sight and "can I shoot it"). Those two call sites are rewritten so the casts run as one `RaycastCommand` batch on all CPU cores while the frame renders; the next frame uses those results when the bot and target moved less than 25 cm (otherwise the cast runs immediately as before). Answers can be one frame old. |
| Always-on main-thread breakdown | with the spike profiler | The overlay shows the five most expensive systems in ms per frame; each raid logs the average ms per frame of every timed system, so it's clear what to move off the main thread next. |
| SAIN hearing path cache | 0.5 s, max 4 tries | SAIN pathfinds (NavMesh sample + path, up to 20 tries) for every sound each bot hears, including every gunshot and bullet flyby, so a full-auto burst repeats it per round for every bot in earshot. The result is reused per bot and heard player for 0.5 s while that player hasn't moved more than 1.5 m. |
| SAIN enemy path recalculations per frame | 3 | Each bot limits its own path recalculation, but nothing limits it across bots, so a fight starting makes many bots recalculate in the same frame. Extra requests wait a frame. |
| SAIN cover checks per frame | 4 | Each cover candidate costs NavMesh samples, a path and raycasts. Budget across all bots; skipped candidates are checked on the bot's next pass and existing cover is kept until rechecked. |
| Start raycast jobs immediately | on | Calls `JobHandle.ScheduleBatchedJobs()` after every `RaycastCommand` / `SpherecastCommand` batch. SAIN schedules its vision and cover raycasts as job batches but never flushes them, so they can end up running on the main thread. |
| Skip co-op network sends with nobody connected | on | With a co-op mod installed, every raid is a hosted raid. With no client connected, the host still serializes every bot's state 20 times a second. This skips that. No effect without a co-op mod, or once someone is connected. |
| Bullet-visibility check every N frames | 3 | The game checks every bullet in flight against every player each frame to decide whether to draw them. This only affects drawing (never hits), so it runs every N frames, staggered across players. 1 = vanilla. |
| Remove SPT.Debugging log hook | on | SPT.Debugging hooks every game log call. When it isn't forwarding logs to the server its output is discarded, so the hook is removed. |
| Throttle distant bot AI | on | Bots far from every human player think at a fixed rate instead of every frame: every frame within 80 m, 30 Hz to 200 m, 15 Hz beyond (30 Hz minimum when on screen). Bots fighting a human always run every frame. Covers the game's bot update, the bot brains (BigBrain/SAIN layers) and SAIN's per-bot update together. Movement still runs every frame. Also logs bot update exceptions the game normally swallows. |
| Throttle off-screen distant bot bodies | on | A bot's body tick (movement, animator, weapon, health) runs at 45 Hz with the skipped time passed in, for bots off screen and over 60 m from every human player. Same as that bot running at 45 FPS. |
| No shadows from loose loot | on | The game already does this for loose weapons and parts; extended to all loose loot except corpses. |
| Loose loot / corpse / shell casing draw distance | 150 / 400 / 40 m | The game gives every layer the Overall Visibility distance (up to 3000 m). These three layers are small and numerous, so they get their own shorter distance on the main camera (scopes are unaffected). |
| Skip redundant map-light updates | on | Map lights with `LightShadowCasterDistance` re-send the same 32 shadow distances to the engine every frame, and `AdvancedLight` re-sends unchanged material values (and rewrites a transform) every frame. Both now write only when something changed; shadow distances are still refreshed every ~2 s. |
| Log map census at raid start | on | One line per raid in the BepInEx log: lights (and how many cast shadows), renderers and shadow casters, loose loot, bots. |
| Collect garbage at raid start | on | One full GC while you spawn, so loading garbage isn't collected during play. Also turns on Physics.reuseCollisionCallbacks. |
| Incremental GC time per frame | 0 (game's 3 ms) | For benchmarking. |
| Let far PMCs stand by | **off** (changes behaviour) | Gives PMCs the stand-by scavs already have: with nobody near, they walk to cover and idle until someone approaches. Big AI saving on large maps, but PMCs roam less. |
| Scope render resolution | 768 | The game renders magnified scopes at 1024x1024 HDR. |
| No SSR in scopes | on | SSR off for the scope camera only. |
| Scope shadow distance | 40 m | Shadow distance used only while the scope camera renders (fewer shadow casters drawn). |
| Max shadow cascades | 2 | Each cascade draws the shadow casters in its range again. Runtime cap; settings files untouched. |
| Max shadow distance | 45 m | Runtime cap. |
| Max LOD bias | 2.0 | Runtime cap: objects switch to simpler models sooner. |
| Process priority | High | Windows scheduling priority for the game, applied at startup. |
| Max catch-up after a hitch | 0.1 s | Unity's default lets one frame run up to 20 fixed physics steps after a hitch, which makes the next frame slow too. |
| Two-bone skinning | on | Player and bot bodies blend 2 bones per vertex instead of 4. |
| Max draw distance | 1000 m | Caps the main camera's draw distance on every layer (the game uses Overall Visibility, up to 3000 m), except the layer the game reserves for the sky. |
| Min terrain pixel error / max terrain detail distance | 10 / 80 m | Coarser distant terrain and shorter terrain detail distance. Tree distance cap is available (off by default). |
| Max weapon/IK animation distance for others | 25 m | Other players' and bots' procedural weapon animation and IK stop beyond this (game: 40 m). |
| Max spent-shell simulation distance | 15 m | Game: 25 m. |
| Throttle off-screen bot animation | **off** (experimental) | For bots off screen and farther than 40 m, the body animator state machine is stepped every 3rd frame with the time added up. Needs in-game testing before it's turned on by default. |

## Install

Requires SPT 4.1.6 (BepInEx comes with it). SAIN is optional.

Extract the release zip into your SPT folder (the one with `EscapeFromTarkov.exe`), so the DLL ends up at
`BepInEx/plugins/SPT-Optimizer/SPTOptimizer.Client.dll`. To remove it, delete that folder.

## Build

```
cd client/SPTOptimizer.Client
dotnet build -c Release -p:SptPath="C:\path\to\SPT"
```

## Test (offline startup check)

`tests/Harness` runs the plugin's real startup outside the game: it binds the config through BepInEx and applies
every Harmony patch to the real game, SAIN and Fika assemblies, then lists what was patched. It never runs game code.
Run it under Unity's Mono (the game's runtime family), for example the one that ships with the Unity 2022.3 Editor:

```
cd tests/Harness
dotnet build -c Release -p:SptPath="C:\path\to\SPT"
"C:\Program Files\Unity\Hub\Editor\2022.3.43f1\Editor\Data\MonoBleedingEdge\bin\mono.exe" bin\Release\net472\SPTOptimizer.Harness.exe "C:\path\to\SPT"
```

Expected offline: config bound; every patch group installed except "scope camera" and "map-light updates", whose
game classes have static constructors that need the running engine (they install in game). Mono may print
"cant resolve internal call" lines and crash on exit; both are because no engine is loaded.

## How to measure

1. Turn on the overlay (Insert) and play the same map a few times with the switches on, then off.
2. Compare the lines in `BepInEx/SPT-Optimizer/benchmarks.csv`. Raids differ a lot (bot count, fights), so compare
   several raids per setting, and look at `avg_bots` too.

## Planned

- Per-map bot caps per hardware profile (server mod).
- SAIN: pool the NativeArrays it allocates on every vision tick; scale its 30 Hz vision pass with distance.
- Loose loot physics settling at raid start.
- Realtime light shadow distances, grass and terrain distances, shader warm-up.

Checked and already handled by the game (no patch needed): corpse ragdolls (rigidbodies removed once still),
audio occlusion (one source processed per frame), off-screen bot body poses, point-light shadows (culled at
12-17 m by the game's light culling), trigger searches (async, only when the player moves), the per-bot danger
and mine checks (gated to twice a second).

A scan of every per-frame method in the decompiled game code found no other per-frame scene searches, LINQ or
allocations on in-raid paths; the remaining hits were in menus, debug/editor tools or seasonal scripts.
