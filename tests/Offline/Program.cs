using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using HarmonyLib;

/// <summary>
/// Offline tests of the PlanetFreeze fork of SampleAndHoldSim (no game running).
///   all                 runs the children below and sums up
///   logic               (publicized Assembly-CSharp) 1. carry arithmetic, 2. mode state machine on synthetic station
///                       histories through the fork's real glue (SetFactories, PrepareTick, station hooks, GameTick),
///                       FreezeMode Off = upstream SetFactories decisions for N = 1..10
///   patch fork|upstream pm|nopm   (REAL Assembly-CSharp) 3. every Harmony patch target applied one by one
/// Paths default to this workspace; override with env DSP_MANAGED / DSP_BEPINEX_CORE.
/// </summary>
public static class Program
{
    public static string Root, Managed, Core, Publicized, ForkDll, UpstreamDll, RefDir, PmDll;
    static string asmCSharp, sahPath;
    static bool loadPm;

    public static int Main(string[] args)
    {
        var watchdog = new Thread(() => { Thread.Sleep(900_000); Console.WriteLine("!! watchdog: 900 s, exiting"); Environment.Exit(3); }) { IsBackground = true };
        watchdog.Start();
        string exeDir = Path.GetDirectoryName(Path.GetFullPath(typeof(Program).Assembly.Location));
        Root = Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "..", ".."));
        Managed = Environment.GetEnvironmentVariable("DSP_MANAGED") ?? @"D:\Program Files (x86)\Steam\steamapps\common\Dyson Sphere Program\DSPGAME_Data\Managed";
        Core = Environment.GetEnvironmentVariable("DSP_BEPINEX_CORE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"r2modmanPlus-local\DysonSphereProgram\profiles\Default\BepInEx\core");
        Publicized = Path.Combine(Root, @"PerfLab\variants\sampleandhold\build\publicized\Assembly-CSharp-publicized.dll");
        ForkDll = Environment.GetEnvironmentVariable("PLANETFREEZE_DLL") ?? Path.Combine(Root, @"PerfLab\variants\planetfreeze\PlanetFreeze.dll");
        UpstreamDll = Path.Combine(Root, @"PerfLab\variants\sampleandhold\SampleAndHoldSim\SampleAndHoldSim.dll");
        RefDir = Path.Combine(Root, @"PlanetFreeze\reference");
        PmDll = Environment.GetEnvironmentVariable("PLANETMINER_DLL") ?? Path.Combine(Root, @"PerfLab\variants\freeze\PlanetMiner\PlanetMiner.dll");

        string mode = args.Length > 0 ? args[0] : "all";
        if (mode == "all") return Parent.Run();
        if (mode == "logic")
        {
            asmCSharp = Publicized; sahPath = ForkDll;
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            return Logic.Run();
        }
        if (mode == "bench")
        {
            asmCSharp = Publicized; sahPath = ForkDll;
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            return Logic.Bench();
        }
        if (mode == "patch")
        {
            asmCSharp = Path.Combine(Managed, "Assembly-CSharp.dll");
            sahPath = args[1] == "fork" ? ForkDll : UpstreamDll;
            loadPm = args.Length > 2 && args[2] == "pm";
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            return PatchMode.Run(sahPath, loadPm ? PmDll : null);
        }
        Console.WriteLine("usage: all | logic | patch fork|upstream [pm]");
        return 2;
    }

    static Assembly Resolve(object s, ResolveEventArgs e)
    {
        string n = new AssemblyName(e.Name).Name;
        if (n == "Assembly-CSharp") return Assembly.LoadFrom(asmCSharp);
        if (n == "PlanetFreeze") return Assembly.LoadFrom(ForkDll);
        if (n == "SampleAndHoldSim") return Assembly.LoadFrom(UpstreamDll);
        if (n == "PlanetMiner") return Assembly.LoadFrom(PmDll);
        foreach (string dir in new[] { Managed, Core, RefDir })
        {
            string p = Path.Combine(dir, n + ".dll");
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            p = Path.Combine(dir, n + "-nstrip.dll");
            if (File.Exists(p)) return Assembly.LoadFrom(p);
        }
        return null;
    }
}

