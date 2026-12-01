using System.Collections.Generic;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// EXPERIMENTAL, off by default. <c>Player.BodyUpdate</c> steps the body animator (BSG's FastAnimator state machine)
    /// every frame for every bot. The pose itself is already culled off screen, but the state machine still runs. For AI
    /// bots that are off screen and farther than the configured distance, this runs BodyUpdate only every N frames with
    /// the skipped time added up, so state transitions and animation events still happen, just in larger steps.
    /// </summary>
    internal static class BotAnimThrottlePatch
    {
        internal static int ThrottledLastFrame;
        private static int _countingFrame;
        private static int _counting;

        private static readonly Dictionary<int, float> Pending = new Dictionary<int, float>();

        public static bool Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(Player), "BodyUpdate", new[] { typeof(float), typeof(int) });
            if (target == null)
            {
                return false;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(BotAnimThrottlePatch), nameof(Prefix)));
            return true;
        }

        internal static void Clear()
        {
            Pending.Clear();
        }

        // Positional args: __0 = deltaTime, __1 = loop.
        private static bool Prefix(Player __instance, ref float __0)
        {
            if (!Plugin.ThrottleOffscreenBotAnim.Value || !__instance.IsAI)
            {
                return true;
            }

            var id = __instance.GetInstanceID();
            var minDistance = Plugin.ThrottleMinDistance.Value;
            if (__instance.IsVisible || __instance.SqrCameraDistance < minDistance * minDistance)
            {
                if (Pending.TryGetValue(id, out var owed) && owed > 0f)
                {
                    __0 += owed;
                    Pending[id] = 0f;
                }

                return true;
            }

            Pending.TryGetValue(id, out var pending);
            pending += __0;
            var every = Plugin.ThrottleEvery.Value;
            if ((id + Time.frameCount) % every == 0)
            {
                __0 = pending;
                Pending[id] = 0f;
                return true;
            }

            Pending[id] = pending;
            Count();
            return false;
        }

        private static void Count()
        {
            if (_countingFrame != Time.frameCount)
            {
                ThrottledLastFrame = _counting;
                _countingFrame = Time.frameCount;
                _counting = 0;
            }

            _counting++;
        }
    }
}
