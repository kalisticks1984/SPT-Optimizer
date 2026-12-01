using System;
using System.Reflection;
using HarmonyLib;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// When Fika is installed, every raid you start is a hosted raid. The host serializes every bot's state (and its own
    /// player state) at the send rate (20 Hz on Medium) and hands it to LiteNetLib, even when no client is connected.
    /// This skips those sends while the host has zero connected peers. Fika is reached by reflection; without Fika the
    /// patch simply isn't installed.
    /// </summary>
    internal static class FikaSoloPatch
    {
        internal static long Skipped;

        private static PropertyInfo _serverInstance; // Singleton<FikaServer>.Instance
        private static PropertyInfo _netServer;      // FikaServer.NetServer
        private static PropertyInfo _peersCount;     // NetManager.ConnectedPeersCount

        public static bool Install(Harmony harmony)
        {
            var botStateManager = AccessTools.TypeByName("Fika.Core.Main.Components.BotStateManager");
            var serverPacketSender = AccessTools.TypeByName("Fika.Core.Main.PacketHandlers.ServerPacketSender");
            var fikaServer = AccessTools.TypeByName("Fika.Core.Networking.FikaServer");
            if (botStateManager == null || fikaServer == null)
            {
                Plugin.Log.LogInfo("SPT Optimizer: Fika not found; Fika solo send skip not needed.");
                return true;
            }

            var singleton = AccessTools.TypeByName("Comfort.Common.Singleton`1")?.MakeGenericType(fikaServer);
            _serverInstance = singleton == null ? null : AccessTools.Property(singleton, "Instance");
            _netServer = AccessTools.Property(fikaServer, "NetServer");
            _peersCount = _netServer == null ? null : AccessTools.Property(_netServer.PropertyType, "ConnectedPeersCount");
            if (_serverInstance == null || _peersCount == null)
            {
                return false;
            }

            var prefix = new HarmonyMethod(typeof(FikaSoloPatch), nameof(Prefix));
            var sendBatch = AccessTools.Method(botStateManager, "SendBatchStates");
            if (sendBatch == null)
            {
                return false;
            }

            harmony.Patch(sendBatch, prefix: prefix);
            var sendPlayer = serverPacketSender == null ? null : AccessTools.Method(serverPacketSender, "SendPlayerState");
            if (sendPlayer != null)
            {
                harmony.Patch(sendPlayer, prefix: prefix);
            }

            return true;
        }

        private static bool Prefix()
        {
            if (!Plugin.FikaSoloSkip.Value)
            {
                return true;
            }

            try
            {
                var server = _serverInstance.GetValue(null, null);
                var net = server == null ? null : _netServer.GetValue(server, null);
                if (net != null && (int)_peersCount.GetValue(net, null) == 0)
                {
                    Skipped++;
                    return false;
                }
            }
            catch (Exception)
            {
                // Anything unexpected: let Fika send as usual.
            }

            return true;
        }
    }
}
