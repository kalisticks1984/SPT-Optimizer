using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using Comfort.Common;
using EFT;
using SPTOptimizer.Client.Patches;
using UnityEngine;

namespace SPTOptimizer.Client
{
    /// <summary>
    /// Frame-time overlay and per-raid benchmark log. Frame times are recorded every frame (one float, no allocation);
    /// the text is rebuilt four times a second and only drawn while the overlay is shown.
    /// </summary>
    internal class PerfOverlay : MonoBehaviour
    {
        private const int Window = 2048; // recent frames for the live lows

        private readonly float[] _recent = new float[Window];
        private readonly float[] _sortBuffer = new float[Window];
        private int _recentCount;
        private int _recentIndex;

        // Raid benchmark
        private readonly List<float> _raid = new List<float>(1 << 18);
        private bool _inRaid;
        private string _map;
        private DateTime _raidStart;
        private long _botSamples;
        private long _botSum;
        private int _botMax;

        private float _nextText;
        private string _text = "";
        private GUIStyle _style;
        private readonly GUIContent _content = new GUIContent();
        private Rect _rect = new Rect(10, 10, 360, 200);

        private void Update()
        {
            var dt = Time.unscaledDeltaTime;
            _recent[_recentIndex] = dt;
            _recentIndex = (_recentIndex + 1) % Window;
            if (_recentCount < Window)
            {
                _recentCount++;
            }

            if (Plugin.OverlayKey.Value.IsDown())
            {
                Plugin.OverlayVisible.Value = !Plugin.OverlayVisible.Value;
            }

            TrackRaid(dt);

            if (Plugin.OverlayVisible.Value && Time.realtimeSinceStartup >= _nextText)
            {
                _nextText = Time.realtimeSinceStartup + 0.25f;
                _text = BuildText();
            }
        }

        private void TrackRaid(float dt)
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            var inRaid = world != null && world.MainPlayer != null && !(world is HideoutGameWorld);
            if (inRaid && !_inRaid)
            {
                _inRaid = true;
                _raid.Clear();
                _map = world.LocationId ?? "unknown";
                _raidStart = DateTime.Now;
                _botSamples = _botSum = _botMax = 0;
                ClearRaidState();
            }
            else if (!inRaid && _inRaid)
            {
                _inRaid = false;
                ClearRaidState();
                if (Plugin.BenchmarkLog.Value)
                {
                    WriteBenchmark();
                }

                var spikes = SpikeProfiler.Flush(_map);
                if (spikes != null)
                {
                    Plugin.Log.LogInfo(spikes);
                }

                var breakdown = SpikeProfiler.FlushAverages(_map);
                if (breakdown != null)
                {
                    Plugin.Log.LogInfo(breakdown);
                }

                Plugin.Log.LogInfo(
                    $"SPT Optimizer async vision casts: {AsyncVisionCasts.Served} answered from worker-thread batches, " +
                    $"{AsyncVisionCasts.SyncCasts} run immediately.");
                AsyncVisionCasts.Served = 0;
                AsyncVisionCasts.SyncCasts = 0;
            }

            SpikeProfiler.EndFrame(dt, _inRaid, _inRaid ? Math.Max(0, world.AllAlivePlayersList.Count - 1) : 0);

            if (!_inRaid)
            {
                return;
            }

            _raid.Add(dt);
            if ((Time.frameCount & 31) == 0)
            {
                var bots = Math.Max(0, world.AllAlivePlayersList.Count - 1);
                _botSamples++;
                _botSum += bots;
                _botMax = Math.Max(_botMax, bots);
            }
        }

        private static void ClearRaidState()
        {
            BotAnimThrottlePatch.Clear();
            BotThrottle.Clear();
            BotUpdatePatches.Clear();
            BodyThrottlePatch.Clear();
            AsyncVisionCasts.Clear();
        }

