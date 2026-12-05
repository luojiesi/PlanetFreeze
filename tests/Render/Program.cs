using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Threading;
using HarmonyLib;

/// <summary>
/// Offline tests of Render Trim (no game running), against the REAL game Assembly-CSharp (read only).
///   0. Core.Install in a fresh process (guard + all seven patches, all or nothing)
///   1. IL fingerprint of the game code the plugin relies on = Core.ExpectedFingerprint ("fp" prints it only)
///   2. every target exists; the ship prefix's parameters bind; each transpiler, run on the real IL, redirects exactly
///      one Graphics.DrawMeshInstancedIndirect call to a wrapper with the same parameter list; each patch applied on its
///      own (a desktop-CLR "ECall" JIT failure is reported as offline-only: the game's Mono can JIT Unity externs)
///   3. ship selection on real game objects: occupied slots within NearDistance kept, far / empty / stale-station slots
///      dropped, NaN dropped, order kept, no reallocation
///   4. options bound on a real BepInEx ConfigFile: changing an entry changes the plugin state at once (SettingChanged),
///      Core.Set parses and applies, Cast() turns shadows off only when the option says so and the plugin is enabled
/// Paths default to this workspace; override with env DSP_MANAGED / DSP_BEPINEX_CORE / RENDERTRIM_DLL.
/// </summary>
public static class Program
{
    static string Managed, CoreDir, PluginDll;
    static int pass, fail;

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
        if (ok) pass++; else fail++;
    }

    public static int Main(string[] args)
    {
        var watchdog = new Thread(() => { Thread.Sleep(300_000); Console.WriteLine("!! watchdog: 300 s, exiting"); Environment.Exit(3); }) { IsBackground = true };
        watchdog.Start();
        string exeDir = Path.GetDirectoryName(Path.GetFullPath(typeof(Program).Assembly.Location));
        string root = Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "..", ".."));
        Managed = Environment.GetEnvironmentVariable("DSP_MANAGED") ?? @"D:\Program Files (x86)\Steam\steamapps\common\Dyson Sphere Program\DSPGAME_Data\Managed";
        CoreDir = Environment.GetEnvironmentVariable("DSP_BEPINEX_CORE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"r2modmanPlus-local\DysonSphereProgram\profiles\Default\BepInEx\core");
        PluginDll = Environment.GetEnvironmentVariable("PLANETFREEZE_DLL") ?? Path.Combine(root, @"PerfLab\variants\planetfreeze\PlanetFreeze.dll");
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        try { return Run(args.Length > 0 ? args[0] : "all"); }
        catch (Exception e) { Console.WriteLine("!! " + e); return 1; }
    }

    static Assembly Resolve(object s, ResolveEventArgs e)
    {
        string n = new AssemblyName(e.Name).Name;
        if (n == "PlanetFreeze") return Assembly.LoadFrom(PluginDll);
        foreach (string dir in new[] { Managed, CoreDir })
        {
            string p = Path.Combine(dir, n + ".dll");
            if (File.Exists(p)) return Assembly.LoadFrom(p);
        }
        return null;
    }

    const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    static bool IsECall(Exception e)
    {
        while (e.InnerException != null) e = e.InnerException;
        return e is System.Security.SecurityException && e.Message.Contains("ECall");
    }

    static int Run(string mode)
    {
        Assembly game = Assembly.LoadFrom(Path.Combine(Managed, "Assembly-CSharp.dll"));
        Assembly unity = Assembly.LoadFrom(Path.Combine(Managed, "UnityEngine.CoreModule.dll"));
        Assembly rt = Assembly.LoadFrom(PluginDll);
        Type core = rt.GetType("PlanetFreeze.Render.Core", true), options = rt.GetType("PlanetFreeze.Render.Options", true), shipMode = rt.GetType("PlanetFreeze.Render.ShipMode", true);
        Console.WriteLine("        " + rt.FullName + " (" + PluginDll + ")");
        Console.WriteLine("        " + game.FullName + " (" + game.Location + ")");

        ulong actual = (ulong)core.GetMethod("Fingerprint", All).Invoke(null, null);
        ulong expected = (ulong)core.GetField("ExpectedFingerprint", All).GetValue(null);
        Console.WriteLine($"FINGERPRINT 0x{actual:X16}UL (plugin expects 0x{expected:X16}UL)");
        if (mode == "fp") return 0;
        if (mode == "install")
        {
            var hi = new Harmony("com.github.jiesiluo.rendertrim");
            core.GetMethod("Install", All).Invoke(null, new object[] { hi, new BepInEx.Logging.ManualLogSource("RenderTrim") });
            bool gok = (bool)core.GetField("GuardOk", All).GetValue(null);
            int n = hi.GetPatchedMethods().Count();
            string le = ((string)core.GetField("LastError", All).GetValue(null)).Replace("\r", " ").Replace("\n", " ");
            Console.WriteLine($"INSTALL guardOk={gok} patched={n} lastError={le}");
            return gok && n == 11 ? 0 : 1;
        }

        Console.WriteLine("== 0. Core.Install in a fresh process");
        {
            var psi = new System.Diagnostics.ProcessStartInfo(typeof(Program).Assembly.Location, "install") { UseShellExecute = false, RedirectStandardOutput = true };
            using (var child = System.Diagnostics.Process.Start(psi))
            {
                string o = child.StandardOutput.ReadToEnd(); child.WaitForExit();
                string line = (o.Split('\n').FirstOrDefault(l => l.StartsWith("INSTALL")) ?? o).Trim();
                bool ecall = line.Contains("ECall") && line.Contains("patched=0");
                Check(child.ExitCode == 0 || ecall, "Core.Install: " + (child.ExitCode == 0 ? "guard ok, 11 methods patched" :
                      ecall ? "fingerprint ok; a Draw method calling a Unity extern cannot be JIT-ed by the desktop CLR (offline only), everything undone (all or nothing)" : "FAILED")
                      + "\n          " + (line.Length > 400 ? line.Substring(0, 400) + " …" : line));
            }
        }

        Console.WriteLine("== 1. game code check");
        Check(actual == expected, $"IL fingerprint of the patched / relied-on methods matches ({actual:X16})");

        Console.WriteLine("== 2. patches on the real game assembly");
        var draw = (MethodInfo)core.GetField("DrawIndirect", All).GetValue(null);
        Check(draw != null, "Graphics.DrawMeshInstancedIndirect (12 arguments) found: " + draw);
        var targets = ((Array)core.GetMethod("Targets", All).Invoke(null, null)).Cast<object>()
            .Select(t => ((MethodBase)t.GetType().GetField("Item1").GetValue(t), (string)t.GetType().GetField("Item2").GetValue(t), (string)t.GetType().GetField("Item3").GetValue(t))).ToList();
        Check(targets.Count == 15, $"Core.Targets(): {targets.Count} targets");
        var redirect = core.GetMethod("Redirect", All);
        var h = new Harmony("com.github.jiesiluo.rendertrim.offline");
        var applied = new List<MethodBase>();
        foreach (var (m, kind, patch) in targets)
        {
            string sig = $"{m?.DeclaringType?.Name}.{m?.Name}";
            if (m == null) { Check(false, sig + " exists"); continue; }
            MethodInfo pm = core.GetMethod(patch, All);
            if (kind == "prefix")
            {
                bool bind = pm.GetParameters().All(p =>
                    (p.Name == "__instance" && p.ParameterType.IsAssignableFrom(m.DeclaringType)) ||
                    m.GetParameters().Any(q => q.Name == p.Name && p.ParameterType.IsAssignableFrom(q.ParameterType)) ||
                    (p.Name.StartsWith("___") && AccessTools.Field(m.DeclaringType, p.Name.Substring(3)) is FieldInfo fi && p.ParameterType.IsAssignableFrom(fi.FieldType)));
                Check(bind && (pm.ReturnType == typeof(bool) || pm.ReturnType == typeof(void)), $"{sig}: prefix Core.{patch} parameters bind ({string.Join(", ", pm.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))})");
            }
            else if (patch == "DrawBatchesTranspiler")
            {
                var setData = (MethodInfo)core.GetField("SetDataArray", All).GetValue(null);
                MethodInfo up = core.GetMethod("UploadPool", All);
                List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(m);
                int before = orig.Count(ci => ci.Calls(setData));
                var outList = ((IEnumerable<CodeInstruction>)pm.Invoke(null, new object[] { orig.Select(ci => ci.Clone()).ToList() })).ToList();
                int redirected = outList.Count(ci => ci.opcode == OpCodes.Call && Equals(ci.operand, up));
                bool rest = outList.Count == orig.Count && Enumerable.Range(0, orig.Count).All(i => (outList[i].opcode == orig[i].opcode && Equals(outList[i].operand, orig[i].operand)) || orig[i].Calls(setData));
                bool sameParams = up.IsStatic && up.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { setData.DeclaringType }.Concat(setData.GetParameters().Select(p => p.ParameterType)));
                Check(before == 5 && redirected == 5 && rest && sameParams, $"{sig}: {before} ComputeBuffer.SetData(Array) calls, {redirected} to Core.UploadPool (instance first: {sameParams}), the rest unchanged: {rest}");
            }
            else
            {
                // run the transpiler's work on the real IL
                List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(m);
                string wrapperName = patch.Replace("DrawTranspiler", "");
                wrapperName = "Draw" + wrapperName;
                MethodInfo wrapper = core.GetMethod(wrapperName, All);
                int before = orig.Count(ci => ci.Calls(draw));
                var copy = orig.Select(ci => ci.Clone()).ToList();
                var outList = ((IEnumerable<CodeInstruction>)redirect.Invoke(null, new object[] { copy, wrapperName })).ToList();
                int redirected = outList.Count(ci => ci.opcode == OpCodes.Call && Equals(ci.operand, wrapper));
                bool sameParams = wrapper != null && wrapper.GetParameters().Select(p => p.ParameterType).SequenceEqual(draw.GetParameters().Select(p => p.ParameterType)) && wrapper.ReturnType == draw.ReturnType && wrapper.IsStatic;
                bool rest = outList.Count == orig.Count && Enumerable.Range(0, orig.Count).All(i => outList[i].opcode == orig[i].opcode && (Equals(outList[i].operand, orig[i].operand) || orig[i].Calls(draw)));
                Check(before == 1 && redirected == 1 && sameParams && rest,
                    $"{sig}: {before} DrawMeshInstancedIndirect call in the game IL, {redirected} redirected to Core.{wrapperName} (same parameters: {sameParams}), every other instruction unchanged: {rest}");
            }
            string res;
            try
            {
                if (kind == "prefix") h.Patch(m, prefix: new HarmonyMethod(pm)); else h.Patch(m, transpiler: new HarmonyMethod(pm));
                res = "applied"; applied.Add(m);
            }
            catch (Exception e)
            {
                var ie = e; while (ie.InnerException != null) ie = ie.InnerException;
                res = IsECall(e) ? "offline-only: " + ie.Message : "FAIL " + ie.GetType().Name + ": " + ie.Message;
            }
            Check(!res.StartsWith("FAIL"), $"{sig}: Harmony {kind} Core.{patch}: {res}");
        }
        // undo the ones applied (the ECall one has nothing applied, and Harmony cannot re-JIT it to undo either)
        int undone = 0;
        foreach (var m in applied) { try { h.Unpatch(m, HarmonyPatchType.All, h.Id); undone++; } catch (Exception) { } }
        Check(undone == applied.Count, $"  {undone} of {applied.Count} applied patches removed again");

        Console.WriteLine("== 3. ship selection on real game objects");
        Type tRenderer = game.GetType("LogisticShipRenderer", true), tTransport = game.GetType("GalacticTransport", true);
        Type tStation = game.GetType("StationComponent", true), tShip = game.GetType("ShipRenderingData", true);
        Type tV3 = unity.GetType("UnityEngine.Vector3", true);
        Func<float, float, float, object> V = (x, y, z) => Activator.CreateInstance(tV3, x, y, z);
        Func<int, object, object> Ship = (gid, pos) =>
        {
            object s = Activator.CreateInstance(tShip);
            tShip.GetField("gid").SetValue(s, gid);
            tShip.GetField("pos").SetValue(s, pos);
            tShip.GetField("itemId").SetValue(s, (uint)(gid * 1000));
            return s;
        };
        Func<int, int, object[], object> Station = (gid, render, ships) =>
        {
            object sc = FormatterServices.GetUninitializedObject(tStation);
            tStation.GetField("gid").SetValue(sc, gid);
            tStation.GetField("renderShipCount").SetValue(sc, render);
            Array arr = Array.CreateInstance(tShip, 10);
            for (int k = 0; k < ships.Length; k++) arr.SetValue(ships[k], k);
            tStation.GetField("shipRenderers").SetValue(sc, arr);
            return sc;
        };
        Array pool = Array.CreateInstance(tStation, 6);
        pool.SetValue(Station(1, 3, new[] { Ship(1, V(100, 0, 0)), Ship(0, V(1, 1, 1)), Ship(1, V(30000, 0, 0)) }), 1);   // near, empty, far
        pool.SetValue(Station(2, 2, new[] { Ship(2, V(0, 19999, 0)), Ship(2, V(0, 0, 20001)) }), 2);                       // near (edge), far
        pool.SetValue(Station(99, 2, new[] { Ship(99, V(0, 0, 0)), Ship(99, V(0, 0, 0)) }), 3);                            // removed station (gid != index)
        pool.SetValue(Station(4, 0, new[] { Ship(4, V(0, 0, 0)) }), 4);                                                     // renderShipCount 0
        pool.SetValue(Station(5, 2, new[] { Ship(5, V(float.NaN, 0, 0)), Ship(5, V(-5000, 300, 10)) }), 5);                // NaN, near
        object transport = FormatterServices.GetUninitializedObject(tTransport);
        tTransport.GetField("stationPool").SetValue(transport, pool);
        tTransport.GetField("stationCursor").SetValue(transport, 6);
        object renderer = FormatterServices.GetUninitializedObject(tRenderer);
        tRenderer.GetField("transport").SetValue(renderer, transport);
        Array shipsArr = Array.CreateInstance(tShip, 512);
        tRenderer.GetField("shipsArr").SetValue(renderer, shipsArr);
        MethodInfo gather = core.GetMethod("Gather", All);
        Func<object, float, (int n, int total, int stations, int count)> G = (cam, dist) =>
        {
            var a = new object[] { renderer, cam, dist * dist, 0, 0 };
            int n = (int)gather.Invoke(null, a);
            return (n, (int)a[3], (int)a[4], (int)tRenderer.GetField("shipCount").GetValue(renderer));
        };
        Func<int, int> GidAt = i => (int)tShip.GetField("gid").GetValue(((Array)tRenderer.GetField("shipsArr").GetValue(renderer)).GetValue(i));
        Func<int, float> XAt = i => (float)tV3.GetField("x").GetValue(tShip.GetField("pos").GetValue(((Array)tRenderer.GetField("shipsArr").GetValue(renderer)).GetValue(i)));

        var r1 = G(V(0, 0, 0), 20000f);
        Check(r1.n == 3 && r1.count == 3 && r1.total == 6 && r1.stations == 3,
            $"camera at origin, 20000 m: drawn {r1.n} of {r1.total} occupied slots in {r1.stations} stations (expect 3 of 6 in 3: far and NaN dropped; empty slot and removed station not counted)");
        Check(GidAt(0) == 1 && XAt(0) == 100f && GidAt(1) == 2 && GidAt(2) == 5 && XAt(2) == -5000f, "  kept in station order: station 1 near ship, station 2 edge ship (19999 m), station 5 near ship");
        Check(ReferenceEquals(tRenderer.GetField("shipsArr").GetValue(renderer), shipsArr), "  no reallocation when the array is large enough");
        var r2 = G(V(30000, 0, 0), 20000f);
        Check(r2.n == 1 && XAt(0) == 30000f, $"camera moved to (30000,0,0): only the ship there is drawn ({r2.n})");
        var r3 = G(V(0, 0, 0), 1e7f);
        Check(r3.n == 5 && r3.total == 6, $"distance 1e7 m: every occupied slot with a real position is drawn ({r3.n} of {r3.total}; NaN never)");
        var r4 = G(V(0, 0, 0), 0f);
        Check(r4.n == 0 && r4.count == 0, "distance 0: nothing drawn, shipCount 0");

        Console.WriteLine("== 3b. Mode = View on real game objects");
        {
            Type tV4 = unity.GetType("UnityEngine.Vector4", true);
            Func<int, object, object, float, object> Ship2 = (gid, pos, vel, warp) =>
            {
                object s = Ship(gid, pos);
                tShip.GetField("vel").SetValue(s, vel);
                tShip.GetField("anim").SetValue(s, Activator.CreateInstance(tV4, 0f, 0f, 0f, warp));
                return s;
            };
            object Z = V(0, 0, 0);
            // camera at (0, 0, 250) above a planet of radius 200 at the origin, looking along +z (away from the planet)
            Array vpool = Array.CreateInstance(tStation, 3);
            vpool.SetValue(Station(1, 6, new[] {
                Ship2(11, V(0, 0, 400000), Z, 1f),          // warping, 10 AU ahead, in view: kept
                Ship2(12, V(0, 0, 400000), V(0, 0, 5), 0f),  // sailing, far ahead, in view: kept
                Ship2(13, V(0, 0, 10000), Z, 0f),            // parked, 10 km ahead (near): kept
                Ship2(14, V(0, 0, 400000), Z, 0f),           // parked, far ahead: out (parked only near)
                Ship2(15, V(400000, 0, 250), Z, 1f),         // warping, far to the side: out (cone)
                Ship2(16, V(0, 0, -5000), V(1, 0, 0), 0f),   // sailing behind the planet: out (behind the camera and the planet)
            }), 1);
            vpool.SetValue(Station(2, 2, new[] {
                Ship2(21, V(1000, 0, 250), V(1, 0, 0), 0f),  // sailing 1 km beside the camera: kept (within 2 km)
                Ship2(22, V(0, 0, 200.5f), Z, 0f),           // parked on the station disk below: kept (near, the line does not cross the planet)
            }), 2);
            // stations with ships at work (the game counts them in workShipCount; the View skip looks at it)
            tStation.GetField("workShipCount").SetValue(vpool.GetValue(1), 4);
            tStation.GetField("workShipCount").SetValue(vpool.GetValue(2), 1);
            object vt = FormatterServices.GetUninitializedObject(tTransport);
            tTransport.GetField("stationPool").SetValue(vt, vpool);
            tTransport.GetField("stationCursor").SetValue(vt, 3);
            object vr = FormatterServices.GetUninitializedObject(tRenderer);
            tRenderer.GetField("transport").SetValue(vr, vt);
            tRenderer.GetField("shipsArr").SetValue(vr, Array.CreateInstance(tShip, 64));  // Expand2x makes a ComputeBuffer: not offline
            MethodInfo gv = core.GetMethod("GatherView", All);
            var a = new object[] { vr, V(0, 0, 250), V(0, 0, 1), 0.6f * 0.6f, 20000f * 20000f, 200f, 0, 0, 0 };
            int n = (int)gv.Invoke(null, a);
            Array got = (Array)tRenderer.GetField("shipsArr").GetValue(vr);
            var gids = Enumerable.Range(0, n).Select(i => (int)tShip.GetField("gid").GetValue(got.GetValue(i))).ToArray();
            // gid of each ship slot is the station's gid in the game; here the first argument doubles as a label
            Check(n == 5 && (int)a[6] == 8 && (int)a[8] == 3,
                $"View: kept {n} of {a[6]} (moving kept {a[8]}): warping and sailing far ahead, parked near, 1 km beside, parked below; parked far, warping to the side, behind the planet left out [{string.Join(",", gids)}]");
            Check(gids.SequenceEqual(new[] { 11, 12, 13, 21, 22 }), "  the right ones, in station order");
            var b = new object[] { vr, V(0, 0, 250), V(0, 0, -1), 0.6f * 0.6f, 20000f * 20000f, 200f, 0, 0, 0 };
            int n2 = (int)gv.Invoke(null, b);
            Check(n2 == 3, $"View looking at the planet (-z): {n2} kept (parked near ahead, 1 km beside, parked below; the one behind the planet is still hidden by it)");
            var c = new object[] { vr, V(0, 0, 250), V(0, 0, -1), 0.6f * 0.6f, 20000f * 20000f, 0f, 0, 0, 0 };
            int n3 = (int)gv.Invoke(null, c);
            Check(n3 == 4, $"View in space (no planet), looking -z: {n3} kept (the sailing one at -5000 comes back)");
            // idle stations (workShipCount 0): far ones skipped whole, near ones looked at ship by ship
            Array ipool = Array.CreateInstance(tStation, 4);
            ipool.SetValue(Station(1, 3, new[] { Ship(0, Z), Ship2(31, V(0, 0, 100000), Z, 0f), Ship2(32, V(0, 0, 100050), Z, 0f) }), 1); // far, idle: skipped
            ipool.SetValue(Station(2, 2, new[] { Ship2(41, V(0, 0, 21000), Z, 0f), Ship2(42, V(0, 0, 19900), Z, 0f) }), 2);              // edge, idle: per ship
            ipool.SetValue(Station(3, 1, new[] { Ship2(51, V(0, 0, 400000), Z, 1f) }), 3);                                              // work ship warping far
            tStation.GetField("workShipCount").SetValue(ipool.GetValue(3), 1);
            object it = FormatterServices.GetUninitializedObject(tTransport);
            tTransport.GetField("stationPool").SetValue(it, ipool);
            tTransport.GetField("stationCursor").SetValue(it, 4);
            object ir = FormatterServices.GetUninitializedObject(tRenderer);
            tRenderer.GetField("transport").SetValue(ir, it);
            tRenderer.GetField("shipsArr").SetValue(ir, Array.CreateInstance(tShip, 64));
            long sk0 = (long)core.GetField("IdleStationsSkipped", All).GetValue(null);
            var d = new object[] { ir, V(0, 0, 250), V(0, 0, 1), 0.6f * 0.6f, 20000f * 20000f, 0f, 0, 0, 0 };
            int n4 = (int)gv.Invoke(null, d);
            Array got4 = (Array)tRenderer.GetField("shipsArr").GetValue(ir);
            var gids4 = Enumerable.Range(0, n4).Select(i => (int)tShip.GetField("gid").GetValue(got4.GetValue(i))).ToArray();
            long sk1 = (long)core.GetField("IdleStationsSkipped", All).GetValue(null);
            Check(gids4.SequenceEqual(new[] { 42, 51 }) && sk1 - sk0 == 1 && (int)d[6] == 5,
                $"View, idle stations: far idle station skipped whole ({sk1 - sk0}), the edge one checked ship by ship (19.9 km kept, 21 km out), a warping work ship far ahead kept [{string.Join(",", gids4)}], counted {d[6]}");
        }

        Console.WriteLine("== 4. options switch at runtime (real BepInEx ConfigFile)");
        string cfgPath = Path.Combine(Path.GetTempPath(), "rendertrim-offline-" + Guid.NewGuid().ToString("N") + ".cfg");
        try
        {
            var cfg = new BepInEx.Configuration.ConfigFile(cfgPath, true);
            options.GetMethod("Bind", All).Invoke(null, new object[] { cfg });
            Func<string, object> S = n => core.GetField(n, All).GetValue(null);
            Check((bool)S("Enabled") && S("Mode").ToString() == "View" && (float)S("NearDistance") == 20000f && !(bool)S("ShipShadows") && !(bool)S("CargoShadows") && !(bool)S("BeltShadows") && !(bool)S("DroneShadows"),
                "defaults: enabled, View (parked ships within 20000 m), no ship / cargo / belt / drone shadows");
            object eMode = options.GetField("Mode", All).GetValue(null);
            eMode.GetType().GetProperty("Value").SetValue(eMode, Enum.Parse(shipMode, "All"));
            Check(S("Mode").ToString() == "All", "Ships.Mode entry set to All → Core.Mode = All at once");
            object eCargo = options.GetField("CargoShadows", All).GetValue(null);
            eCargo.GetType().GetProperty("Value").SetValue(eCargo, true);
            Check((bool)S("CargoShadows"), "Shadows.CargoShadows entry set to true → Core.CargoShadows = true");
            MethodInfo set = core.GetMethod("Set", All);
            set.Invoke(null, new object[] { "mode", "near" });
            set.Invoke(null, new object[] { "neardistance", "5000" });
            set.Invoke(null, new object[] { "beltshadows", "1" });
            set.Invoke(null, new object[] { "enabled", "off" });
            Check(S("Mode").ToString() == "Near" && (float)S("NearDistance") == 5000f && (bool)S("BeltShadows") && !(bool)S("Enabled"),
                "Core.Set(mode=near, neardistance=5000, beltshadows=1, enabled=off) applied");
            Check(File.ReadAllText(cfgPath).Contains("NearDistance = 5000"), "  and saved into the cfg");
            bool threw = false; try { set.Invoke(null, new object[] { "nosuch", "1" }); } catch (TargetInvocationException) { threw = true; }
            Check(threw, "  unknown key refused");
            MethodInfo cast = core.GetMethod("Cast", All);
            Type tScm = unity.GetType("UnityEngine.Rendering.ShadowCastingMode", true);
            object on = Enum.Parse(tScm, "On"), off = Enum.Parse(tScm, "Off");
            set.Invoke(null, new object[] { "enabled", "on" });
            Check(Equals(cast.Invoke(null, new[] { on, (object)false }), off) && Equals(cast.Invoke(null, new[] { on, (object)true }), on) && Equals(cast.Invoke(null, new[] { off, (object)true }), off),
                "Cast: game On + option off → Off; option on → the game's value");
            set.Invoke(null, new object[] { "enabled", "off" });
            Check(Equals(cast.Invoke(null, new[] { on, (object)false }), on), "  Enabled = false → the game's value (vanilla)");
            object ok = core.GetMethod("ShipUpdatePrefix", All).Invoke(null, new object[] { renderer, null });
            Check((bool)ok, "  Enabled = false → ship prefix lets the game's Update run");
            set.Invoke(null, new object[] { "enabled", "on" }); set.Invoke(null, new object[] { "mode", "all" });
            ok = core.GetMethod("ShipUpdatePrefix", All).Invoke(null, new object[] { renderer, null });
            Check((bool)ok, "  Mode = All → ship prefix lets the game's Update run");
            var read = (System.Collections.IDictionary)core.GetMethod("Read", All).Invoke(null, null);
            Console.WriteLine("        Read(): " + string.Join(", ", read.Keys.Cast<object>().Select(k => k + "=" + read[k])));
        }
        finally { try { File.Delete(cfgPath); } catch { } }

        Console.WriteLine($"SUMMARY pass={pass} fail={fail}");
        return fail == 0 ? 0 : 1;
    }
}
