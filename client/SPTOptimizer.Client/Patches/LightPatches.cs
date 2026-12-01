using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// Two map-light components redo constant work every frame:
    ///  * <c>LightShadowCasterDistance.Update</c> fills a 32-float array and assigns it to
    ///    <c>Light.layerShadowCullDistances</c> (a copy into native light state) every frame, for every light that has the
    ///    component. The value only changes if its cull distance changes, so this applies it once, then again only when
    ///    the distance changes or every 2 seconds as a safety net.
    ///  * <c>AdvancedLight.Update</c> pushes its color and two vectors into its material and re-writes a helper
    ///    transform's rotation every frame. This makes the same writes only when one of those values changed.
    /// </summary>
    internal static class LightPatches
    {
        private sealed class ShadowState
        {
            public float Distance = float.NaN;
            public float NextRefresh;
        }

        private sealed class AdvancedState
        {
            public Material Material;
            public Color Color;
            public Vector3 Scale;
            public Vector3 Shift;
        }

        private static readonly ConditionalWeakTable<LightShadowCasterDistance, ShadowState> Shadow =
            new ConditionalWeakTable<LightShadowCasterDistance, ShadowState>();

        private static readonly ConditionalWeakTable<AdvancedLight, AdvancedState> Advanced =
            new ConditionalWeakTable<AdvancedLight, AdvancedState>();

        private static readonly AccessTools.FieldRef<AdvancedLight, Material> MaterialRef =
            AccessTools.FieldRefAccess<AdvancedLight, Material>("_material");
        private static readonly AccessTools.FieldRef<AdvancedLight, int> ColorIdRef =
            AccessTools.FieldRefAccess<AdvancedLight, int>("_colorID");
        private static readonly AccessTools.FieldRef<AdvancedLight, int> InvSqRadiusIdRef =
            AccessTools.FieldRefAccess<AdvancedLight, int>("_invSqRadiusID");
        private static readonly AccessTools.FieldRef<AdvancedLight, float> LastRadiusRef =
            AccessTools.FieldRefAccess<AdvancedLight, float>("_lastRadius");

        // Looked up on first use rather than in the type initializer (engine call; keeps Install testable offline).
        private static int _cubeHelperScale = -1;
        private static int _cubeHelperShift = -1;

        internal static long ShadowSkips;
        internal static long AdvancedSkips;

        public static bool Install(Harmony harmony)
        {
            var shadow = AccessTools.Method(typeof(LightShadowCasterDistance), nameof(LightShadowCasterDistance.Update));
            var advanced = AccessTools.Method(typeof(AdvancedLight), nameof(AdvancedLight.Update));
            if (shadow == null && advanced == null)
            {
                return false;
            }

            if (shadow != null)
            {
                harmony.Patch(shadow, prefix: new HarmonyMethod(typeof(LightPatches), nameof(ShadowPrefix)));
            }

            if (advanced != null)
            {
                harmony.Patch(advanced, prefix: new HarmonyMethod(typeof(LightPatches), nameof(AdvancedPrefix)));
            }

            return true;
        }

        private static bool ShadowPrefix(LightShadowCasterDistance __instance)
        {
            if (!Plugin.LightUpdateFix.Value)
            {
                return true;
            }

            var state = Shadow.GetOrCreateValue(__instance);
            var now = Time.time;
            if (state.Distance == __instance._cullDistance && now < state.NextRefresh)
            {
                ShadowSkips++;
                return false;
            }

            state.Distance = __instance._cullDistance;
            state.NextRefresh = now + 1.5f + Random.value; // staggered, ~every 2 s
            return true;
        }

        private static bool AdvancedPrefix(AdvancedLight __instance)
        {
            if (!Plugin.LightUpdateFix.Value)
            {
                return true;
            }

            var material = MaterialRef(__instance);
            if (material == null)
            {
                return true; // not initialized yet; let the original deal with it
            }

            Vector3 scale;
            Vector3 shift;
            var helper = __instance.CubeControlHelper;
            if (helper != null && !__instance.FullScreen)
            {
                scale = helper.localScale;
                shift = helper.localPosition;
                if (helper.localRotation != Quaternion.identity)
                {
                    helper.localRotation = Quaternion.identity;
                }
            }
            else
            {
                scale = Vector3.one;
                shift = Vector3.zero;
            }

            __instance.CubeScale = scale;
            __instance.CubeShift = shift;

            var state = Advanced.GetOrCreateValue(__instance);
            var fresh = !ReferenceEquals(state.Material, material);
            var changed = false;

            if (fresh || state.Color != __instance.Color)
            {
                material.SetColor(ColorIdRef(__instance), __instance.Color);
                state.Color = __instance.Color;
                changed = true;
            }

            // Same radius handling as the original.
            ref var lastRadius = ref LastRadiusRef(__instance);
            if (lastRadius != __instance.Radius)
            {
                lastRadius = __instance.Radius;
                __instance.Radius = Mathf.Max(__instance.Radius, 0f);
                material.SetFloat(InvSqRadiusIdRef(__instance), 1f / (__instance.Radius * __instance.Radius));
                changed = true;
            }

            if (fresh || state.Scale != scale || state.Shift != shift)
            {
                if (_cubeHelperScale < 0)
                {
                    _cubeHelperScale = Shader.PropertyToID("_CubeHelperScale");
                    _cubeHelperShift = Shader.PropertyToID("_CubeHelperShift");
                }

                material.SetVector(_cubeHelperScale, scale);
                material.SetVector(_cubeHelperShift, shift);
                state.Scale = scale;
                state.Shift = shift;
                changed = true;
            }

            state.Material = material;
            if (!changed)
            {
                AdvancedSkips++;
            }

            return false;
        }
    }
}
