using System.Collections.Generic;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// <c>Player.ComplexUpdate</c> is a bot's whole body tick: movement (character controller), body animator, hands /
    /// weapon controller, health and stamina. It runs every frame for every bot. For bots that are off screen and farther
    /// than the configured distance from every human player, this runs it at a fixed rate (45 Hz by default) with the
    /// skipped time passed in, which is the same as that bot running at 45 FPS. Visible or close bots are untouched, and
    /// only bots with a local brain are affected (never your player, never Fika's network-driven players).
    /// </summary>
    internal static class BodyThrottlePatch
    {
        private sealed class State
        {
            public int Frame = -1;
            public bool Run = true;
            public float Accumulated;
            public float OwedUpdate;
            public float OwedFixed;
        }

        private static readonly Dictionary<Player, State> States = new Dictionary<Player, State>();

        internal static int SkippedThisFrame;
        private static int _statsFrame;
        private static int _skipping;

        public static bool Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(Player), nameof(Player.ComplexUpdate));
            if (target == null)
            {
                return false;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(BodyThrottlePatch), nameof(Prefix)));
            return true;
        }

        internal static void Clear()
        {
            States.Clear();
        }

        // __0 = queue, __1 = deltaTime
        private static bool Prefix(Player __instance, EUpdateQueue __0, ref float __1)
        {
            if (!Plugin.BodyThrottleEnabled.Value || !__instance.IsAI || __instance.AIData?.BotOwner == null)
            {
                return true;
            }

            if (!States.TryGetValue(__instance, out var s))
            {
                if (States.Count > 512)
                {
                    States.Clear();
                }

                s = new State { Accumulated = Random.value * 0.02f };
                States[__instance] = s;
            }

            var frame = Time.frameCount;
            if (s.Frame != frame)
            {
                s.Frame = frame;
                s.Run = Decide(__instance, s);
            }

            if (!s.Run)
            {
                if (__0 == EUpdateQueue.FixedUpdate)
                {
                    s.OwedFixed += __1;
                }
                else
                {
                    s.OwedUpdate += __1;
                }

                return false;
            }

            if (__0 == EUpdateQueue.FixedUpdate)
            {
                __1 += s.OwedFixed;
                s.OwedFixed = 0f;
            }
            else
            {
                __1 += s.OwedUpdate;
                s.OwedUpdate = 0f;
            }

            return true;
        }

        private static bool Decide(Player player, State s)
        {
            if (player.IsVisible || player.HealthController == null || !player.HealthController.IsAlive)
            {
                s.Accumulated = 0f;
                return true;
            }

            var near = Plugin.BodyThrottleNear.Value;
            if (BotThrottle.SqrDistanceToHumans(player.Position) < near * near)
            {
                s.Accumulated = 0f;
                return true;
            }

            var interval = 1f / Plugin.BodyThrottleHz.Value;
            s.Accumulated += FrameClock.Delta;
            if (s.Accumulated >= interval)
            {
                s.Accumulated = Mathf.Min(s.Accumulated - interval, interval);
                return true;
            }

            if (_statsFrame != Time.frameCount)
            {
                SkippedThisFrame = _skipping;
                _statsFrame = Time.frameCount;
                _skipping = 0;
            }

            _skipping++;
            return false;
        }
    }
}
