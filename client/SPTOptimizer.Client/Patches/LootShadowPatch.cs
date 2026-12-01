using System.Collections.Generic;
using EFT.Interactive;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// Every loose loot item is drawn again in each shadow cascade. The game already turns shadows off for loose weapons
    /// and weapon parts (<c>LootItem.TryDisableShadow</c>); this does the same for all loose loot except corpses. The
    /// items are small and mostly on the floor, so their shadows are barely visible, but with high loot multipliers there
    /// are thousands of them.
    /// </summary>
    internal static class LootShadowPatch
    {
        public static bool Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(LootItem), nameof(LootItem.TryDisableShadow),
                new[] { typeof(IEnumerable<Renderer>) });
            if (target == null)
            {
                return false;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(LootShadowPatch), nameof(Prefix)));
            return true;
        }

        private static bool Prefix(LootItem __instance, IEnumerable<Renderer> __0)
        {
            if (!Plugin.LootNoShadows.Value || __instance is Corpse || __instance is ObservedCorpse)
            {
                return true;
            }

            __instance.DisableShadow(__0);
            return false;
        }
    }
}
