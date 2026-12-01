using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SPTOptimizer.Client;

namespace SPTOptimizer.Harness
{
    /// <summary>
    /// Runs SPT Optimizer's real startup outside the game:
    ///  1. binds the plugin's config through BepInEx's ConfigFile (catches invalid names and out-of-range defaults),
    ///  2. loads the game, SAIN and Fika assemblies and applies every Harmony patch to them (catches missing targets,
    ///     wrong signatures, failing transpilers and bad field names).
    /// Game code is never executed; patching only rewrites method bodies.
    /// Exit code 0 = every patch installed.
    /// </summary>
    internal static class Program
    {
        private static readonly List<string> SearchDirs = new List<string>();
        private static int _warnings;
        private static int _errors;

        private static int Main(string[] args)
        {
            var spt = args.Length > 0 ? args[0] : @"D:\SPT";
            SearchDirs.Add(Path.Combine(spt, @"EscapeFromTarkov_Data\Managed"));
            SearchDirs.Add(Path.Combine(spt, @"BepInEx\core"));
            SearchDirs.AddRange(Directory.GetDirectories(Path.Combine(spt, @"BepInEx\plugins"), "*", SearchOption.AllDirectories));
            SearchDirs.Add(Path.Combine(spt, @"BepInEx\plugins"));
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            return Run(spt);
        }

        private static int Run(string spt)
        {
            // In the game BepInEx's preloader sets its global paths; ConfigFile's static constructor needs them.
            typeof(BepInEx.Paths).GetMethod("SetExecutablePath", BindingFlags.NonPublic | BindingFlags.Static)?
                .Invoke(null, new object[]
                {
                    Path.Combine(spt, "EscapeFromTarkov.exe"), Path.Combine(spt, "BepInEx"),
                    Path.Combine(spt, @"EscapeFromTarkov_Data\Managed"), new string[0]
                });

            Logger.Listeners.Add(new ConsoleListener());
            var log = Logger.CreateLogSource("SPT Optimizer");

            // Make the game, SAIN and Fika types visible to AccessTools.TypeByName (it only searches loaded assemblies).
            foreach (var name in new[] { "Assembly-CSharp", "Comfort", "Comfort.Unity", "UnityEngine.PhysicsModule",
                         "UnityEngine.TerrainModule", "Unity.Collections" })
            {
                Load(Path.Combine(spt, @"EscapeFromTarkov_Data\Managed", name + ".dll"));
            }

            Load(Path.Combine(spt, @"BepInEx\plugins\SAIN\SAIN.dll"));
            Load(Path.Combine(spt, @"BepInEx\plugins\Fika\Fika.Core.dll"));

            Console.WriteLine("== Config binding");
            var cfgPath = Path.Combine(Path.GetTempPath(), "sptoptimizer-harness.cfg");
            if (File.Exists(cfgPath))
            {
                File.Delete(cfgPath);
            }

            try
            {
                Plugin.BindConfig(new ConfigFile(cfgPath, true));
                Console.WriteLine($"OK: config bound ({File.ReadAllLines(cfgPath).Count(l => l.Contains(" = "))} entries written)");
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL: config binding threw: " + ex);
                return 2;
            }

            Console.WriteLine("== Patches");
            Plugin.Log = log;
            Plugin.Harmony = new Harmony("com.sptoptimizer.harness");
            try
            {
                Plugin.InstallPatches();
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL: InstallPatches threw: " + ex);
                return 3;
            }

            var patched = Plugin.Harmony.GetPatchedMethods().ToList();
            Console.WriteLine($"Installed {Plugin.InstalledCount}, not installed {Plugin.FailedCount}; " +
                              $"{patched.Count} methods patched, {_warnings} warnings, {_errors} errors");
            foreach (var m in patched.OrderBy(m => m.DeclaringType?.FullName))
            {
                var info = Harmony.GetPatchInfo(m);
                Console.WriteLine($"  {m.DeclaringType?.FullName}.{m.Name}  " +
                                  $"[prefix {info.Prefixes.Count}, postfix {info.Postfixes.Count}, " +
                                  $"transpiler {info.Transpilers.Count}, finalizer {info.Finalizers.Count}]");
            }

            return Plugin.FailedCount == 0 && _errors == 0 ? 0 : 1;
        }

        private static void Load(string path)
        {
            try
            {
                Assembly.LoadFrom(path);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"(could not load {Path.GetFileName(path)}: {ex.Message})");
            }
        }

        private static Assembly Resolve(object sender, ResolveEventArgs e)
        {
            var name = new AssemblyName(e.Name).Name + ".dll";
            foreach (var dir in SearchDirs)
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p))
                {
                    return Assembly.LoadFrom(p);
                }
            }

            return null;
        }

        private sealed class ConsoleListener : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs e)
            {
                if (e.Level == LogLevel.Warning)
                {
                    _warnings++;
                }
                else if (e.Level == LogLevel.Error || e.Level == LogLevel.Fatal)
                {
                    _errors++;
                }

                Console.WriteLine($"[{e.Level,-7}:{e.Source.SourceName}] {e.Data}");
            }

            public void Dispose()
            {
            }
        }
    }
}
