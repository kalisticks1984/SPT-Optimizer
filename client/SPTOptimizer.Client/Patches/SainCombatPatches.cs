using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// SAIN work that piles up the moment a fight starts, all synchronous on the main thread:
    ///
    ///  * Hearing: every sound a bot hears (each gunshot, each bullet flying by, footsteps) runs
    ///    <c>HearingDispersion.GetRandomReachablePointAroundPlayer</c>: up to 20 rounds of NavMesh.SamplePosition plus
    ///    NavMesh.CalculatePath, and a new corners array each time. A full-auto burst heard by several bots repeats it for
    ///    every round. The result is cached per bot and heard player for a short time (while that player hasn't moved
    ///    much and the search radius is similar), and the number of tries is capped.
    ///  * Enemy paths: <c>SAINEnemyPath</c> limits recalculation per bot, but nothing limits it across bots, so when a
    ///    fight starts many bots recalculate in the same frame. A per-frame budget spreads them over a few frames.
    ///  * Cover: each cover candidate costs NavMesh samples, a path and raycasts. A per-frame budget across all bots;
    ///    skipped candidates are retried on the bot's next pass, and an existing cover point is kept until rechecked.
    /// </summary>
    internal static class SainCombatPatches
    {
        private sealed class HearEntry
        {
            public float Time;
            public Vector3 PlayerPos;
            public float Radius;
            public Vector3 Result;
            public bool Ok;
        }

        private static readonly ConditionalWeakTable<object, Dictionary<object, HearEntry>> HearCache =
            new ConditionalWeakTable<object, Dictionary<object, HearEntry>>();

        private static Func<object, Vector3> _playerPosition;

        private static int _pathFrame = -1;
        private static int _pathsThisFrame;
        private static int _coverFrame = -1;
        private static int _coverThisFrame;

        internal static long HearingCacheHits;
        internal static long HearingComputed;
        internal static long PathsDeferred;
        internal static long CoverDeferred;

        public static bool Install(Harmony harmony)
        {
            var dispersion = AccessTools.TypeByName("SAIN.Classes.Bot.Sense.Hearing.HearingDispersion");
            var playerComponent = AccessTools.TypeByName("SAIN.Components.PlayerComponentSpace.PlayerComponent");
            var enemyPath = AccessTools.TypeByName("SAIN.SAINComponent.Classes.EnemyClasses.SAINEnemyPath");
            var coverAnalyzer = AccessTools.TypeByName("SAIN.SAINComponent.SubComponents.CoverFinder.CoverAnalyzer");
            if (dispersion == null && enemyPath == null && coverAnalyzer == null)
            {
                Plugin.Log.LogInfo("SPT Optimizer: SAIN not found; SAIN combat patches not needed.");
                return true;
            }

            var installed = false;

            var reach = dispersion == null ? null : AccessTools.Method(dispersion, "GetRandomReachablePointAroundPlayer");
            var position = playerComponent == null ? null : AccessTools.PropertyGetter(playerComponent, "Position");
            if (reach != null && position != null && reach.GetParameters().Length == 6)
            {
                _playerPosition = BuildVector3Getter(position);
                harmony.Patch(reach,
                    prefix: new HarmonyMethod(typeof(SainCombatPatches), nameof(HearPrefix)),
                    postfix: new HarmonyMethod(typeof(SainCombatPatches), nameof(HearPostfix)));
                installed = true;
            }
            else
            {
                Plugin.Log.LogWarning("SPT Optimizer: SAIN hearing method not found; hearing cache off.");
            }

            var shallCalc = enemyPath == null ? null : AccessTools.Method(enemyPath, "ShallCalcNewPath", new[] { typeof(float) });
            if (shallCalc != null)
            {
                harmony.Patch(shallCalc,
                    prefix: new HarmonyMethod(typeof(SainCombatPatches), nameof(PathPrefix)),
                    postfix: new HarmonyMethod(typeof(SainCombatPatches), nameof(PathPostfix)));
                installed = true;
            }

            var create = coverAnalyzer == null ? null : AccessTools.Method(coverAnalyzer, "CheckCreateNewCoverPoint");
            var recheck = coverAnalyzer == null ? null : AccessTools.Method(coverAnalyzer, "RecheckCoverPoint");
            if (create != null && create.GetParameters().Length == 6)
            {
                harmony.Patch(create, prefix: new HarmonyMethod(typeof(SainCombatPatches), nameof(CoverCreatePrefix)));
                installed = true;
            }

            if (recheck != null && recheck.GetParameters().Length == 5)
            {
                harmony.Patch(recheck, prefix: new HarmonyMethod(typeof(SainCombatPatches), nameof(CoverRecheckPrefix)));
                installed = true;
            }

            return installed;
        }

        // ---- Hearing ----
        // GetRandomReachablePointAroundPlayer(PlayerComponent playerComp, float radius, float height, out Vector3 result,
        //                                     float navSampleRange, int maxTries)

        private static bool HearPrefix(object __instance, object __0, float __1, ref Vector3 __3, ref int __5,
            ref bool __result)
        {
            var ttl = Plugin.SainHearingCache.Value;
            var maxTries = Plugin.SainHearingMaxTries.Value;
            if (maxTries > 0 && __5 > maxTries)
            {
                __5 = maxTries;
            }

            if (ttl <= 0f || __0 == null)
            {
                return true;
            }

            var cache = HearCache.GetOrCreateValue(__instance);
            if (!cache.TryGetValue(__0, out var e))
            {
                return true;
            }

            var now = Time.time;
            if (now - e.Time > ttl || Mathf.Abs(__1 - e.Radius) > Mathf.Max(2f, e.Radius * 0.25f))
            {
                return true;
            }

            Vector3 pos;
            try
            {
                pos = _playerPosition(__0);
            }
            catch
            {
                return true;
            }

            if ((pos - e.PlayerPos).sqrMagnitude > 2.25f)
            {
                return true; // moved more than 1.5 m
            }

            __3 = e.Result;
            __result = e.Ok;
            HearingCacheHits++;
            return false;
        }

        private static void HearPostfix(object __instance, object __0, float __1, Vector3 __3, bool __result,
            bool __runOriginal)
        {
            if (!__runOriginal || Plugin.SainHearingCache.Value <= 0f || __0 == null)
            {
                return;
            }

            HearingComputed++;
            Vector3 pos;
            try
            {
                pos = _playerPosition(__0);
            }
            catch
            {
                return;
            }

            var cache = HearCache.GetOrCreateValue(__instance);
            if (!cache.TryGetValue(__0, out var e))
            {
                if (cache.Count > 64)
                {
                    cache.Clear();
                }

                e = new HearEntry();
                cache[__0] = e;
            }

            e.Time = Time.time;
            e.PlayerPos = pos;
            e.Radius = __1;
            e.Result = __3;
            e.Ok = __result;
        }

        // ---- Enemy paths ----

        private static bool PathPrefix(ref bool __result)
        {
            var budget = Plugin.SainPathBudget.Value;
            if (budget <= 0)
            {
                return true;
            }

            if (_pathFrame != Time.frameCount)
            {
                _pathFrame = Time.frameCount;
                _pathsThisFrame = 0;
            }

            if (_pathsThisFrame < budget)
            {
                return true;
            }

            // Budget used up: don't recalculate this frame. The bot's own timer isn't touched, so it asks again next frame.
            __result = false;
            PathsDeferred++;
            return false;
        }

        private static void PathPostfix(bool __result, bool __runOriginal)
        {
            if (__runOriginal && __result)
            {
                _pathsThisFrame++;
            }
        }

        // ---- Cover ----

        private static bool CoverBudgetAvailable()
        {
            var budget = Plugin.SainCoverBudget.Value;
            if (budget <= 0)
            {
                return true;
            }

            if (_coverFrame != Time.frameCount)
            {
                _coverFrame = Time.frameCount;
                _coverThisFrame = 0;
            }

            if (_coverThisFrame < budget)
            {
                _coverThisFrame++;
                return true;
            }

            CoverDeferred++;
            return false;
        }

        // CheckCreateNewCoverPoint(Collider, Vector3 target, Vector3 bot, Vector3 dir, out CoverPoint, out string reason)
        // The out CoverPoint (__4) is left untouched: the caller's local is zero-initialized, i.e. null.
        private static bool CoverCreatePrefix(ref string __5, ref bool __result)
        {
            if (CoverBudgetAvailable())
            {
                return true;
            }

            __5 = "deferred by SPT Optimizer";
            __result = false; // not a cover point this pass; the collider is retried on the next pass
            return false;
        }

        // RecheckCoverPoint(CoverPoint, Vector3 target, Vector3 dir, Vector3 bot, out string reason)
        private static bool CoverRecheckPrefix(ref string __4, ref bool __result)
        {
            if (CoverBudgetAvailable())
            {
                return true;
            }

            __4 = null;
            __result = true; // keep the existing cover point until it can be rechecked
            return false;
        }

        private static Func<object, Vector3> BuildVector3Getter(MethodInfo getter)
        {
            var dm = new DynamicMethod("SptOpt_GetVector3", typeof(Vector3), new[] { typeof(object) },
                typeof(SainCombatPatches).Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, getter.DeclaringType);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Ret);
            return (Func<object, Vector3>)dm.CreateDelegate(typeof(Func<object, Vector3>));
        }
    }
}
