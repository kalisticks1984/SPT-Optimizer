using System.Collections.Generic;
using Comfort.Common;
using EFT;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// One decision per bot per frame: does its AI think this frame? Shared by the game's bot update
    /// (<c>BotsList.UpdateByUnity</c>), its brain update (<c>AICoreController.Update</c>) and SAIN's per-bot update, so a
    /// throttled bot skips all three together.
    ///
    /// Bots near a human player, in a fight with one, or on screen and fairly close think every frame. Farther bots think
    /// at a fixed rate (30 Hz, then 15 Hz) instead of every frame. At 160 FPS that's 5-10x less AI work for them.
    /// Movement itself still runs every frame (Player.UpdateTick is not touched), so far bots keep moving smoothly and
    /// only re-decide, re-path and re-aim less often. Each bot is staggered so the work spreads across frames.
    /// </summary>
    internal static class BotThrottle
    {
        private sealed class State
        {
            public int Frame = -1;
            public bool Run = true;
            public float Accumulated;
            public float Owed;      // game time skipped since the bot last ran
            public float OwedOut;   // Owed as of this frame's run, read by the BotsList hook
        }

        private static readonly Dictionary<BotOwner, State> States = new Dictionary<BotOwner, State>();
        private static readonly List<Vector3> Humans = new List<Vector3>(8);
        private static int _humansFrame = -1;

        internal static int SkippedThisFrame;
        internal static int RanThisFrame;
        private static int _statsFrame;
        private static int _skipping;
        private static int _running;

        internal static bool Enabled => Plugin.BotThrottleEnabled.Value;

        internal static void Clear()
        {
            States.Clear();
        }

        /// <summary>Time skipped since the bot last thought; nonzero only on a frame where it thinks after skipping.</summary>
        internal static float OwedTime(BotOwner bot)
        {
            return States.TryGetValue(bot, out var s) && s.Frame == Time.frameCount ? s.OwedOut : 0f;
        }

        internal static bool ShouldRun(BotOwner bot)
        {
            if (!Enabled || bot == null)
            {
                return true;
            }

            var frame = Time.frameCount;
            if (!States.TryGetValue(bot, out var s))
            {
                if (States.Count > 512)
                {
                    States.Clear(); // dead bots are never removed one by one; a raid never gets near this
                }

                s = new State { Accumulated = Random.value * 0.07f };
                States[bot] = s;
            }

            if (s.Frame == frame)
            {
                return s.Run;
            }

            s.Frame = frame;
            var dt = FrameClock.Delta;
            var hz = TargetHz(bot);
            if (hz <= 0f)
            {
                s.Run = true;
            }
            else
            {
                var interval = 1f / hz;
                s.Accumulated += dt;
                if (s.Accumulated >= interval)
                {
                    s.Accumulated = Mathf.Min(s.Accumulated - interval, interval);
                    s.Run = true;
                }
                else
                {
                    s.Run = false;
                }
            }

            if (s.Run)
            {
                s.OwedOut = s.Owed;
                s.Owed = 0f;
            }
            else
            {
                s.OwedOut = 0f;
                s.Owed += dt;
            }

            Count(s.Run);
            return s.Run;
        }

        /// <returns>0 for every frame, otherwise the thinking rate in Hz.</returns>
        private static float TargetHz(BotOwner bot)
        {
            var player = bot.GetPlayer;
            if (player == null || bot.BotState != EBotState.Active)
            {
                return 0f;
            }

            var goal = bot.Memory?.GoalEnemy;
            if (goal != null && goal.Person != null && !goal.Person.IsAI)
            {
                return 0f; // fighting a human player
            }

            var sqr = SqrDistanceToHumans(player.Position);
            var near = Plugin.BotThrottleNear.Value;
            if (sqr < near * near)
            {
                return 0f;
            }

            var far = Plugin.BotThrottleFar.Value;
            var hz = sqr < far * far ? Plugin.BotThrottleMidHz.Value : Plugin.BotThrottleFarHz.Value;
            if (player.IsVisible)
            {
                hz = Mathf.Max(hz, Plugin.BotThrottleMidHz.Value);
            }

            return hz;
        }

        internal static float SqrDistanceToHumans(Vector3 position)
        {
            var frame = Time.frameCount;
            if (_humansFrame != frame)
            {
                _humansFrame = frame;
                Humans.Clear();
                var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                if (world != null)
                {
                    var players = world.AllAlivePlayersList;
                    for (var i = 0; i < players.Count; i++)
                    {
                        var p = players[i];
                        if (p != null && !p.IsAI)
                        {
                            Humans.Add(p.Position);
                        }
                    }
                }

                var cam = Camera.main;
                if (cam != null)
                {
                    Humans.Add(cam.transform.position);
                }
            }

            if (Humans.Count == 0)
            {
                return 0f; // nobody to measure from: don't throttle
            }

            var best = float.MaxValue;
            for (var i = 0; i < Humans.Count; i++)
            {
                var d = (Humans[i] - position).sqrMagnitude;
                if (d < best)
                {
                    best = d;
                }
            }

            return best;
        }

        private static void Count(bool ran)
        {
            var frame = Time.frameCount;
            if (_statsFrame != frame)
            {
                SkippedThisFrame = _skipping;
                RanThisFrame = _running;
                _statsFrame = frame;
                _skipping = 0;
                _running = 0;
            }

            if (ran)
            {
                _running++;
            }
            else
            {
                _skipping++;
            }
        }
    }
}
