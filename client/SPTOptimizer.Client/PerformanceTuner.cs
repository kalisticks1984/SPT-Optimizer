using System;
using System.Diagnostics;
using Comfort.Common;
using EFT;
using UnityEngine;

namespace SPTOptimizer.Client
{
    /// <summary>
    /// Runtime overrides aimed at the main thread, which is what limits Tarkov: one thread runs flat out while the other
    /// cores and the GPU wait on it. Nothing here is written to the game's settings files; values are re-applied every
    /// second because the game re-applies its own when settings change, and a cap of 0 leaves the game's value alone.
    ///
    ///  * Process priority (High by default), so Windows doesn't schedule other work over the game's main thread.
    ///  * Time.maximumDeltaTime: after a hitch Unity runs fixed-step work (physics, fixed-queue players) to catch up for
    ///    up to a third of a second, i.e. up to 20 steps in one frame, which makes the next frame slow too. Capping the
    ///    catch-up at 0.1 s breaks that spiral; during a big hitch game time briefly runs slower instead.
    ///  * Skin weights: two bones per vertex instead of four for skinned meshes (every player and bot body).
    ///  * Overall draw distance on the main camera (all layers except the sky layer the game reserves).
    ///  * Terrain: a higher terrain pixel error (fewer, coarser terrain patches) and shorter tree/detail distances.
    ///  * BSG's internal tuning (EFTHardSettings): distance for weapon/IK animation on other players, and how far spent
    ///    shell casings are simulated.
    /// </summary>
    internal class PerformanceTuner : MonoBehaviour
    {
        private float _next;
        private bool _priorityApplied;
        private float _origMaxDelta = -1f;
        private SkinWeights _origSkin = (SkinWeights)(-1);

        private void Update()
        {
            if (Time.realtimeSinceStartup < _next)
            {
                return;
            }

            _next = Time.realtimeSinceStartup + 1f;
            ApplyPriority();
            ApplyTiming();
            ApplySkinning();

            var inRaid = Singleton<GameWorld>.Instantiated && EFT.CameraControl.CameraManager.Exist;
            if (!inRaid)
            {
                return;
            }

            ApplyDrawDistance();
            ApplyTerrain();
            ApplyHardSettings();
        }

        private void ApplyPriority()
        {
            if (_priorityApplied)
            {
                return;
            }

            _priorityApplied = true;
            var wanted = Plugin.ProcessPriority.Value;
            if (wanted == ProcessPriorityClass.Normal)
            {
                return;
            }

            try
            {
                using (var p = Process.GetCurrentProcess())
                {
                    p.PriorityClass = wanted;
                }

                Plugin.Log.LogInfo($"SPT Optimizer: process priority set to {wanted}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"SPT Optimizer: could not set process priority: {ex.Message}");
            }
        }

        private void ApplyTiming()
        {
            var cap = Plugin.MaxCatchUpSeconds.Value;
            if (cap > 0f)
            {
                if (_origMaxDelta < 0f)
                {
                    _origMaxDelta = Time.maximumDeltaTime;
                }

                if (Mathf.Abs(Time.maximumDeltaTime - cap) > 0.0001f)
                {
                    Time.maximumDeltaTime = cap;
                }
            }
            else if (_origMaxDelta > 0f)
            {
                Time.maximumDeltaTime = _origMaxDelta;
                _origMaxDelta = -1f;
            }
        }

        private void ApplySkinning()
        {
            if (Plugin.TwoBoneSkinning.Value)
            {
                if (QualitySettings.skinWeights != SkinWeights.TwoBones && QualitySettings.skinWeights != SkinWeights.OneBone)
                {
                    _origSkin = QualitySettings.skinWeights;
                    QualitySettings.skinWeights = SkinWeights.TwoBones;
                }
            }
            else if ((int)_origSkin >= 0)
            {
                QualitySettings.skinWeights = _origSkin;
                _origSkin = (SkinWeights)(-1);
            }
        }

        private static void ApplyDrawDistance()
        {
            var cap = Plugin.MaxDrawDistance.Value;
            if (cap <= 0f)
            {
                return;
            }

            var cam = EFT.CameraControl.CameraManager.Instance.Camera;
            if (cam == null)
            {
                return;
            }

            var d = cam.layerCullDistances;
            var changed = false;
            for (var i = 0; i < d.Length; i++)
            {
                if (i == 28)
                {
                    continue; // the game gives this layer 10000 m on purpose (sky / distant scenery)
                }

                if (d[i] <= 0f || d[i] > cap + 0.01f)
                {
                    d[i] = cap;
                    changed = true;
                }
            }

            if (changed)
            {
                cam.layerCullDistances = d;
            }
        }

        private static void ApplyTerrain()
        {
            var pixelError = Plugin.TerrainPixelError.Value;
            var treeDistance = Plugin.TerrainTreeDistance.Value;
            var detailDistance = Plugin.TerrainDetailDistance.Value;
            foreach (var t in Terrain.activeTerrains)
            {
                if (t == null)
                {
                    continue;
                }

                if (pixelError > 0f && t.heightmapPixelError < pixelError)
                {
                    t.heightmapPixelError = pixelError;
                }

                if (treeDistance > 0f && t.treeDistance > treeDistance)
                {
                    t.treeDistance = treeDistance;
                }

                if (detailDistance > 0f && t.detailObjectDistance > detailDistance)
                {
                    t.detailObjectDistance = detailDistance;
                }
            }
        }

        private static void ApplyHardSettings()
        {
            var hs = EFTHardSettings.Instance;
            if (hs == null)
            {
                return;
            }

            var ik = Plugin.MaxIkDistance.Value;
            if (ik > 0f && hs.CULL_GROUNDER > ik)
            {
                hs.CULL_GROUNDER = ik;
            }

            var shells = Plugin.MaxShellDistance.Value;
            if (shells > 0f && hs.FLYING_SHELLS_VISIBLE_DISTANCE > shells)
            {
                hs.FLYING_SHELLS_VISIBLE_DISTANCE = shells;
            }
        }
    }
}
