using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using HarmonyLib;

namespace SPTOptimizer.Client
{
    /// <summary>
    /// Finds out what causes frame spikes. A few main-thread systems are timed every frame (Stopwatch timestamps from a
    /// prefix/postfix pair, about 30 ns each). When a frame takes much longer than usual, the frame time, the time each
    /// system took in that frame, whether a garbage collection ran, and the bot count are recorded. At the end of a
    /// raid every spike goes to BepInEx/SPT-Optimizer/spikes.csv, and a one-line summary to the BepInEx log.
    ///
    /// A spike with little time in the timed systems points at something untimed: rendering, physics, shader
    /// compilation, asset loading or garbage collection.
    /// </summary>
    internal static class SpikeProfiler
    {
        internal static readonly string[] Names =
        {
            "bot logic", "bot brains", "SAIN manager", "SAIN hearing", "SAIN enemy paths", "SAIN cover",
            "world tick", "ballistics", "deaths", "hit effects", "spatial audio", "bot vision checks"
        };

        private const int BotLogic = 0, BotBrains = 1, SainManager = 2, SainHearing = 3, SainPaths = 4,
            SainCover = 5, WorldTick = 6, Ballistics = 7, Deaths = 8, HitEffects = 9, SpatialAudio = 10,
            BotVision = 11;

        private static readonly long[] Ticks = new long[Names.Length];

        // Always-on breakdown: smoothed ms per frame for each section (about the last second), and raid totals.
        internal static readonly float[] AverageMs = new float[Names.Length];
        private static readonly double[] RaidTotalMs = new double[Names.Length];
        private static long _raidFrames;
        private static double _raidFrameMs;
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        internal sealed class Spike
        {
            public float Time;
            public float FrameMs;
            public float[] SectionMs;
            public int Gc0;
            public int Gc2;
            public int Bots;
        }

        internal static readonly List<Spike> Spikes = new List<Spike>();
        internal static Spike Last;

        private static int _lastGc0 = -1;
        private static int _lastGc2 = -1;
        private static readonly float[] Recent = new float[120];
        private static readonly float[] SortBuffer = new float[120];

        // Sections that never contain each other. The rest are breakdowns of these (ballistics, deaths and hit effects
        // run inside the world tick; SAIN hearing, paths and cover run inside SAIN's manager or the world tick).
        private static readonly int[] TopLevel = { BotLogic, BotBrains, SainManager, WorldTick, SpatialAudio };
        private static int _recentIndex;
        private static int _recentCount;

        public static bool Install(Harmony harmony)
        {
            var any = false;
            any |= Hook(harmony, AccessTools.Method(typeof(BotsList), nameof(BotsList.UpdateByUnity)), BotLogic);
            any |= Hook(harmony, AccessTools.Method(typeof(AICoreController), nameof(AICoreController.Update)), BotBrains);
            any |= Hook(harmony, AccessTools.Method(typeof(EFT.GameWorld), nameof(EFT.GameWorld.DoWorldTick)), WorldTick);
            any |= Hook(harmony, AccessTools.Method(typeof(EFT.GameWorld), nameof(EFT.GameWorld.BallisticsTick)), Ballistics);
            any |= Hook(harmony, AccessTools.Method(typeof(EFT.Player), "OnDead"), Deaths);

            var effects = AccessTools.TypeByName("Systems.Effects.Effects");
            if (effects != null)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(effects))
                {
                    if (m.Name == "Emit" && m.GetParameters().Length == 9)
                    {
                        any |= Hook(harmony, m, HitEffects);
                    }
                }
            }

            var spatial = AccessTools.TypeByName("Audio.SpatialSystem.SpatialAudioSystem");
            if (spatial != null)
            {
                any |= Hook(harmony, AccessTools.Method(spatial, "Update"), SpatialAudio);
                any |= Hook(harmony, AccessTools.Method(spatial, "LateUpdate"), SpatialAudio);
            }

            var sainManager = AccessTools.TypeByName("SAIN.Components.BotManagerComponent");
            if (sainManager != null)
            {
                any |= Hook(harmony, AccessTools.Method(sainManager, "ManualUpdate"), SainManager);
            }