// =====================================================================================================================
public static class Parent
{
    public static int Run()
    {
        string exe = typeof(Program).Assembly.Location;
        int fail = 0, pass = 0;
        var logic = Child(exe, "logic");
        Console.WriteLine(logic.Output);
        ParseSummary(logic.Output, ref pass, ref fail, logic.Code);

        var up = Child(exe, "patch upstream nopm");
        var fork = Child(exe, "patch fork nopm");
        var forkPm = Child(exe, "patch fork pm");
        Console.WriteLine("== 3. Harmony patches on the real game assembly\n-- upstream 0.7.7 (for comparison)\n" + up.Output + "\n-- fork\n" + fork.Output + "\n-- fork + PlanetMiner fork\n" + forkPm.Output);
        var upR = Patches(up.Output); var fR = Patches(fork.Output); var fpR = Patches(forkPm.Output);

        void Check(bool ok, string what) { Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what); if (ok) pass++; else fail++; }
        Check(up.Code == 0 && fork.Code == 0 && forkPm.Code == 0, $"patch children exited normally ({up.Code}, {fork.Code}, {forkPm.Code})");
        foreach (var (label, res) in new[] { ("fork", fR), ("fork + PlanetMiner", fpR) })
        {
            var bad = res.Where(kv => kv.Value != "ok" && !(upR.TryGetValue(kv.Key, out var u) && u == kv.Value)).ToList();
            Check(res.Count > 40 && bad.Count == 0, $"{label}: {res.Count(kv => kv.Value == "ok")} of {res.Count} patch targets apply; every one that does not also fails identically with upstream 0.7.7 offline" +
                (bad.Count > 0 ? "\n          " + string.Join("\n          ", bad.Select(b => b.Key + ": " + b.Value)) : ""));
            var envOnly = res.Where(kv => kv.Value != "ok").Select(kv => kv.Key + ": " + kv.Value).ToList();
            if (envOnly.Count > 0) Console.WriteLine("        (offline-only failures, same as upstream; the desktop CLR lacks what Unity's Mono has):\n          " + string.Join("\n          ", envOnly));
            Check(res.Where(kv => kv.Key.StartsWith("FreezeManager.") || kv.Key.StartsWith("FreezeState.")).All(kv => kv.Value == "ok") && res.Keys.Any(k => k.StartsWith("FreezeManager.")) && res.Keys.Any(k => k.StartsWith("FreezeState.")),
                $"{label}: the fork's own patches (FreezeManager -> GameHistoryData.NotifyTechUnlock, FreezeState -> GameSave.SaveCurrentGame) apply");
            var forkOnlyMissing = upR.Keys.Where(k => !res.ContainsKey(k)).ToList();
            Check(forkOnlyMissing.Count == 0, $"{label}: every upstream patch target is still patched by the fork ({forkOnlyMissing.Count} missing)");
        }
        Check(forkPm.Output.Contains("CHECK ok PlanetMiner postfix on GameTickLabResearchMode after the fork's patches")
              && forkPm.Output.Contains("CHECK ok Compatibility.PlanetMiner.Init skips the 3.1.1 patch for the fork (no error)")
              && forkPm.Output.Contains("CHECK ok MinerPatch.MineFrozenFactory found"), "fork + PlanetMiner fork: PlanetMiner's postfix in place, the fork's old 3.1.1 compat patch skipped cleanly, MineFrozenFactory entry present");
        Check(fork.Output.Contains("CHECK ok launch hooks") && forkPm.Output.Contains("CHECK ok launch hooks"), "1.2.0: the ejector / silo transpilers call LaunchHooks on the real game assembly (FreezeLaunchers can measure launches)");
        Check(!fork.Output.Contains("CHECK FAIL") && !forkPm.Output.Contains("CHECK FAIL") && !up.Output.Contains("CHECK FAIL"), "no CHECK FAIL in the patch children");

