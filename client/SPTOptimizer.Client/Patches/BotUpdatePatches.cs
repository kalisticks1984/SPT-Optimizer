using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// Hooks the three per-bot AI updates into <see cref="BotThrottle"/>:
    ///  * <c>BotsList.UpdateByUnity</c>: the game's per-bot update (sensors, aiming, mover, medicine, talk...). Replaced
    ///    by the same loop that skips throttled bots. It also logs bot update exceptions, which the game swallows silently
    ///    (an exception every frame is expensive and otherwise invisible).
    ///  * <c>AICoreController.Update</c>: the bot brains (BigBrain / SAIN layers run here). Same loop, skipping the brains
    ///    of throttled bots.
    ///  * SAIN <c>BotComponent.ManualUpdate</c>: SAIN's own per-bot update, skipped for throttled bots.
    /// </summary>
    internal static class BotUpdatePatches
    {
        internal static long BotExceptions;
        private static int _loggedExceptions;

        private static readonly Dictionary<AICoreAgentBase, BotOwner> AgentOwners = new Dictionary<AICoreAgentBase, BotOwner>();
        private static int _agentMapFrame = -1000;

        private static Func<object, BotOwner> _sainBotOwner;
        private static Func<object, BotOwner> _sainLookOwner;

        public static bool Install(Harmony harmony)
        {
            var botsList = AccessTools.Method(typeof(BotsList), nameof(BotsList.UpdateByUnity));
            var core = AccessTools.Method(typeof(AICoreController), nameof(AICoreController.Update));
            if (botsList == null || core == null)
            {
                return false;
            }

            harmony.Patch(botsList, prefix: new HarmonyMethod(typeof(BotUpdatePatches), nameof(BotsListPrefix)));
            harmony.Patch(core, prefix: new HarmonyMethod(typeof(BotUpdatePatches), nameof(CorePrefix)));

            var sainBot = AccessTools.TypeByName("SAIN.Components.BotComponent");
            var sainUpdate = sainBot == null ? null : AccessTools.Method(sainBot, "ManualUpdate");
            var ownerGetter = sainBot == null ? null : AccessTools.PropertyGetter(sainBot, "BotOwner");
            if (sainUpdate != null && ownerGetter != null)
            {
                _sainBotOwner = BuildGetter(ownerGetter);
                harmony.Patch(sainUpdate, prefix: new HarmonyMethod(typeof(BotUpdatePatches), nameof(SainPrefix)));

                // SAIN's vision pass (SAINBotLookClass.UpdateLook) runs from its own coroutine on fixed updates. It
                // times each enemy check itself (ShallCheckLook passes the real elapsed time), so skipping a pass for
                // a throttled bot just makes the next one cover the gap.
                var look = AccessTools.TypeByName("SAIN.SAINComponent.Classes.SAINBotLookClass");
                var lookUpdate = look == null ? null : AccessTools.Method(look, "UpdateLook", new[] { typeof(float) });
                var lookOwner = look == null ? null : AccessTools.PropertyGetter(look, "BotOwner");
                if (lookUpdate != null && lookOwner != null)
                {
                    _sainLookOwner = BuildGetter(lookOwner);
                    harmony.Patch(lookUpdate, prefix: new HarmonyMethod(typeof(BotUpdatePatches), nameof(SainLookPrefix)));
                }
            }
            else
            {
                Plugin.Log.LogInfo("SPT Optimizer: SAIN not found; throttling the game's bot AI only.");
            }

            return true;
        }

        internal static void Clear()
        {
            AgentOwners.Clear();
            _agentMapFrame = -1000;
        }

        private static bool BotsListPrefix(BotsList __instance)
        {
            var refreshMap = Time.frameCount - _agentMapFrame >= 30;
            if (refreshMap)
            {
                _agentMapFrame = Time.frameCount;
                AgentOwners.Clear();
            }

            foreach (var bot in __instance._botOwners)
            {
                if (bot == null)
                {
                    continue;
                }

                if (refreshMap && bot.Brain?.Agent != null)
                {
                    AgentOwners[bot.Brain.Agent] = bot;
                }

                if (!BotThrottle.ShouldRun(bot))
                {
                    continue;
                }

                try
                {
                    var owed = BotThrottle.OwedTime(bot);
                    if (owed > 0f && bot.BotState == EBotState.Active)
                    {
                        // Memory timers count down by deltaTime; give back the frames this bot skipped.
                        bot.Memory?.ManualUpdate(owed);
                    }

                    bot.UpdateManual();
                }
                catch (Exception ex)
                {
                    BotExceptions++;
                    if (!__instance._loggedErrors.Contains(bot.Id))
                    {
                        __instance._loggedErrors.Add(bot.Id);
                        if (_loggedExceptions++ < 20)
                        {
                            Plugin.Log.LogWarning($"Bot update exception ({bot.name}), repeats every frame it happens: {ex}");
                        }
                    }
                }
            }

            __instance.AddFromList();
            return false;
        }

        private static bool CorePrefix(AICoreController __instance)
        {
            if (!BotThrottle.Enabled)
            {
                return true;
            }

            if (!__instance._enable)
            {
                return false;
            }

            if (__instance._listToDel.Count > 0)
            {
                foreach (var item in __instance._listToDel)
                {
                    __instance._listAgents.Remove(item);
                }
            }

            foreach (var agent in __instance._listAgents)
            {
                if (AgentOwners.TryGetValue(agent, out var bot) && !BotThrottle.ShouldRun(bot))
                {
                    continue;
                }

                try
                {
                    agent.Update();
                }
                catch (Exception)
                {
                    if (!__instance._listOfErrors.Contains(agent) && __instance._errorsPrinted < 10)
                    {
                        __instance._listOfErrors.Add(agent);
                        __instance._errorsPrinted++;
                    }
                }
            }

            return false;
        }

        private static bool SainPrefix(object __instance)
        {
            if (!BotThrottle.Enabled)
            {
                return true;
            }

            BotOwner bot;
            try
            {
                bot = _sainBotOwner(__instance);
            }
            catch
            {
                return true;
            }

            return BotThrottle.ShouldRun(bot);
        }

        private static bool SainLookPrefix(object __instance, ref int __result)
        {
            if (!BotThrottle.Enabled)
            {
                return true;
            }

            BotOwner bot;
            try
            {
                bot = _sainLookOwner(__instance);
            }
            catch
            {
                return true;
            }

            if (BotThrottle.ShouldRun(bot))
            {
                return true;
            }

            __result = 0;
            return false;
        }

        /// <summary>(object instance) => ((Declaring)instance).get_X(), without reflection on every call.</summary>
        private static Func<object, BotOwner> BuildGetter(MethodInfo getter)
        {
            var dm = new DynamicMethod("SptOpt_GetBotOwner", typeof(BotOwner), new[] { typeof(object) },
                typeof(BotUpdatePatches).Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, getter.DeclaringType);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Ret);
            return (Func<object, BotOwner>)dm.CreateDelegate(typeof(Func<object, BotOwner>));
        }
    }
}
