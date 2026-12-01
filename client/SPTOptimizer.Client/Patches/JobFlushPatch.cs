using HarmonyLib;
using Unity.Jobs;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// Unity only hands scheduled jobs to worker threads at its next sync point unless someone calls
    /// <see cref="JobHandle.ScheduleBatchedJobs"/>. SAIN schedules its vision and cover raycast batches, waits a frame and
    /// calls Complete(); without a flush the batch can still be sitting in the queue then, and Complete() runs it on the
    /// main thread. Flushing right after every batch is scheduled lets the workers start immediately.
    /// </summary>
    internal static class JobFlushPatch
    {
        internal static long Flushes;

        public static bool Install(Harmony harmony)
        {
            var postfix = new HarmonyMethod(typeof(JobFlushPatch), nameof(Postfix));
            var patched = false;
            foreach (var type in new[] { typeof(RaycastCommand), typeof(SpherecastCommand) })
            {
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                {
                    if (method.IsStatic && method.Name == "ScheduleBatch")
                    {
                        harmony.Patch(method, postfix: postfix);
                        patched = true;
                    }
                }
            }

            return patched;
        }

        private static void Postfix()
        {
            if (Plugin.FlushRaycastJobs.Value)
            {
                JobHandle.ScheduleBatchedJobs();
                Flushes++;
            }
        }
    }
}