        Console.WriteLine(fail == 0 ? $"\nALL PASSED ({pass} checks)" : $"\n{fail} FAILED, {pass} passed");
        return fail == 0 ? 0 : 1;
    }

    static void ParseSummary(string output, ref int pass, ref int fail, int code)
    {
        foreach (string line in output.Split('\n'))
        {
            if (line.StartsWith("  ok    ")) pass++;
            else if (line.StartsWith("  FAIL  ")) fail++;
        }
        if (code != 0 && fail == 0) fail++;
    }

    static Dictionary<string, string> Patches(string output)
    {
        var d = new Dictionary<string, string>();
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (!line.StartsWith("PATCH ")) continue;
            int i = line.IndexOf(" => ", StringComparison.Ordinal);
            d[line.Substring(6, i - 6)] = line.Substring(i + 4);
        }
        return d;
    }

    static (int Code, string Output) Child(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using (var p = Process.Start(psi))
        {
            var err = p.StandardError.ReadToEndAsync();
            string o = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(600_000)) { p.Kill(); return (99, o + "\n!! child timed out"); }
            string e = err.Result;
            return (p.ExitCode, o + (string.IsNullOrWhiteSpace(e) ? "" : "\n[stderr] " + e));
        }
    }
}

// =====================================================================================================================
// 3. Harmony: every patch method of every patch class, applied target by target. Reflection only (the loaded
// the loaded assembly is the fork (PlanetFreeze) or upstream (SampleAndHoldSim); types are looked up in its own namespace).
public static class PatchMode
{
    static readonly string[] Classes = { "GameLogic_Patch", "ThreadManager_Patch", "GameTick_Patch", "ManagerLogic", "UIcontrol", "Station_Patch", "Dyson_Patch", "Ejector_Patch", "Combat_Patch", "Fix_Patch", "UIstation", "KillStatLogic2", "FreezeManager", "FreezeState" };

    public static int Run(string sah, string pm)
    {
        Assembly pmAsm = null;
        HarmonyLib.Harmony pmHarmony = null;
        if (pm != null)
        {
            pmAsm = Assembly.LoadFrom(pm);
            pmHarmony = new HarmonyLib.Harmony("crecheng.PlanetMiner");
            pmHarmony.PatchAll(pmAsm.GetType("PlanetMiner.MinerPatch", true));
            Console.WriteLine("        PlanetMiner fork patches applied: " + pmAsm.FullName);
        }
        Assembly a = Assembly.LoadFrom(sah);
        string ns = a.GetName().Name;     // PlanetFreeze or SampleAndHoldSim
        Console.WriteLine("        " + a.FullName + " (" + sah + ")");
        a.GetType(ns + ".Log").GetMethod("Init").Invoke(null, new object[] { new BepInEx.Logging.ManualLogSource("SampleAndHoldSim") });
        var h = new HarmonyLib.Harmony("starfi5h.plugin.SampleAndHoldSim");
        foreach (string cls in Classes)
        {
            Type t = a.GetType(ns + "." + cls, false);
            if (t == null) continue;
            var classAttrs = t.GetCustomAttributes(typeof(HarmonyLib.HarmonyPatch), true).Cast<HarmonyLib.HarmonyPatch>().ToList();
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                bool pre = m.IsDefined(typeof(HarmonyLib.HarmonyPrefix), false), post = m.IsDefined(typeof(HarmonyLib.HarmonyPostfix), false), tr = m.IsDefined(typeof(HarmonyLib.HarmonyTranspiler), false);
                if (!pre && !post && !tr) continue;
                foreach (var attr in m.GetCustomAttributes(typeof(HarmonyLib.HarmonyPatch), false).Cast<HarmonyLib.HarmonyPatch>())
                {
                    var info = attr.info;
                    Type dt = info.declaringType ?? classAttrs.Select(c => c.info.declaringType).FirstOrDefault(x => x != null);
                    string key = $"{cls}.{m.Name}->{dt?.Name}.{info.methodName}" + (info.argumentTypes != null ? "(" + string.Join(",", info.argumentTypes.Select(x => x.Name)) + ")" : "");
                    string res;
                    try
                    {
                        MethodBase target = info.methodType == HarmonyLib.MethodType.Getter ? (MethodBase)AccessTools.PropertyGetter(dt, info.methodName)
                            : AccessTools.Method(dt, info.methodName, info.argumentTypes);
                        if (target == null) throw new Exception("target not found");
                        var hm = new HarmonyLib.HarmonyMethod(m);
                        h.Patch(target, prefix: pre ? hm : null, postfix: post ? hm : null, transpiler: tr ? hm : null);
                        res = "ok";
                    }
                    catch (Exception e)
                    {
                        while (e.InnerException != null) e = e.InnerException;
                        res = "FAIL " + e.GetType().Name + ": " + e.Message.Split('\n')[0].Trim();
                    }
                    Console.WriteLine($"PATCH {key} => {res}");
                }
            }
        }

