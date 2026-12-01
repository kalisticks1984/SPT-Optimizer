using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client
{
    /// <summary>
    /// SPT.Debugging's LoggerClassLogPatch is a postfix on <c>AbstractLogger.Log</c>, i.e. every log call the game makes.
    /// Its only outputs are a BepInEx LogDebug line (not written with BepInEx's default log levels) and, when the server
    /// asks for it, a copy sent to the server. Once SPT.Debugging has fetched that setting and it is off, this removes the
    /// postfix. Nothing else in SPT.Debugging is touched.
    /// </summary>
    internal class SptDebugLogHook : MonoBehaviour
    {
        private float _nextCheck = 5f;
        private int _tries;

        private void Update()
        {
            if (Time.realtimeSinceStartup < _nextCheck)
            {
                return;
            }

            _nextCheck = Time.realtimeSinceStartup + 5f;
            if (!Plugin.RemoveSptDebugLogHook.Value || ++_tries > 24 || TryRemove())
            {
                enabled = false;
            }
        }

        /// <returns>True when finished (removed, or nothing to remove).</returns>
        private static bool TryRemove()
        {
            try
            {
                var pluginType = AccessTools.TypeByName("SPT.Debugging.SPTDebuggingPlugin");
                if (pluginType == null)
                {
                    return true;
                }

                var logLevel = AccessTools.Field(pluginType, "logLevel")?.GetValue(null);
                if (logLevel == null)
                {
                    return false; // SPT.Debugging hasn't fetched its settings yet
                }

                var sendToServer = AccessTools.Field(logLevel.GetType(), "sendToServer")?.GetValue(logLevel);
                if (sendToServer is bool b && b)
                {
                    Plugin.Log.LogInfo("SPT Optimizer: SPT.Debugging is forwarding logs to the server; keeping its log hook.");
                    return true;
                }

                var target = AccessTools.GetDeclaredMethods(typeof(AbstractLogger))
                    .FirstOrDefault(m => m.Name == "Log" && m.GetParameters().Length == 4);
                var info = target == null ? null : Harmony.GetPatchInfo(target);
                if (info == null)
                {
                    return true;
                }

                foreach (var patch in info.Postfixes.Where(p =>
                             p.PatchMethod.DeclaringType?.FullName == "SPT.Debugging.Patches.LoggerClassLogPatch").ToList())
                {
                    new Harmony(patch.owner).Unpatch(target, patch.PatchMethod);
                    Plugin.Log.LogInfo("SPT Optimizer: removed SPT.Debugging's per-log-call hook.");
                }

                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"SPT Optimizer: could not remove SPT.Debugging's log hook: {ex.Message}");
                return true;
            }
        }
    }
}
