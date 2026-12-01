using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// <c>BasePlayerCulling.CullingStateToggle.CheckBallisticState</c> loops over every bullet in flight for every player,
    /// every frame, to decide whether a culled player should be drawn because a bullet is heading at them. The result only
    /// drives renderer visibility (hiding also waits 5 s), never hit detection, so running it every N frames per player is
    /// safe. Players are staggered so the work is spread across frames.
    /// </summary>
    internal static class BallisticCullPatch
    {
        internal static long Skipped;

        public static bool Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(BasePlayerCulling.CullingStateToggle), "CheckBallisticState");
            if (target == null)
            {
                return false;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(BallisticCullPatch), nameof(Prefix)));
            return true;
        }

        private static bool Prefix(object __instance)
        {
            var every = Plugin.BallisticCullEvery.Value;
            if (every <= 1)
            {
                return true;
            }

            if ((RuntimeHelpers.GetHashCode(__instance) + Time.frameCount) % every == 0)
            {
                return true;
            }

            Skipped++;
            return false;
        }
    }
}
