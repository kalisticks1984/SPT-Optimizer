using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// While you aim through a magnified scope, <see cref="OpticCameraManager"/> renders the scene a second time into a
    /// 1024x1024 HDR texture, with its own culling, shadow pass and SSR. This makes that second render cheaper:
    ///  * caps the texture resolution (the lens covers a few hundred pixels on a 1080p screen),
    ///  * turns SSR off on the scope camera only,
    ///  * renders the scope's shadows over a shorter distance (fewer shadow casters drawn by the CPU).
    /// </summary>
    internal static class OpticPatches
    {
        public static bool Install(Harmony harmony)
        {
            var type = typeof(OpticCameraManager);
            var setResolution = AccessTools.Method(type, nameof(OpticCameraManager.SetResolution));
            var setSsr = AccessTools.Method(type, nameof(OpticCameraManager.SetSSR));
            var init = AccessTools.Method(type, nameof(OpticCameraManager.Init));
            if (setResolution == null || init == null)
            {
                return false;
            }

            harmony.Patch(setResolution, prefix: new HarmonyMethod(typeof(OpticPatches), nameof(ResolutionPrefix)));
            harmony.Patch(init, postfix: new HarmonyMethod(typeof(OpticPatches), nameof(InitPostfix)));
            if (setSsr != null)
            {
                harmony.Patch(setSsr, prefix: new HarmonyMethod(typeof(OpticPatches), nameof(SsrPrefix)));
            }

            return true;
        }

        private static void ResolutionPrefix(ref int __0)
        {
            var cap = Plugin.ScopeResolution.Value;
            if (cap > 0 && __0 > cap)
            {
                __0 = cap;
            }
        }

        private static void SsrPrefix(ref bool __0)
        {
            if (Plugin.ScopeNoSsr.Value)
            {
                __0 = false;
            }
        }

        private static void InitPostfix(OpticCameraManager __instance)
        {
            var cam = __instance.Camera;
            if (cam != null && cam.GetComponent<OpticShadowLimiter>() == null)
            {
                cam.gameObject.AddComponent<OpticShadowLimiter>();
            }
        }
    }

    /// <summary>Shortens the shadow distance only while the scope camera renders.</summary>
    internal class OpticShadowLimiter : MonoBehaviour
    {
        private float _saved = -1f;

        private void OnPreCull()
        {
            var cap = Plugin.ScopeShadowDistance.Value;
            if (cap <= 0f)
            {
                return;
            }

            _saved = QualitySettings.shadowDistance;
            if (_saved > cap)
            {
                QualitySettings.shadowDistance = cap;
            }
        }

        private void OnPostRender()
        {
            if (_saved >= 0f)
            {
                QualitySettings.shadowDistance = _saved;
                _saved = -1f;
            }
        }
    }
}
