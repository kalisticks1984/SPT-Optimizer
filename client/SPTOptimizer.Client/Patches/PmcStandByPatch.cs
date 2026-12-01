using EFT;
using HarmonyLib;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// OFF by default: it changes behaviour. BSG's StandBy puts a bot to sleep (walks to cover, then Player.Sleep) when
    /// no known enemy or neutral is within the map's sleep distance, and wakes it when one comes within the activate
    /// distance. Scavs have it; SPT's PMC types have <c>CAN_STAND_BY = false</c>, so far-away PMCs always run their full
    /// AI. This turns it on for PMCs as they spawn. The cost: lone PMCs far from everyone stop roaming until someone
    /// comes near.
    /// </summary>
    internal static class PmcStandByPatch
    {
        public static bool Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(BotStandBy), nameof(BotStandBy.InitPoints));
            if (target == null)
            {
                return false;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(PmcStandByPatch), nameof(Prefix)));
            return true;
        }

        private static void Prefix(BotStandBy __instance)
        {
            if (!Plugin.PmcStandBy.Value)
            {
                return;
            }

            var owner = __instance._owner;
            var role = owner?.Profile?.Info?.Settings?.Role;
            if (role != WildSpawnType.pmcBEAR && role != WildSpawnType.pmcUSEC)
            {
                return;
            }

            var mind = owner.Settings?.FileSettings?.Mind;
            if (mind != null)
            {
                mind.CAN_STAND_BY = true;
            }
        }
    }
}