            var hearing = AccessTools.TypeByName("SAIN.Classes.Bot.Sense.Hearing.HearingSensor");
            if (hearing != null)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(hearing))
                {
                    if ((m.Name == "ReactToHeardSound" || m.Name == "ReactToBulletFlyBy") && m.IsPublic)
                    {
                        any |= Hook(harmony, m, SainHearing);
                    }
                }
            }

            any |= Hook(harmony, AccessTools.Method(typeof(EnemyInfo), nameof(EnemyInfo.CheckLookEnemy)), BotVision);

            var path = AccessTools.TypeByName("SAIN.SAINComponent.Classes.EnemyClasses.SAINEnemyPath");
            if (path != null)
            {
                any |= Hook(harmony, AccessTools.Method(path, "CheckCalcPath"), SainPaths);
            }

            var cover = AccessTools.TypeByName("SAIN.SAINComponent.SubComponents.CoverFinder.CoverAnalyzer");
            if (cover != null)
            {
                any |= Hook(harmony, AccessTools.Method(cover, "CheckCreateNewCoverPoint"), SainCover);
                any |= Hook(harmony, AccessTools.Method(cover, "RecheckCoverPoint"), SainCover);
            }

            return any;
        }

        private static bool Hook(Harmony harmony, System.Reflection.MethodBase target, int section)
        {
            if (target == null)
            {
                return false;
            }

            var timer = typeof(SpikeProfiler).GetNestedType("T" + section, System.Reflection.BindingFlags.NonPublic);
            if (timer == null)
            {
                return false;
            }

            // Highest priority so the timer brackets every other patch on the method, including replacements.
            harmony.Patch(target,
                prefix: new HarmonyMethod(timer.GetMethod("Prefix")) { priority = Priority.First },
                postfix: new HarmonyMethod(timer.GetMethod("Postfix")) { priority = Priority.Last });
            return true;
        }

        private static void Add(int section, long start)
        {
            Ticks[section] += Stopwatch.GetTimestamp() - start;
        }

        // One tiny class per section: Harmony patch methods must be static and non-generic.
        private static class T0 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(0, __state); }
        private static class T1 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(1, __state); }
        private static class T2 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(2, __state); }
        private static class T3 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(3, __state); }
        private static class T4 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(4, __state); }
        private static class T5 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(5, __state); }
        private static class T6 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(6, __state); }
        private static class T7 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(7, __state); }
        private static class T8 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(8, __state); }
        private static class T9 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(9, __state); }
        private static class T10 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(10, __state); }
        private static class T11 { public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); public static void Postfix(long __state) => Add(11, __state); }

        /// <summary>Called once per frame (from PerfOverlay.Update) with the previous frame's duration.</summary>
        internal static void EndFrame(float frameSeconds, bool inRaid, int bots)
        {
            var gc0 = GC.CollectionCount(0);
            var gc2 = GC.CollectionCount(2);
            var dGc0 = _lastGc0 < 0 ? 0 : gc0 - _lastGc0;
            var dGc2 = _lastGc2 < 0 ? 0 : gc2 - _lastGc2;
            _lastGc0 = gc0;
            _lastGc2 = gc2;

            var frameMs = frameSeconds * 1000f;
            var typical = Typical();
            Recent[_recentIndex] = frameMs;
            _recentIndex = (_recentIndex + 1) % Recent.Length;
            if (_recentCount < Recent.Length)
            {
                _recentCount++;
            }

            if (inRaid && Plugin.SpikeProfilerEnabled.Value && _recentCount >= 30 &&
                frameMs >= Plugin.SpikeThresholdMs.Value && frameMs >= typical * 2f)
            {
                var spike = new Spike
                {
                    Time = UnityEngine.Time.time,
                    FrameMs = frameMs,
                    SectionMs = new float[Names.Length],
                    Gc0 = dGc0,
                    Gc2 = dGc2,
                    Bots = bots
                };
                for (var i = 0; i < Names.Length; i++)
                {
                    spike.SectionMs[i] = (float)(Ticks[i] * MsPerTick);
                }

                Last = spike;
                if (Spikes.Count < 5000)
                {
                    Spikes.Add(spike);
                }
            }

            for (var i = 0; i < Names.Length; i++)
            {
                var ms = (float)(Ticks[i] * MsPerTick);
                AverageMs[i] = AverageMs[i] * 0.97f + ms * 0.03f;
                if (inRaid)
                {
                    RaidTotalMs[i] += ms;
                }
            }

            if (inRaid)
            {
                _raidFrames++;
                _raidFrameMs += frameMs;
            }

            Array.Clear(Ticks, 0, Ticks.Length);
        }

        /// <summary>Top sections by smoothed ms per frame, for the overlay.</summary>
        internal static string DescribeAverages(int count)
        {
            var order = new List<int>(Names.Length);
            for (var i = 0; i < Names.Length; i++)
            {
                order.Add(i);
            }

            order.Sort((a, b) => AverageMs[b].CompareTo(AverageMs[a]));
            var sb = new StringBuilder();
            for (var k = 0; k < count && k < order.Count; k++)
            {
                var i = order[k];
                if (k > 0)
                {
                    sb.Append(", ");
                }

                sb.AppendFormat(CultureInfo.InvariantCulture, "{0} {1:0.00}", Names[i], AverageMs[i]);
            }

            return sb.ToString();
        }

        /// <summary>Average ms per frame for every section over the raid; resets the totals.</summary>
        internal static string FlushAverages(string map)
        {
            if (_raidFrames == 0)
            {
                return null;
            }

            var sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "SPT Optimizer main-thread breakdown [{0}]: average frame {1:0.00} ms over {2} frames; per frame:", map,
                _raidFrameMs / _raidFrames, _raidFrames);
            for (var i = 0; i < Names.Length; i++)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, " {0} {1:0.00}", Names[i], RaidTotalMs[i] / _raidFrames);
                sb.Append(i < Names.Length - 1 ? "," : ".");
            }

            sb.Append(" (bot logic, bot brains, SAIN manager, world tick and spatial audio don't overlap; the rest are " +
                      "parts of them.)");
            Array.Clear(RaidTotalMs, 0, RaidTotalMs.Length);
            _raidFrames = 0;
            _raidFrameMs = 0;
            return sb.ToString();
        }

        private static float Typical()
        {
            if (_recentCount == 0)
            {
                return 0f;
            }

            Array.Copy(Recent, SortBuffer, _recentCount);
            Array.Sort(SortBuffer, 0, _recentCount);
            return SortBuffer[_recentCount / 2];
        }

        internal static string Describe(Spike s)
        {
            if (s == null)
            {
                return "none yet";
            }

            var sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.0} ms", s.FrameMs);
            float timed = 0;
            var order = new List<int>();
            foreach (var i in TopLevel)
            {
                timed += s.SectionMs[i];
            }

            for (var i = 0; i < Names.Length; i++)
            {
                order.Add(i);
            }

            order.Sort((a, b) => s.SectionMs[b].CompareTo(s.SectionMs[a]));
            for (var k = 0; k < 3; k++)
            {
                var i = order[k];
                if (s.SectionMs[i] >= 0.5f)
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture, ", {0} {1:0.0}", Names[i], s.SectionMs[i]);
                }
            }

            if (s.Gc0 > 0 || s.Gc2 > 0)
            {
                sb.Append(s.Gc2 > 0 ? ", FULL GC" : ", GC");
            }

            sb.AppendFormat(CultureInfo.InvariantCulture, ", untimed ~{0:0.0}", Math.Max(0f, s.FrameMs - timed));
            return sb.ToString();
        }

        /// <summary>Writes the raid's spikes and returns a one-line summary (null when there were none).</summary>
        internal static string Flush(string map)
        {
            if (Spikes.Count == 0)
            {
                return null;
            }

            try
            {
                var dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "SPT-Optimizer");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "spikes.csv");
                var header = !File.Exists(file);
                var totals = new double[Names.Length];
                int gcSpikes = 0;
                double frameTotal = 0;
                using (var w = new StreamWriter(file, append: true))
                {
                    if (header)
                    {
                        w.WriteLine("date,map,raid_time_s,frame_ms,gc0,gc2,bots," + string.Join(",", Array.ConvertAll(Names, n => n.Replace(' ', '_'))) + ",version");
                    }

                    var date = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    foreach (var s in Spikes)
                    {
                        var sb = new StringBuilder();
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0},{1},{2:0.0},{3:0.0},{4},{5},{6}", date, map, s.Time,
                            s.FrameMs, s.Gc0, s.Gc2, s.Bots);
                        for (var i = 0; i < Names.Length; i++)
                        {
                            sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:0.00}", s.SectionMs[i]);
                            totals[i] += s.SectionMs[i];
                        }

                        sb.Append(',').Append(Plugin.Version);
                        w.WriteLine(sb.ToString());
                        frameTotal += s.FrameMs;
                        if (s.Gc0 > 0 || s.Gc2 > 0)
                        {
                            gcSpikes++;
                        }
                    }
                }

                var summary = new StringBuilder();
                summary.AppendFormat(CultureInfo.InvariantCulture,
                    "SPT Optimizer spikes [{0}]: {1} spikes, average {2:0.0} ms, {3} with GC. Average per spike:", map,
                    Spikes.Count, frameTotal / Spikes.Count, gcSpikes);
                for (var i = 0; i < Names.Length; i++)
                {
                    summary.AppendFormat(CultureInfo.InvariantCulture, " {0} {1:0.0}", Names[i], totals[i] / Spikes.Count);
                    summary.Append(i < Names.Length - 1 ? "," : ".");
                }

                return summary + " Details: " + file;
            }
            catch (Exception ex)
            {
                return "SPT Optimizer: could not write spikes.csv: " + ex.Message;
            }
            finally
            {
                Spikes.Clear();
                Last = null;
            }
        }
    }
}