        private string BuildText()
        {
            var n = _recentCount;
            Array.Copy(_recent, _sortBuffer, n);
            Array.Sort(_sortBuffer, 0, n);
            double sum = 0;
            for (var i = 0; i < n; i++)
            {
                sum += _sortBuffer[i];
            }

            var avgMs = n == 0 ? 0 : sum / n * 1000.0;
            var low1 = LowFps(_sortBuffer, n, 0.01);
            var low01 = LowFps(_sortBuffer, n, 0.001);
            var worstMs = n == 0 ? 0 : _sortBuffer[n - 1] * 1000.0;

            var sb = new StringBuilder(256);
            sb.AppendFormat(CultureInfo.InvariantCulture, "FPS {0:0}   frame {1:0.00} ms\n", avgMs > 0 ? 1000.0 / avgMs : 0, avgMs);
            sb.AppendFormat(CultureInfo.InvariantCulture, "1% low {0:0}   0.1% low {1:0}   worst {2:0.0} ms\n", low1, low01, worstMs);
            sb.AppendFormat(CultureInfo.InvariantCulture, "(last {0} frames)\n", n);

            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            if (world != null)
            {
                var ai = 0;
                foreach (var p in world.AllAlivePlayersList)
                {
                    if (p != null && p.IsAI)
                    {
                        ai++;
                    }
                }

                sb.AppendFormat("Map {0}   bots alive {1}\n", world.LocationId, ai);
            }

            sb.AppendFormat("GC gen0 {0}  gen2 {1}   heap {2} MB\n", GC.CollectionCount(0), GC.CollectionCount(2),
                GC.GetTotalMemory(false) / (1024 * 1024));
            sb.AppendFormat("job flushes {0}   fika sends skipped {1}\n", JobFlushPatch.Flushes, FikaSoloPatch.Skipped);
            sb.AppendFormat("bullet checks skipped {0}\n", BallisticCullPatch.Skipped);
            sb.AppendFormat("light updates skipped: shadow-distance {0}, advanced {1}\n", LightPatches.ShadowSkips,
                LightPatches.AdvancedSkips);
            if (BotThrottle.Enabled)
            {
                sb.AppendFormat("bot AI this frame: {0} thinking, {1} throttled\n", BotThrottle.RanThisFrame,
                    BotThrottle.SkippedThisFrame);
            }

            if (Plugin.BodyThrottleEnabled.Value)
            {
                sb.AppendFormat("bot bodies throttled this frame {0}\n", BodyThrottlePatch.SkippedThisFrame);
            }

            sb.AppendFormat("SAIN: hearing cached {0} / computed {1}, paths deferred {2}, cover deferred {3}\n",
                SainCombatPatches.HearingCacheHits, SainCombatPatches.HearingComputed, SainCombatPatches.PathsDeferred,
                SainCombatPatches.CoverDeferred);
            if (Plugin.SpikeProfilerEnabled.Value)
            {
                sb.AppendFormat("main thread ms/frame: {0}\n", SpikeProfiler.DescribeAverages(5));
                sb.AppendFormat("spikes this raid {0}; last: {1}\n", SpikeProfiler.Spikes.Count,
                    SpikeProfiler.Describe(SpikeProfiler.Last));
            }

            if (Plugin.AsyncVisionCasts.Value)
            {
                sb.AppendFormat("vision casts: {0} from worker batches, {1} immediate, last batch {2}\n",
                    AsyncVisionCasts.Served, AsyncVisionCasts.SyncCasts, AsyncVisionCasts.LastBatchSize);
            }

            if (BotUpdatePatches.BotExceptions > 0)
            {
                sb.AppendFormat("bot update exceptions {0} (see BepInEx log)\n", BotUpdatePatches.BotExceptions);
            }
            if (Plugin.ThrottleOffscreenBotAnim.Value)
            {
                sb.AppendFormat("bot anim throttled this frame {0}\n", BotAnimThrottlePatch.ThrottledLastFrame);
            }

            return sb.ToString();
        }

        /// <summary>Average FPS of the slowest <paramref name="fraction"/> of frames (sorted ascending input).</summary>
        private static double LowFps(float[] sorted, int n, double fraction)
        {
            if (n == 0)
            {
                return 0;
            }

            var count = Math.Max(1, (int)(n * fraction));
            double sum = 0;
            for (var i = n - count; i < n; i++)
            {
                sum += sorted[i];
            }

            return sum <= 0 ? 0 : count / sum;
        }

        private void WriteBenchmark()
        {
            try
            {
                var n = _raid.Count;
                if (n < 600)
                {
                    return; // under ~10 s of raid: nothing worth logging
                }

                var frames = _raid.ToArray();
                Array.Sort(frames);
                double sum = 0;
                foreach (var f in frames)
                {
                    sum += f;
                }

                var dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "SPT-Optimizer");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "benchmarks.csv");
                var header = !File.Exists(file);
                using (var w = new StreamWriter(file, append: true))
                {
                    if (header)
                    {
                        w.WriteLine("date,map,minutes,avg_fps,low1_fps,low01_fps,worst_ms,avg_bots,max_bots," +
                                    "flush_jobs,fika_skip,bullet_every,anim_throttle,version");
                    }

                    w.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "{0:yyyy-MM-dd HH:mm},{1},{2:0.0},{3:0.0},{4:0.0},{5:0.0},{6:0.0},{7:0.0},{8},{9},{10},{11},{12},{13}",
                        _raidStart, _map, (DateTime.Now - _raidStart).TotalMinutes, n / sum,
                        LowFps(frames, n, 0.01), LowFps(frames, n, 0.001), frames[n - 1] * 1000.0,
                        _botSamples == 0 ? 0 : (double)_botSum / _botSamples, _botMax,
                        Plugin.FlushRaycastJobs.Value, Plugin.FikaSoloSkip.Value, Plugin.BallisticCullEvery.Value,
                        Plugin.ThrottleOffscreenBotAnim.Value, Plugin.Version));
                }

                Plugin.Log.LogInfo($"SPT Optimizer: raid benchmark written to {file}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"SPT Optimizer: could not write the benchmark: {ex.Message}");
            }
            finally
            {
                _raid.Clear();
            }
        }

        private void OnGUI()
        {
            if (!Plugin.OverlayVisible.Value)
            {
                return;
            }

            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.UpperLeft,
                    fontSize = 14,
                    richText = false,
                    padding = new RectOffset(8, 8, 6, 6)
                };
                _style.normal.textColor = Color.white;
            }

            if (!ReferenceEquals(_content.text, _text))
            {
                _content.text = _text;
                var size = _style.CalcSize(_content);
                _rect.width = Mathf.Max(260, size.x);
                _rect.height = size.y;
            }

            GUI.Box(_rect, _content, _style);
        }
    }
}