        Type hooks = a.GetType(ns + ".LaunchHooks", false);
        if (hooks != null)
        {   // 1.2.0: the ejector / silo transpilers found their AddBullet / AddDysonRocket call sites (else FreezeLaunchers never freezes such planets)
            bool ej = (bool)hooks.GetField("EjectorHooked").GetValue(null), si = (bool)hooks.GetField("SiloHooked").GetValue(null);
            Console.WriteLine("CHECK " + (ej && si ? "ok" : "FAIL") + $" launch hooks in place on the real assembly (ejector {ej}, silo {si})");
        }

        if (pmAsm != null)
        {
            MethodInfo target = AccessTools.Method(typeof(FactorySystem), nameof(FactorySystem.GameTickLabResearchMode));
            MethodInfo miner = AccessTools.Method(pmAsm.GetType("PlanetMiner.MinerPatch"), "Miner");
            var info = HarmonyLib.Harmony.GetPatchInfo(target);
            Console.WriteLine("CHECK " + (info != null && info.Postfixes.Any(p => p.PatchMethod == miner) ? "ok" : "FAIL") + " PlanetMiner postfix on GameTickLabResearchMode after the fork's patches");
            Console.WriteLine("CHECK " + (pmAsm.GetType("PlanetMiner.MinerPatch").GetMethod("MineFrozenFactory", new[] { typeof(FactorySystem) }) != null ? "ok" : "FAIL") + " MinerPatch.MineFrozenFactory found");
            if (a.GetType(ns + ".FreezeManager") != null)
            {
                FakeBepInEx(pmAsm);
                Type compatPm = a.GetType(ns + ".Compatibility+PlanetMiner", true);
                compatPm.GetMethod("Init").Invoke(null, new object[] { h });
                string err = (string)a.GetType(ns + ".Compatibility").GetField("errorMessage", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                bool none = HarmonyLib.Harmony.GetAllPatchedMethods().All(mm => mm.DeclaringType == null || mm.DeclaringType.Assembly != pmAsm);
                Console.WriteLine("CHECK " + (string.IsNullOrEmpty(err) && none ? "ok" : "FAIL") + " Compatibility.PlanetMiner.Init skips the 3.1.1 patch for the fork (no error)" + (string.IsNullOrEmpty(err) ? "" : ": " + err));
            }
        }
        return 0;
    }

    // as in PlanetMiner-build\tests\Offline: BepInEx's Chainloader needs Paths, then our plugin is registered under its GUID
    static void FakeBepInEx(Assembly pmAsm)
    {
        string fakeRoot = Path.Combine(Path.GetTempPath(), "PlanetFreezeOffline", "BepInEx");
        Directory.CreateDirectory(Path.Combine(fakeRoot, "config"));
        MethodInfo setPath = typeof(BepInEx.Paths).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).First(mm => mm.Name == "SetExecutablePath");
        object[] spArgs = setPath.GetParameters().Select(p => p.ParameterType == typeof(string) ? (object)null : p.DefaultValue).ToArray();
        spArgs[0] = Path.Combine(Path.GetDirectoryName(fakeRoot), "DSPGAME.exe");
        if (spArgs.Length > 1) spArgs[1] = fakeRoot;
        setPath.Invoke(null, spArgs);
        typeof(BepInEx.Paths).GetProperty("BepInExConfigPath").GetSetMethod(true).Invoke(null, new object[] { Path.Combine(fakeRoot, "config", "BepInEx.cfg") });
        Register(pmAsm);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Register(Assembly pmAsm)
    {
        var info = (BepInEx.PluginInfo)FormatterServices.GetUninitializedObject(typeof(BepInEx.PluginInfo));
        typeof(BepInEx.PluginInfo).GetProperty("Instance").GetSetMethod(true).Invoke(info, new object[] { FormatterServices.GetUninitializedObject(pmAsm.GetType("PlanetMiner.PlanetMiner", true)) });
        BepInEx.Bootstrap.Chainloader.PluginInfos["crecheng.PlanetMiner"] = info;
    }
}
