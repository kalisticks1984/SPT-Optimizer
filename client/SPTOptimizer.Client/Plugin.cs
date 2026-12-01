using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SPTOptimizer.Client.Patches;
using UnityEngine;

namespace SPTOptimizer.Client
{
    /// <summary>
    /// Client side of SPT Optimizer. Each optimization is a separate patch with its own config switch, so any one of
    /// them can be turned off if it misbehaves. A patch that can't find its target logs a warning and stays off.
    /// </summary>
    [BepInPlugin(Guid, "SPT Optimizer", Version)]
    [BepInDependency("me.sol.sain", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.fika.core", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.SPT.debugging", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.sptoptimizer.client";
        public const string Version = "0.1.1";

        internal static ManualLogSource Log;
        internal static Harmony Harmony;

        // Measurement
        internal static ConfigEntry<KeyboardShortcut> OverlayKey;
        internal static ConfigEntry<bool> OverlayVisible;
        internal static ConfigEntry<bool> BenchmarkLog;

        // Safe optimizations (on by default)
        internal static ConfigEntry<bool> FlushRaycastJobs;
        internal static ConfigEntry<bool> FikaSoloSkip;
        internal static ConfigEntry<int> BallisticCullEvery;
        internal static ConfigEntry<bool> RemoveSptDebugLogHook;
        internal static ConfigEntry<bool> GcAtRaidStart;
        internal static ConfigEntry<float> GcSliceMs;
        internal static ConfigEntry<bool> LightUpdateFix;
        internal static ConfigEntry<bool> RaidCensus;

        // Bot AI throttling
        internal static ConfigEntry<bool> BotThrottleEnabled;
        internal static ConfigEntry<float> BotThrottleNear;
        internal static ConfigEntry<float> BotThrottleFar;
        internal static ConfigEntry<float> BotThrottleMidHz;
        internal static ConfigEntry<float> BotThrottleFarHz;
        internal static ConfigEntry<bool> PmcStandBy;
        internal static ConfigEntry<bool> BodyThrottleEnabled;
        internal static ConfigEntry<float> BodyThrottleNear;
        internal static ConfigEntry<float> BodyThrottleHz;

        // Loot and world rendering
        internal static ConfigEntry<bool> LootNoShadows;
        internal static ConfigEntry<float> LootCullDistance;
        internal static ConfigEntry<float> CorpseCullDistance;
        internal static ConfigEntry<float> ShellCullDistance;

        // Graphics (runtime caps, settings files untouched)
        internal static ConfigEntry<int> ScopeResolution;
        internal static ConfigEntry<bool> ScopeNoSsr;
        internal static ConfigEntry<float> ScopeShadowDistance;
        internal static ConfigEntry<int> ShadowCascadesCap;
        internal static ConfigEntry<float> ShadowDistanceCap;
        internal static ConfigEntry<float> LodBiasCap;

        // Experimental (off by default)
        internal static ConfigEntry<bool> ThrottleOffscreenBotAnim;
        internal static ConfigEntry<float> ThrottleMinDistance;
        internal static ConfigEntry<int> ThrottleEvery;

        private void Awake()
        {
            Log = Logger;
            Harmony = new Harmony(Guid);

            OverlayKey = Config.Bind("1. Measurement", "Overlay key", new KeyboardShortcut(KeyCode.Insert),
                "Shows or hides the FPS / frame time overlay.");
            OverlayVisible = Config.Bind("1. Measurement", "Show overlay", false, "Overlay visible.");
            BenchmarkLog = Config.Bind("1. Measurement", "Log raid benchmarks", true,
                "At the end of every raid, append a line to BepInEx/SPT-Optimizer/benchmarks.csv " +
                "(map, average FPS, 1% and 0.1% lows, bot counts, which optimizations were on).");

            FlushRaycastJobs = Config.Bind("2. Optimizations", "Start raycast jobs immediately", true,
                "Calls JobHandle.ScheduleBatchedJobs() after every RaycastCommand / SpherecastCommand batch, so " +
                "worker threads start at once instead of the main thread running them later (SAIN never flushes).");
            FikaSoloSkip = Config.Bind("2. Optimizations", "Skip Fika network sends with nobody connected", true,
                "When you host a raid and no other player is connected, Fika stops serializing bot and player " +
                "state 20 times a second.");
            BallisticCullEvery = Config.Bind("2. Optimizations", "Bullet-visibility check every N frames", 3,
                new ConfigDescription("The game checks every bullet in flight against every player each frame to " +
                "decide whether to draw them. 1 = vanilla. It only affects drawing, never hits.",
                new AcceptableValueRange<int>(1, 10)));
            RemoveSptDebugLogHook = Config.Bind("2. Optimizations", "Remove SPT.Debugging log hook", true,
                "SPT.Debugging hooks every game log call. When it isn't forwarding logs to the server, its output " +
                "is discarded anyway, so the hook is removed.");

            GcAtRaidStart = Config.Bind("2. Optimizations", "Collect garbage at raid start", true,
                "One full garbage collection as the raid starts (a short pause while you spawn), so loading garbage " +
                "isn't collected during play.");
            GcSliceMs = Config.Bind("2. Optimizations", "Incremental GC time per frame (ms)", 0f,
                new ConfigDescription("0 = leave it (the game uses 3 ms). Lower = smoother frames while collecting, " +
                "but a higher chance of a full blocking collection. For benchmarking.",
                new AcceptableValueRange<float>(0f, 5f)));

            LightUpdateFix = Config.Bind("2. Optimizations", "Skip redundant map-light updates", true,
                "Map lights with LightShadowCasterDistance re-send the same shadow distances to the engine every " +
                "frame, and AdvancedLight re-sends unchanged material values every frame. Both now only write when " +
                "something changed (shadow distances are still refreshed every ~2 s).");
            RaidCensus = Config.Bind("1. Measurement", "Log map census at raid start", true,
                "Writes one line to the BepInEx log per raid: light count and how many cast shadows, renderers, " +
                "loose loot and bots. Useful for comparing maps and PCs.");

            BotThrottleEnabled = Config.Bind("2b. Bot AI", "Throttle distant bot AI", true,
                "Bots far from every human player think (decide, path, aim, SAIN logic) at a fixed rate instead of " +
                "every frame. Bots near you, fighting a human, or on screen nearby always think every frame. Their " +
                "movement still runs every frame.");
            BotThrottleNear = Config.Bind("2b. Bot AI", "Full-rate distance (m)", 80f,
                new ConfigDescription("Bots closer than this to any human player think every frame.",
                new AcceptableValueRange<float>(20f, 400f)));
            BotThrottleFar = Config.Bind("2b. Bot AI", "Far distance (m)", 200f,
                new ConfigDescription("Beyond this, bots use the far rate.", new AcceptableValueRange<float>(40f, 800f)));
            BotThrottleMidHz = Config.Bind("2b. Bot AI", "Mid-range rate (Hz)", 30f,
                new ConfigDescription("Thinking rate between the two distances, and the minimum for bots on screen.",
                new AcceptableValueRange<float>(5f, 120f)));
            BotThrottleFarHz = Config.Bind("2b. Bot AI", "Far rate (Hz)", 15f,
                new ConfigDescription("Thinking rate beyond the far distance.", new AcceptableValueRange<float>(2f, 120f)));

            PmcStandBy = Config.Bind("2b. Bot AI", "Let far PMCs stand by (changes behaviour)", false,
                "Scavs already go idle when no enemy is near; PMCs never do in SPT. On: PMCs with nobody within the " +
                "map's sleep distance walk to cover and idle until someone comes near. Saves a lot of AI time on big " +
                "maps, but PMCs roam less. Applies to PMCs spawned after the change.");

            BodyThrottleEnabled = Config.Bind("2b. Bot AI", "Throttle off-screen distant bot bodies", true,
                "A bot's body tick (movement, animator, weapon, health) runs at a fixed rate for bots that are off " +
                "screen and far from every human player, with the skipped time passed in (like that bot running at " +
                "that frame rate). Visible or close bots are untouched.");
            BodyThrottleNear = Config.Bind("2b. Bot AI", "Body throttle min distance (m)", 60f,
                new ConfigDescription("", new AcceptableValueRange<float>(15f, 400f)));
            BodyThrottleHz = Config.Bind("2b. Bot AI", "Body throttle rate (Hz)", 45f,
                new ConfigDescription("", new AcceptableValueRange<float>(15f, 120f)));

            const string loot = "5. Loot and world";
            LootNoShadows = Config.Bind(loot, "No shadows from loose loot", true,
                "The game already does this for loose weapons and parts; this extends it to all loose loot except " +
                "corpses. Applies to loot spawned after the change.");
            LootCullDistance = Config.Bind(loot, "Loose loot draw distance (m)", 150f,
                new ConfigDescription("0 = game value (Overall Visibility).", new AcceptableValueRange<float>(0f, 3000f)));
            CorpseCullDistance = Config.Bind(loot, "Corpse draw distance (m)", 400f,
                new ConfigDescription("0 = game value.", new AcceptableValueRange<float>(0f, 3000f)));
            ShellCullDistance = Config.Bind(loot, "Spent shell casing draw distance (m)", 40f,
                new ConfigDescription("0 = game value.", new AcceptableValueRange<float>(0f, 3000f)));

            const string gfx = "4. Graphics (runtime caps, 0 = game value)";
            ScopeResolution = Config.Bind(gfx, "Scope render resolution (px)", 768,
                new ConfigDescription("The game renders magnified scopes at 1024x1024. Applies the next time a scope " +
                "camera is created (next raid).", new AcceptableValueRange<int>(0, 2048)));
            ScopeNoSsr = Config.Bind(gfx, "No screen-space reflections in scopes", true,
                "Turns SSR off for the scope camera only.");
            ScopeShadowDistance = Config.Bind(gfx, "Scope shadow distance (m)", 40f,
                new ConfigDescription("Shadow distance used only while the scope camera renders.",
                new AcceptableValueRange<float>(0f, 300f)));
            ShadowCascadesCap = Config.Bind(gfx, "Max shadow cascades", 2,
                new ConfigDescription("Each cascade draws the shadow casters in its range again.",
                new AcceptableValueRange<int>(0, 4)));
            ShadowDistanceCap = Config.Bind(gfx, "Max shadow distance (m)", 60f,
                new ConfigDescription("", new AcceptableValueRange<float>(0f, 300f)));
            LodBiasCap = Config.Bind(gfx, "Max LOD bias", 2.5f,
                new ConfigDescription("Lower = objects switch to simpler models sooner (fewer triangles and draw calls).",
                new AcceptableValueRange<float>(0f, 4f)));

            ThrottleOffscreenBotAnim = Config.Bind("3. Experimental", "Throttle off-screen bot animation", false,
                "Updates the body animator of bots that are off screen and far away only every N frames (with the " +
                "time added up, so animation events still fire). Off until tested in game.");
            ThrottleMinDistance = Config.Bind("3. Experimental", "Throttle min distance (m)", 40f,
                new ConfigDescription("Bots closer than this always animate every frame.",
                new AcceptableValueRange<float>(10f, 300f)));
            ThrottleEvery = Config.Bind("3. Experimental", "Throttle every N frames", 3,
                new ConfigDescription("", new AcceptableValueRange<int>(2, 8)));

            Install("raycast job flush", JobFlushPatch.Install);
            Install("Fika solo send skip", FikaSoloPatch.Install);
            Install("bullet-visibility throttle", BallisticCullPatch.Install);
            Install("bot animation throttle", BotAnimThrottlePatch.Install);
            Install("bot AI throttle", BotUpdatePatches.Install);
            Install("scope camera", OpticPatches.Install);
            Install("PMC stand-by", PmcStandByPatch.Install);
            Install("bot body throttle", BodyThrottlePatch.Install);
            Install("loot shadows", LootShadowPatch.Install);
            Install("raid-start tweaks", RaidStartPatch.Install);
            Install("map-light updates", LightPatches.Install);

            gameObject.AddComponent<PerfOverlay>();
            gameObject.AddComponent<GraphicsTuner>();
            gameObject.AddComponent<SptDebugLogHook>();

            Logger.LogInfo($"SPT Optimizer {Version} loaded");
        }

        private static void Install(string name, Func<Harmony, bool> install)
        {
            try
            {
                if (!install(Harmony))
                {
                    Log.LogWarning($"SPT Optimizer: {name} not installed (target not found).");
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning($"SPT Optimizer: {name} failed to install: {ex.Message}");
            }
        }
    }
}
