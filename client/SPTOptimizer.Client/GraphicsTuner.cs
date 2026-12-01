using UnityEngine;

namespace SPTOptimizer.Client
{
    /// <summary>
    /// Caps a few global render settings that cost main-thread / render-thread time on a 6-core CPU:
    ///  * shadow cascades: every cascade draws the shadow casters in its range again,
    ///  * shadow distance: how far shadow casters are drawn,
    ///  * LOD bias: how far objects keep their detailed models (and draw calls).
    /// Nothing is written to the game's settings files; the caps are applied at runtime, re-checked every second (the
    /// game re-applies its own values when settings change), and the game's values are put back when a cap is set to 0.
    /// </summary>
    internal class GraphicsTuner : MonoBehaviour
    {
        /// <summary>
        /// The game gives every layer of the main camera the Overall Visibility distance (up to 3000 m). Loose loot,
        /// corpses and spent shell casings are small, numerous, and invisible at that range anyway, but each one still
        /// costs culling and draw calls (and shadow draws) out to that distance. This lowers just those layers. With a
        /// cap set to 0, the game's value comes back the next time it applies Overall Visibility (settings or new raid).
        /// </summary>
        private static void ApplyLayerCulling()
        {
            // Never touch CameraManager.Instance unless the game has created it: the getter creates the manager on
            // first use, and game code treats CameraManager.Exist as "a camera is set up" (audio distances, SSR
            // state...). Creating it early from here makes those paths throw in menus. Only act in a raid.
            if (!EFT.CameraControl.CameraManager.Exist
                || !Comfort.Common.Singleton<EFT.GameWorld>.Instantiated)
            {
                return;
            }

            Camera cam;
            try
            {
                cam = EFT.CameraControl.CameraManager.Instance.Camera;
            }
            catch
            {
                return;
            }

            if (cam == null)
            {
                return;
            }

            var distances = cam.layerCullDistances;
            var changed = false;
            changed |= Cap(distances, (int)LayersMaskController.LootLayer, Plugin.LootCullDistance.Value);
            changed |= Cap(distances, LayersMaskController.DeadbodyLayer, Plugin.CorpseCullDistance.Value);
            changed |= Cap(distances, LayersMaskController.ShellsLayer, Plugin.ShellCullDistance.Value);
            if (changed)
            {
                cam.layerCullDistances = distances;
            }
        }

        private static bool Cap(float[] distances, int layer, float cap)
        {
            if (cap <= 0f || layer <= 0 || layer >= distances.Length)
            {
                return false;
            }

            var current = distances[layer];
            if (current > 0f && current <= cap + 0.01f)
            {
                return false;
            }

            distances[layer] = cap;
            return true;
        }

        private float _next;
        private int _origCascades = -1;
        private float _origShadowDistance = -1f;
        private float _origLodBias = -1f;

        private void Update()
        {
            if (Time.realtimeSinceStartup < _next)
            {
                return;
            }

            _next = Time.realtimeSinceStartup + 1f;

            var cascadeCap = Plugin.ShadowCascadesCap.Value;
            if (cascadeCap > 0 && QualitySettings.shadowCascades > cascadeCap)
            {
                _origCascades = QualitySettings.shadowCascades;
                QualitySettings.shadowCascades = cascadeCap;
            }
            else if (cascadeCap == 0 && _origCascades > 0)
            {
                QualitySettings.shadowCascades = _origCascades;
                _origCascades = -1;
            }

            var distanceCap = Plugin.ShadowDistanceCap.Value;
            if (distanceCap > 0f && QualitySettings.shadowDistance > distanceCap + 0.01f)
            {
                _origShadowDistance = QualitySettings.shadowDistance;
                QualitySettings.shadowDistance = distanceCap;
            }
            else if (distanceCap <= 0f && _origShadowDistance > 0f)
            {
                QualitySettings.shadowDistance = _origShadowDistance;
                _origShadowDistance = -1f;
            }

            ApplyLayerCulling();

            var lodCap = Plugin.LodBiasCap.Value;
            if (lodCap > 0f && QualitySettings.lodBias > lodCap + 0.01f)
            {
                _origLodBias = QualitySettings.lodBias;
                QualitySettings.lodBias = lodCap;
            }
            else if (lodCap <= 0f && _origLodBias > 0f)
            {
                QualitySettings.lodBias = _origLodBias;
                _origLodBias = -1f;
            }
        }
    }
}
