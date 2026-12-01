using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using EFT;
using HarmonyLib;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// Moves bot vision raycasts off the main thread.
    ///
    /// For every bot, every enemy and every visible body part, BSG's vision runs two synchronous Physics.Linecast calls
    /// on the main thread: line of sight (<c>EnemyPartVision.DoCastAndCacheObstacles</c>) and "can I shoot it"
    /// (<c>EnemyPart.CheckCanShoot</c>). SAIN calls this for every enemy.
    ///
    /// Those two call sites are rewritten to call <see cref="Linecast"/> instead. It answers with the result of the
    /// same cast computed in a RaycastCommand batch on worker threads (all cores) during the previous frame, as long as
    /// the start and end points moved less than 25 cm and the layer mask is the same; otherwise it does the synchronous
    /// cast as before. Either way it queues a fresh cast for the next frame. Each frame's casts are scheduled in one
    /// batch in LateUpdate (they run while the frame renders) and collected before the next physics step.
    ///
    /// Result: vision and can-shoot answers can be one frame old (6-30 ms), against bot reaction times of hundreds of
    /// milliseconds. If a cached hit's collider no longer exists, the synchronous cast is used.
    /// </summary>
    internal static class AsyncVisionCasts
    {
        private sealed class Entry
        {
            public bool Ready;
            public bool Requested;
            public int Frame;
            public Vector3 Start;
            public Vector3 End;
            public int Mask;
            public bool DidHit;
            public RaycastHit Hit;
        }

        private struct Request
        {
            public Entry Entry;
            public Vector3 Start;
            public Vector3 End;
            public int Mask;
        }

        private const float Tolerance = 0.25f;
        private const float ToleranceSqr = Tolerance * Tolerance;
        private const int MaxAgeFrames = 3;

        private static readonly MethodInfo PhysicsLinecast = AccessTools.Method(typeof(Physics), nameof(Physics.Linecast),
            new[] { typeof(Vector3), typeof(Vector3), typeof(RaycastHit).MakeByRefType(), typeof(int) });

        private static readonly MethodInfo OurLinecast = AccessTools.Method(typeof(AsyncVisionCasts), nameof(Linecast));

        private static object _currentKey;
        private static readonly Dictionary<object, Entry> Entries = new Dictionary<object, Entry>(4096);
        private static readonly List<Request> Pending = new List<Request>(1024);
        private static readonly List<Request> InFlight = new List<Request>(1024);

        private static NativeArray<RaycastCommand> _commands;
        private static NativeArray<RaycastHit> _results;
        private static JobHandle _handle;
        private static bool _inFlight;
        private static int _patchedSites;

        internal static long Served;
        internal static long SyncCasts;
        internal static int LastBatchSize;

        internal static bool Enabled => Plugin.AsyncVisionCasts.Value && _patchedSites > 0;

        public static bool Install(Harmony harmony)
        {
            if (PhysicsLinecast == null || OurLinecast == null)
            {
                return false;
            }

            var los = AccessTools.Method(typeof(EnemyPartVision), nameof(EnemyPartVision.DoCastAndCacheObstacles));
            var shoot = AccessTools.Method(typeof(EnemyPart), nameof(EnemyPart.CheckCanShoot));
            var transpiler = new HarmonyMethod(typeof(AsyncVisionCasts), nameof(Transpiler));
            var prefix = new HarmonyMethod(typeof(AsyncVisionCasts), nameof(KeyPrefix));
            var finalizer = new HarmonyMethod(typeof(AsyncVisionCasts), nameof(KeyFinalizer));
            foreach (var target in new MethodBase[] { los, shoot })
            {
                if (target != null)
                {
                    harmony.Patch(target, prefix: prefix, transpiler: transpiler, finalizer: finalizer);
                }
            }

            if (_patchedSites == 0)
            {
                Plugin.Log.LogWarning("SPT Optimizer: no vision Linecast call sites found; async vision casts off.");
                return false;
            }

            Plugin.Log.LogInfo($"SPT Optimizer: async vision casts on ({_patchedSites} call sites).");
            return true;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ins in instructions)
            {
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodInfo m &&
                    m == PhysicsLinecast)
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = OurLinecast;
                    _patchedSites++;
                }

                yield return ins;
            }
        }

        private static void KeyPrefix(object __instance)
        {
            _currentKey = __instance;
        }

        private static Exception KeyFinalizer(Exception __exception)
        {
            _currentKey = null;
            return __exception;
        }

        /// <summary>Same signature as Physics.Linecast(Vector3, Vector3, out RaycastHit, int).</summary>
        public static bool Linecast(Vector3 start, Vector3 end, out RaycastHit hitInfo, int layerMask)
        {
            var key = _currentKey;
            if (key == null || !Plugin.AsyncVisionCasts.Value)
            {
                return Physics.Linecast(start, end, out hitInfo, layerMask);
            }

            Harvest();

            if (!Entries.TryGetValue(key, out var e))
            {
                if (Entries.Count > 50000)
                {
                    Entries.Clear(); // safety valve; entries are cheap to rebuild
                }

                e = new Entry();
                Entries[key] = e;
            }

            bool result;
            var served = false;
            hitInfo = default;
            if (e.Ready && e.Mask == layerMask && Time.frameCount - e.Frame <= MaxAgeFrames &&
                (e.Start - start).sqrMagnitude < ToleranceSqr && (e.End - end).sqrMagnitude < ToleranceSqr)
            {
                if (!e.DidHit)
                {
                    served = true;
                }
                else if (e.Hit.collider != null)
                {
                    hitInfo = e.Hit;
                    served = true;
                }
            }

            if (served)
            {
                result = e.DidHit;
                Served++;
            }
            else
            {
                result = Physics.Linecast(start, end, out hitInfo, layerMask);
                SyncCasts++;
            }

            if (!e.Requested)
            {
                e.Requested = true;
                Pending.Add(new Request { Entry = e, Start = start, End = end, Mask = layerMask });
            }

            return result;
        }

        /// <summary>Schedules this frame's queued casts as one batch on the worker threads (LateUpdate).</summary>
        internal static void Flush()
        {
            if (Pending.Count == 0)
            {
                return;
            }

            Harvest();
            var count = Pending.Count;
            EnsureCapacity(count);
            var backfaces = Physics.queriesHitBackfaces;
            for (var i = 0; i < count; i++)
            {
                var r = Pending[i];
                var dir = r.End - r.Start;
                var dist = dir.magnitude;
                var normal = dist > 1e-5f ? dir / dist : Vector3.forward;
                _commands[i] = new RaycastCommand(r.Start, normal,
                    new QueryParameters(r.Mask, false, QueryTriggerInteraction.UseGlobal, backfaces),
                    dist > 1e-5f ? dist : 0f);
                r.Entry.Requested = false;
            }

            InFlight.Clear();
            InFlight.AddRange(Pending);
            Pending.Clear();

            _handle = RaycastCommand.ScheduleBatch(_commands.GetSubArray(0, count), _results.GetSubArray(0, count), 16);
            JobHandle.ScheduleBatchedJobs();
            _inFlight = true;
            LastBatchSize = count;
        }

        /// <summary>Collects the previous batch (FixedUpdate/Update, and on first use in a frame).</summary>
        internal static void Harvest()
        {
            if (!_inFlight)
            {
                return;
            }

            _handle.Complete();
            _inFlight = false;
            var frame = Time.frameCount;
            for (var i = 0; i < InFlight.Count; i++)
            {
                var r = InFlight[i];
                var hit = _results[i];
                var e = r.Entry;
                e.DidHit = hit.colliderInstanceID != 0;
                e.Hit = hit;
                e.Start = r.Start;
                e.End = r.End;
                e.Mask = r.Mask;
                e.Frame = frame;
                e.Ready = true;
            }

            InFlight.Clear();
        }

        internal static void Clear()
        {
            Harvest();
            Entries.Clear();
            Pending.Clear();
        }

        internal static void Dispose()
        {
            if (_inFlight)
            {
                _handle.Complete();
                _inFlight = false;
            }

            if (_commands.IsCreated)
            {
                _commands.Dispose();
            }

            if (_results.IsCreated)
            {
                _results.Dispose();
            }
        }

        private static void EnsureCapacity(int count)
        {
            if (_commands.IsCreated && _commands.Length >= count)
            {
                return;
            }

            var size = Math.Max(1024, Mathf.NextPowerOfTwo(count));
            if (_commands.IsCreated)
            {
                _commands.Dispose();
            }

            if (_results.IsCreated)
            {
                _results.Dispose();
            }

            _commands = new NativeArray<RaycastCommand>(size, Allocator.Persistent);
            _results = new NativeArray<RaycastHit>(size, Allocator.Persistent);
        }
    }

    /// <summary>Drives the batch: collect before physics and scripts, schedule after scripts.</summary>
    internal class AsyncVisionCastsDriver : MonoBehaviour
    {
        private void FixedUpdate()
        {
            AsyncVisionCasts.Harvest();
        }

        private void Update()
        {
            AsyncVisionCasts.Harvest();
        }

        private void LateUpdate()
        {
            if (Plugin.AsyncVisionCasts.Value)
            {
                AsyncVisionCasts.Flush();
            }
        }

        private void OnDestroy()
        {
            AsyncVisionCasts.Dispose();
        }
    }
}
