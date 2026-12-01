using System;
using EFT;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// Runtime tweaks applied when a raid starts (<c>GameWorld.OnGameStarted</c>):
    ///  * a full garbage collection. Loading a raid leaves a lot of garbage on the Mono heap; collecting it while you're
    ///    still spawning means the first collection during play doesn't have to wade through it (Unity falls back to a
    ///    blocking collection when incremental GC can't keep up).
    ///  * Physics.reuseCollisionCallbacks, so physics contacts don't allocate a Collision object per callback.
    ///  * optionally, the incremental GC time slice per frame (0 = leave Unity's value; the game sets 3 ms).
    /// </summary>
    internal static class RaidStartPatch
    {
        public static bool Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(GameWorld), "OnGameStarted");
            if (target == null)
            {
                return false;
            }

            harmony.Patch(target, postfix: new HarmonyMethod(typeof(RaidStartPatch), nameof(Postfix)));
            ApplyGcSlice();
            Plugin.GcSliceMs.SettingChanged += (_, __) => ApplyGcSlice();
            return true;
        }

        private static void Postfix(GameWorld __instance)
        {
            try
            {
                Physics.reuseCollisionCallbacks = true;
                ApplyGcSlice();
                if (Plugin.GcAtRaidStart.Value && !(__instance is HideoutGameWorld))
                {
                    var before = GC.GetTotalMemory(false);
                    var start = Time.realtimeSinceStartup;
                    GC.Collect();
                    Plugin.Log.LogInfo(
                        $"SPT Optimizer: raid-start GC freed {(before - GC.GetTotalMemory(false)) / (1024 * 1024)} MB " +
                        $"in {(Time.realtimeSinceStartup - start) * 1000f:0} ms");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"SPT Optimizer: raid-start tweaks failed: {ex.Message}");
            }
        }

        private static void ApplyGcSlice()
        {
            var ms = Plugin.GcSliceMs.Value;
            if (ms > 0f && GarbageCollector.isIncremental)
            {
                GarbageCollector.incrementalTimeSliceNanoseconds = (ulong)(ms * 1_000_000f);
            }
        }
    }
}
