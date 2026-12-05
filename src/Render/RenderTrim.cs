using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System.Reflection.Emit;
using UnityEngine;
using UnityEngine.Rendering;


namespace PlanetFreeze.Render
{
    public enum ShipMode { View, Near, All }

    /// <summary>
    /// Render Trim, merged into Planet Freeze 1.3.0 (was its own plugin com.github.jiesiluo.rendertrim, 1.0.0 - 1.2.0).
    /// Drawing only: nothing here changes the simulation or the save. Options in the [Render] section of Planet Freeze's cfg.
    /// Steps aside when the separate Render Trim plugin is installed too (both would patch the same draw code).
    /// </summary>
    public static class RenderModule
    {
        public const string OldGuid = "com.github.jiesiluo.rendertrim";
        public static bool Active;

        public static void Start(ConfigFile config, ManualLogSource log)
        {
            Options.Bind(config);
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(OldGuid))
            {
                log.LogWarning("Render: the separate Render Trim plugin is installed; Make FPS Great Again's own copy stays off. Remove Render Trim (it is part of Make FPS Great Again now).");
                return;
            }
            Core.Install(new Harmony(PlanetFreeze.Plugin.GUID + ".render"), log);
            Active = Core.GuardOk;
            log.LogInfo($"Render: {Core.Describe()}; game code check {(Core.GuardOk ? "ok" : "FAILED, render part inactive")} ({Core.GuardInfo})" +
                        (Core.LastError.Length > 0 ? "; " + Core.LastError : ""));
        }
    }

    /// <summary>The config entries; every one applies at once when changed (SettingChanged), also while the game runs.</summary>
    public static class Options
    {
        public static ConfigEntry<bool> Enabled, ShipShadows, CargoShadows, BeltShadows, DroneShadows, TrimUploads, LazySphereUpload, SwarmDrawnOnly;
        public static ConfigEntry<ShipMode> Mode;
        public static ConfigEntry<float> NearDistance;

        public static void Bind(ConfigFile config)
        {
            Enabled = config.Bind("Render", "Enabled", true,
                "Render part of Make FPS Great Again (was the mod Render Trim). Off = everything drawn exactly as the game does. Presentation only: nothing here changes the " +
                "simulation or the save. Every option can be switched while the game runs.");
            Mode = config.Bind("Render", "ShipMode", ShipMode.View,
                "View (1.1.0): ships in flight (sailing or warping, whose bright trails are seen from far away) are drawn at any " +
                "distance when they are in the camera's view and not behind the planet you are on; ships parked at their " +
                "stations only within NearDistance. Near: draw only interstellar logistics ships within NearDistance of the camera. All: the game's way, every ship " +
                "of every station in the galaxy (parked ones too) is drawn every frame, wherever it is. The starmap's ship icons " +
                "are a separate renderer and stay as they are.");
            NearDistance = config.Bind("Render", "NearDistance", 20000f,
                "Metres from the camera (game units; 1 AU = 40000). Default 20000 = 0.5 AU: the planet you stand on, the ships " +
                "arriving and leaving it, and close neighbours (moons of a gas giant). Farther than this a ship is smaller than " +
                "a pixel even at 2560x1600, so it is never seen.");
            ShipShadows = config.Bind("Render", "ShipShadows", false,
                "Interstellar logistics ships cast shadows (the game: yes, into every shadow cascade, for every ship drawn).");
            CargoShadows = config.Bind("Render", "CargoShadows", false,
                "Items on belts cast shadows (the game: yes). Buildings keep their shadows.");
            BeltShadows = config.Bind("Render", "BeltShadows", false,
                "Belts cast shadows (the game: yes). Buildings keep their shadows.");
            DroneShadows = config.Bind("Render", "DroneShadows", false,
                "Logistics drones and couriers cast shadows (the game: yes).");
            TrimUploads = config.Bind("Render", "TrimUploads", true,
                "Upload the local planet's building / vein / enemy animation pools only up to their used length (the game: the " +
                "whole arrays, which grow in powers of two, every frame).");
            LazySphereUpload = config.Bind("Render", "LazySphereUpload", true,
                "Every Dyson sphere of the galaxy updates its nodes' drawing data and sends it to the graphics card every logic " +
                "tick (the game: yes, all of them, on the main thread). Here only the sphere being drawn (your star's; the one the " +
                "starmap or the Dyson sphere editor shows) does; another sphere's is brought up to date when it is next drawn or " +
                "saved. Its layers, nodes, shells, sail absorption and power are computed as before.");
            SwarmDrawnOnly = config.Bind("Render", "SwarmDrawnOnly", true,
                "The solar sails of every Dyson swarm of the galaxy are moved on the graphics card every logic tick (the game: " +
                "yes, two passes over every sail of every star; 43 million sails in the test save kept a 4090 busy). Here only the " +
                "swarm being drawn (your star's; the one the starmap or the Dyson sphere editor shows) is moved; the sails of the " +
                "others hold still until that swarm is drawn again, then carry on. Sail lifetime, absorption into the shell, power " +
                "and the sail count are counted by the game as before (they do not use these positions).");
            EventHandler changed = (s, a) => Apply();
            Enabled.SettingChanged += changed; Mode.SettingChanged += changed; NearDistance.SettingChanged += changed;
            ShipShadows.SettingChanged += changed; CargoShadows.SettingChanged += changed; BeltShadows.SettingChanged += changed;
            DroneShadows.SettingChanged += changed;
            TrimUploads.SettingChanged += changed;
            LazySphereUpload.SettingChanged += changed;
            SwarmDrawnOnly.SettingChanged += changed;
            Apply();
        }

        public static void Apply()
        {
            Core.Enabled = Enabled.Value;
            Core.Mode = Mode.Value;
            Core.NearDistance = Math.Max(0f, NearDistance.Value);
            Core.ShipShadows = ShipShadows.Value;
            Core.CargoShadows = CargoShadows.Value;
            Core.BeltShadows = BeltShadows.Value;
            Core.DroneShadows = DroneShadows.Value;
            Core.TrimUploads = TrimUploads.Value;
            Core.LazySphereUpload = LazySphereUpload.Value;
            Core.SwarmDrawnOnly = SwarmDrawnOnly.Value;
        }
    }

    /// <summary>
    /// What the game draws every frame regardless of where you look (measured with RenderProbe on a 4090, 2560x1600, paused):
    ///  - LogisticShipRenderer: one instance per used ship slot of EVERY interstellar station of the galaxy (99 980 in the
    ///    test save), LOD0 mesh, bounds 200000 so Unity never culls it, submesh 0 casting shadows (117 M shadow-pass tris).
    ///  - CargoContainer (every item on the local planet's belts), BeltRenderingBatch / PathRenderingBatch (every belt),
    ///    LogisticDroneRenderer / LogisticCourierRenderer: never culled, all casting shadows.
    /// The GPU is limited by geometry, not pixels, so these cost the same at any resolution.
    ///
    /// Patches (presentation only):
    ///  - LogisticShipRenderer.Update (prefix, Mode=Near): the game's copy loop over all stations, but only occupied slots
    ///    within NearDistance of the camera are copied and uploaded. ShipRenderingData.pos is already in Unity world
    ///    coordinates (StationComponent computes it with GameData.relativePos / relativeRot), the frame the camera is in.
    ///    The slots it leaves out are the empty ones (gid 0, which the ship shader shows as nothing) and far ships.
    ///  - the six Draw methods (transpilers): the one Graphics.DrawMeshInstancedIndirect call of each is redirected to a
    ///    wrapper with the same arguments, which passes ShadowCastingMode.Off when the option says no shadows. Receiving
    ///    shadows, meshes, materials, layers, counts: unchanged.
    /// Nothing written here is read by the game's logic or saved: shipsArr / shipCount / shipsBuffer exist only to draw.
    /// </summary>
    public static class Core
    {
        public static volatile bool Enabled = true, ShipShadows, CargoShadows, BeltShadows, DroneShadows, TrimUploads = true, LazySphereUpload = true, SwarmDrawnOnly = true;
        public static long SwarmPassesSkipped;
        public static long SphereUploadsSkipped, SphereUploadsLate;
        static bool[] sphereDirty = new bool[0];
        public static long UploadBytesSaved;
        static PlanetFactory drawFactory;
        static readonly AccessTools.FieldRef<LogisticShipRenderer, ComputeBuffer> shipsBufferRef = AccessTools.FieldRefAccess<LogisticShipRenderer, ComputeBuffer>("shipsBuffer");
        public static readonly MethodInfo SetDataArray = typeof(ComputeBuffer).GetMethod(nameof(ComputeBuffer.SetData), new[] { typeof(Array) });
        public static volatile ShipMode Mode = ShipMode.View;
        public static int ShipsMoving;
        /// <summary>View: a station without working ships whose first docked ship is farther than NearDistance + this is skipped whole.</summary>
        public const float IdleSkipMargin = 5000f;
        public static long IdleStationsSkipped;
        public static float NearDistance = 20000f;
        public static bool GuardOk;
        public static string GuardInfo = "", LastError = "";
        internal static ManualLogSource Log;

        // last frame's ship selection (Mode = Near), read by RenderTrimSet.cs
        public static int ShipsDrawn, ShipsTotal, StationsWithShips;
        public static long ShipFrames;

        /// <summary>fingerprint of the game code below in DSP 0.10.35 (computed offline from its Assembly-CSharp).</summary>
        public const ulong ExpectedFingerprint = 0x2F0A92317055B8CFUL;

        public static readonly MethodInfo DrawIndirect = typeof(Graphics).GetMethod(nameof(Graphics.DrawMeshInstancedIndirect), new[]
        {
            typeof(Mesh), typeof(int), typeof(Material), typeof(Bounds), typeof(ComputeBuffer), typeof(int), typeof(MaterialPropertyBlock),
            typeof(ShadowCastingMode), typeof(bool), typeof(int), typeof(Camera), typeof(LightProbeUsage),
        });

        internal static ulong Fingerprint()
        {
            var ms = new List<MethodBase>();
            foreach (var t in Targets()) if (!ms.Contains(t.target)) ms.Add(t.target);
            ms.Add(AccessTools.Method(typeof(StationComponent), nameof(StationComponent.ShipRenderersOnTick)));
            ms.Add(AccessTools.Method(typeof(ShipRenderingData), nameof(ShipRenderingData.SetPose)));
            ms.Add(AccessTools.Method(typeof(LogisticShipRenderer), nameof(LogisticShipRenderer.Expand2x)));
            ms.Add(AccessTools.Method(typeof(LogisticShipRenderer), nameof(LogisticShipRenderer.SetCapacity)));
            return IlFingerprint.Of(ms.ToArray());
        }

        /// <summary>The patched game methods: (method, "prefix" or "transpiler", patch method). The offline tests read this list.</summary>
        public static (MethodBase target, string kind, string patch)[] Targets() => new (MethodBase, string, string)[]
        {
            (AccessTools.Method(typeof(LogisticShipRenderer), nameof(LogisticShipRenderer.Update)), "prefix", nameof(ShipUpdatePrefix)),
            (AccessTools.Method(typeof(LogisticShipRenderer), nameof(LogisticShipRenderer.Draw)), "transpiler", nameof(ShipDrawTranspiler)),
            (AccessTools.Method(typeof(CargoContainer), nameof(CargoContainer.Draw)), "transpiler", nameof(CargoDrawTranspiler)),
            (AccessTools.Method(typeof(BeltRenderingBatch), nameof(BeltRenderingBatch.Draw)), "transpiler", nameof(BeltDrawTranspiler)),
            (AccessTools.Method(typeof(PathRenderingBatch), nameof(PathRenderingBatch.Draw)), "transpiler", nameof(BeltDrawTranspiler)),
            (AccessTools.Method(typeof(LogisticDroneRenderer), nameof(LogisticDroneRenderer.Draw)), "transpiler", nameof(DroneDrawTranspiler)),
            (AccessTools.Method(typeof(LogisticCourierRenderer), nameof(LogisticCourierRenderer.Draw)), "transpiler", nameof(DroneDrawTranspiler)),
            (AccessTools.Method(typeof(FactoryModel), nameof(FactoryModel.DrawInstancedBatches)), "prefix", nameof(DrawBatchesPrefix)),
            (AccessTools.Method(typeof(FactoryModel), nameof(FactoryModel.DrawInstancedBatches)), "transpiler", nameof(DrawBatchesTranspiler)),
            (AccessTools.Method(typeof(DysonSphere), nameof(DysonSphere.GameTick)), "prefix", nameof(SphereTickPrefix)),
            (AccessTools.Method(typeof(DysonSphere), nameof(DysonSphere.Export)), "prefix", nameof(SphereExportPrefix)),
            (AccessTools.Method(typeof(DysonSwarm), nameof(DysonSwarm.DrawModel)), "prefix", nameof(SwarmDrawPrefix)),
            (AccessTools.Method(typeof(DysonSwarm), nameof(DysonSwarm.DrawPost)), "prefix", nameof(SwarmDrawPrefix)),
            (AccessTools.Method(typeof(DysonSwarm), nameof(DysonSwarm.Dispatch_UpdateVel)), "prefix", nameof(SwarmComputePrefix)),
            (AccessTools.Method(typeof(DysonSwarm), nameof(DysonSwarm.Dispatch_UpdatePos)), "prefix", nameof(SwarmComputePrefix)),
        };

        public static void Install(Harmony h, ManualLogSource log)
        {
            Log = log;
            string step = "fingerprint";
            try
            {
                ulong fp = Fingerprint();
                GuardOk = fp == ExpectedFingerprint;
                GuardInfo = $"fingerprint {fp:X16}, expected {ExpectedFingerprint:X16}";
                if (!GuardOk) { log.LogWarning("Render Trim: the game's rendering code differs from the one checked; plugin inactive. " + GuardInfo); return; }
                if (DrawIndirect == null) throw new MissingMethodException("Graphics.DrawMeshInstancedIndirect (12 arguments)");
                foreach (var (target, kind, patch) in Targets())
                {
                    step = target.DeclaringType.Name + "." + target.Name;
                    var hm = new HarmonyMethod(typeof(Core), patch);
                    if (kind == "prefix") h.Patch(target, prefix: hm); else h.Patch(target, transpiler: hm);
                }
                step = "";
            }
            catch (Exception e)
            {
                GuardOk = false;
                LastError = "install " + step + ": " + e;
                log.LogError(LastError);
                try { h.UnpatchSelf(); } catch { }
            }
        }

        public static string Describe() =>
            $"enabled={Enabled}, ships={Mode} (near {NearDistance.ToString("0", CultureInfo.InvariantCulture)} m), shipShadows={ShipShadows}, " +
            $"cargoShadows={CargoShadows}, beltShadows={BeltShadows}, droneShadows={DroneShadows}";

        // ------------------------------------------------------------------ ships: selection
        /// <summary>LogisticShipRenderer.Update, Mode = Near: the game's loop, copying only occupied slots near the camera.</summary>
        public static bool ShipUpdatePrefix(LogisticShipRenderer __instance, ComputeBuffer ___shipsBuffer)
        {
            if (!Enabled || Mode == ShipMode.All) return true;
            return SelectNear(__instance, ___shipsBuffer);
        }

        // separate, so the prefix's vanilla path never touches Unity (and JITs without it)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static bool SelectNear(LogisticShipRenderer __instance, ComputeBuffer ___shipsBuffer)
        {
            Camera cam = GameCamera.main;
            if (cam == null) return true;
            float d = NearDistance;
            if (Mode == ShipMode.View)
            {
                Transform tr = cam.transform;
                float tanV = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad), tanH = tanV * cam.aspect;
                PlanetData lp = GameMain.localPlanet;
                float planetR = lp != null && lp.loaded ? lp.realRadius : 0f;
                GatherView(__instance, tr.position, tr.forward, (tanV * tanV + tanH * tanH) * 2f, d * d, planetR, out ShipsTotal, out StationsWithShips, out ShipsMoving);
            }
            else Gather(__instance, cam.transform.position, d * d, out ShipsTotal, out StationsWithShips);
            ShipsDrawn = __instance.shipCount;
            ShipFrames++;
            // Expand2x (inside Gather) releases the buffer Harmony passed in and makes a new one: read the field again
            ComputeBuffer buf = shipsBufferRef(__instance);
            if (buf != null && __instance.shipCount > 0) buf.SetData(__instance.shipsArr, 0, 0, Math.Min(__instance.shipCount, buf.count));
            return false;
        }

        /// <summary>
        /// Copies into r.shipsArr every occupied ship slot (gid != 0) of every station whose position is within
        /// sqrt(maxDist2) of cam (world coordinates), sets r.shipCount, grows the array with the game's own Expand2x.
        /// No allocation unless the array has to grow (as in the game). total = occupied slots seen.
        /// </summary>
        public static int Gather(LogisticShipRenderer r, Vector3 cam, float maxDist2, out int total, out int stations)
        {
            total = 0; stations = 0;
            r.shipCount = 0;
            GalacticTransport t = r.transport;
            if (t == null) return 0;
            StationComponent[] pool = t.stationPool;
            int cursor = Math.Min(t.stationCursor, pool?.Length ?? 0);
            ShipRenderingData[] arr = r.shipsArr;
            int cap = arr?.Length ?? 0, n = 0;
            float cx = cam.x, cy = cam.y, cz = cam.z;
            for (int i = 1; i < cursor; i++)
            {
                StationComponent sc = pool[i];
                if (sc == null || sc.gid != i) continue;
                int m = sc.renderShipCount;
                ShipRenderingData[] src = sc.shipRenderers;
                if (m <= 0 || src == null) continue;
                if (m > src.Length) m = src.Length;
                stations++;
                for (int k = 0; k < m; k++)
                {
                    if (src[k].gid == 0) continue;
                    total++;
                    float dx = src[k].pos.x - cx, dy = src[k].pos.y - cy, dz = src[k].pos.z - cz;
                    if (!(dx * dx + dy * dy + dz * dz <= maxDist2)) continue;   // NaN positions are left out too
                    if (n >= cap)
                    {
                        r.shipCount = n;
                        r.Expand2x();
                        arr = r.shipsArr; cap = arr.Length;
                    }
                    arr[n++] = src[k];
                }
            }
            r.shipCount = n;
            return n;
        }

        /// <summary>
        /// Mode = View. A ship slot is moving when it warps (anim.w = warp state &gt; 0) or has a velocity; parked ships
        /// (the station disk: anim and vel zero) are kept within sqrt(nearDist2) of cam. Moving ships are kept at any
        /// distance inside the cone around fwd whose squared tangent is cone2 (cone2 &lt;= 0: no cone), or within 2 km of
        /// the camera whatever the direction (a trail passing beside it). planetR &gt; 0: the local planet is a sphere of
        /// that radius at the origin (world coordinates on a loaded planet) and a ship whose line of sight passes through
        /// 98 % of it is left out. moving = moving ships kept.
        /// </summary>
        public static int GatherView(LogisticShipRenderer r, Vector3 cam, Vector3 fwd, float cone2, float nearDist2, float planetR,
            out int total, out int stations, out int moving)
        {
            total = 0; stations = 0; moving = 0;
            r.shipCount = 0;
            GalacticTransport t = r.transport;
            if (t == null) return 0;
            StationComponent[] pool = t.stationPool;
            int cursor = Math.Min(t.stationCursor, pool?.Length ?? 0);
            ShipRenderingData[] arr = r.shipsArr;
            int cap = arr?.Length ?? 0, n = 0;
            float cx = cam.x, cy = cam.y, cz = cam.z, fx = fwd.x, fy = fwd.y, fz = fwd.z;
            float occ2 = planetR > 0f ? 0.98f * 0.98f * planetR * planetR : 0f;
            float cc = cx * cx + cy * cy + cz * cz;
            // a station with no ship at work has only docked ships, all within a few hundred metres of it: far away, all out
            float skipR = (float)Math.Sqrt(nearDist2) + IdleSkipMargin, skip2 = skipR * skipR;
            for (int i = 1; i < cursor; i++)
            {
                StationComponent sc = pool[i];
                if (sc == null || sc.gid != i) continue;
                int m = sc.renderShipCount;
                ShipRenderingData[] src = sc.shipRenderers;
                if (m <= 0 || src == null) continue;
                if (m > src.Length) m = src.Length;
                stations++;
                if (sc.workShipCount == 0)
                {
                    int f = 0;
                    while (f < m && src[f].gid == 0) f++;
                    if (f >= m) continue;
                    Vector3 q = src[f].pos;
                    float ex = q.x - cx, ey = q.y - cy, ez = q.z - cz;
                    if (ex * ex + ey * ey + ez * ez > skip2) { total += m - f; IdleStationsSkipped++; continue; }
                }
                for (int k = 0; k < m; k++)
                {
                    if (src[k].gid == 0) continue;
                    total++;
                    Vector3 p = src[k].pos;
                    float dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
                    float d2 = dx * dx + dy * dy + dz * dz;
                    if (!(d2 >= 0f)) continue;                                              // NaN
                    Vector3 v = src[k].vel;
                    bool mv = src[k].anim.w > 0f || v.x * v.x + v.y * v.y + v.z * v.z > 1e-4f;
                    if (!mv)
                    {
                        if (!(d2 <= nearDist2)) continue;
                    }
                    else if (cone2 > 0f && d2 > 4e6f)
                    {
                        float f = dx * fx + dy * fy + dz * fz;
                        if (f <= 0f || d2 - f * f > cone2 * f * f) continue;
                    }
                    if (occ2 > 0f)
                    {
                        // closest point of the segment cam -> ship to the planet centre
                        float cd = cx * dx + cy * dy + cz * dz;
                        float tt = d2 > 0f ? -cd / d2 : 0f;
                        if (tt > 0f && tt < 1f && cc + 2f * tt * cd + tt * tt * d2 < occ2) continue;
                    }
                    if (mv) moving++;
                    if (n >= cap)
                    {
                        r.shipCount = n;
                        r.Expand2x();
                        arr = r.shipsArr; cap = arr.Length;
                    }
                    arr[n++] = src[k];
                }
            }
            r.shipCount = n;
            return n;
        }

        // ------------------------------------------------------------------ shadows: the draw call redirected
        public static IEnumerable<CodeInstruction> ShipDrawTranspiler(IEnumerable<CodeInstruction> ins) => Redirect(ins, nameof(DrawShip));
        public static IEnumerable<CodeInstruction> CargoDrawTranspiler(IEnumerable<CodeInstruction> ins) => Redirect(ins, nameof(DrawCargo));
        public static IEnumerable<CodeInstruction> BeltDrawTranspiler(IEnumerable<CodeInstruction> ins) => Redirect(ins, nameof(DrawBelt));
        public static IEnumerable<CodeInstruction> DroneDrawTranspiler(IEnumerable<CodeInstruction> ins) => Redirect(ins, nameof(DrawDrone));

        /// <summary>Replaces the one call of Graphics.DrawMeshInstancedIndirect (12 arguments) by the wrapper; exactly one, or throw.</summary>
        public static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> ins, string wrapper)
        {
            MethodInfo w = AccessTools.Method(typeof(Core), wrapper);
            var list = new List<CodeInstruction>(ins);
            int n = 0;
            foreach (CodeInstruction ci in list)
                if (ci.Calls(DrawIndirect)) { ci.operand = w; n++; }
            if (n != 1) throw new InvalidOperationException($"expected one Graphics.DrawMeshInstancedIndirect call, found {n}");
            return list;
        }

        public static ShadowCastingMode Cast(ShadowCastingMode game, bool allowed) => Enabled && !allowed ? ShadowCastingMode.Off : game;

        public static void DrawShip(Mesh mesh, int submesh, Material mat, Bounds bounds, ComputeBuffer args, int argsOffset, MaterialPropertyBlock props,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbes)
            => Graphics.DrawMeshInstancedIndirect(mesh, submesh, mat, bounds, args, argsOffset, props, Cast(castShadows, ShipShadows), receiveShadows, layer, camera, lightProbes);

        public static void DrawCargo(Mesh mesh, int submesh, Material mat, Bounds bounds, ComputeBuffer args, int argsOffset, MaterialPropertyBlock props,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbes)
            => Graphics.DrawMeshInstancedIndirect(mesh, submesh, mat, bounds, args, argsOffset, props, Cast(castShadows, CargoShadows), receiveShadows, layer, camera, lightProbes);

        public static void DrawBelt(Mesh mesh, int submesh, Material mat, Bounds bounds, ComputeBuffer args, int argsOffset, MaterialPropertyBlock props,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbes)
            => Graphics.DrawMeshInstancedIndirect(mesh, submesh, mat, bounds, args, argsOffset, props, Cast(castShadows, BeltShadows), receiveShadows, layer, camera, lightProbes);

        public static void DrawDrone(Mesh mesh, int submesh, Material mat, Bounds bounds, ComputeBuffer args, int argsOffset, MaterialPropertyBlock props,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbes)
            => Graphics.DrawMeshInstancedIndirect(mesh, submesh, mat, bounds, args, argsOffset, props, Cast(castShadows, DroneShadows), receiveShadows, layer, camera, lightProbes);

        // ------------------------------------------------------------------ animation pools: upload only the used part
        public static void DrawBatchesPrefix(FactoryModel __instance) => drawFactory = __instance.planet?.factory;

        /// <summary>Every ComputeBuffer.SetData(Array) in DrawInstancedBatches (the five pool uploads) goes through UploadPool.</summary>
        public static IEnumerable<CodeInstruction> DrawBatchesTranspiler(IEnumerable<CodeInstruction> ins)
        {
            MethodInfo w = AccessTools.Method(typeof(Core), nameof(UploadPool));
            var list = new List<CodeInstruction>(ins);
            int n = 0;
            foreach (CodeInstruction ci in list)
                if (ci.Calls(SetDataArray)) { ci.opcode = OpCodes.Call; ci.operand = w; n++; }
            if (n != 5) throw new InvalidOperationException($"expected five ComputeBuffer.SetData(Array) calls in DrawInstancedBatches, found {n}");
            return list;
        }

        public static void UploadPool(ComputeBuffer buffer, Array data)
        {
            PlanetFactory f = drawFactory;
            if (!Enabled || !TrimUploads || f == null || data == null) { buffer.SetData(data); return; }
            int len = data.Length, n = len;
            if (ReferenceEquals(data, f.entityAnimPool) || ReferenceEquals(data, f.entitySignPool)) n = f.entityCursor;
            else if (ReferenceEquals(data, f.craftAnimPool)) n = f.craftCursor;
            else if (ReferenceEquals(data, f.veinAnimPool)) n = f.veinCursor;
            else if (ReferenceEquals(data, f.enemyAnimPool)) n = f.enemyCursor;
            if (n > len) n = len;
            if (n > buffer.count) n = buffer.count;
            if (n < 1) n = Math.Min(1, len);
            if (n >= len) { buffer.SetData(data); return; }
            buffer.SetData(data, 0, 0, n);
            UploadBytesSaved += (long)(len - n) * buffer.stride;
        }

        // ------------------------------------------------------------------ Dyson spheres: node data uploaded only for the drawn one
        /// <summary>DysonSphere.GameTick, prefix. The game's method: sandbox auto-construct, the layers' GameTick (rotation,
        /// sail absorption orders), then the node drawing data (every node's layer rotation into nrdPool, nrdPool uploaded to
        /// nrdBuffer). For a sphere that is not drawn the first two run here exactly as in the game and the drawing data waits
        /// (RefreshNodes) until the sphere is drawn or saved.</summary>
        public static bool SphereTickPrefix(DysonSphere __instance, long gameTick)
        {
            if (!Enabled || !LazySphereUpload || IsDrawnSphere(__instance)) { SetDirty(__instance, false); return true; }
            GameData data = GameMain.data;
            if (data != null && GameMain.sandboxToolsEnabled && data.history.HasFeatureKey(1100002)) __instance.AutoConstruct();
            DysonSphereLayer[] layers = __instance.layersSorted;
            for (int i = 0; i < 10; i++) if (layers[i] != null) layers[i].GameTick(gameTick);
            SetDirty(__instance, true);
            SphereUploadsSkipped++;
            return false;
        }

        /// <summary>The game's node drawing data step of DysonSphere.GameTick.</summary>
        public static void RefreshNodes(DysonSphere s, bool upload)
        {
            DysonNodeRData[] pool = s.nrdPool;
            DysonSphereLayer[] byId = s.layersIdBased;
            if (pool == null || byId == null) return;
            for (int j = 1; j < s.nrdCursor; j++)
            {
                DysonSphereLayer l = byId[pool[j].layerId];
                pool[j].layerRot = l != null ? l.currentRotation : Quaternion.identity;
            }
            if (upload && s.nrdBuffer != null) s.nrdBuffer.SetData(pool);
        }

        /// <summary>The sphere the game draws this frame: your star's, or the one the starmap / the Dyson sphere editor shows
        /// (the same choice GameLogic makes for the swarm it draws).</summary>
        public static bool IsDrawnSphere(DysonSphere sphere)
        {
            StarData star = sphere.starData;
            if (star == null) return true;
            switch (DysonSphere.renderPlace)
            {
                case ERenderPlace.Universe: return GameMain.data?.localStar == star;
                case ERenderPlace.Starmap: return UIRoot.instance?.uiGame?.starmap?.viewStarSystem == star;
                case ERenderPlace.Dysonmap: return UIRoot.instance?.uiGame?.dysonEditor?.selection?.viewStar == star;
                default: return true;
            }
        }

        static void SetDirty(DysonSphere sphere, bool v)
        {
            int k = sphere?.starData?.index ?? -1;
            if (k < 0) return;
            if (k >= sphereDirty.Length) { if (!v) return; Array.Resize(ref sphereDirty, k + 16); }
            sphereDirty[k] = v;
        }

        /// <summary>DysonSwarm.DrawModel / DrawPost: a sphere whose upload was skipped gets its node data before it is drawn
        /// (switching stars or views while the game is paused, when no tick runs).</summary>
        public static void SwarmDrawPrefix(DysonSwarm __instance)
        {
            DysonSphere s = __instance?.dysonSphere;
            int k = s?.starData?.index ?? -1;
            if (k < 0 || k >= sphereDirty.Length || !sphereDirty[k]) return;
            sphereDirty[k] = false;
            RefreshNodes(s, true);
            SphereUploadsLate++;
        }

        /// <summary>DysonSwarm.Dispatch_UpdateVel / Dispatch_UpdatePos (called by DysonSwarm.GameTick every logic tick): the
        /// two compute-shader passes that move every sail of the swarm on the graphics card. Run only for the swarm being
        /// drawn. The sail positions are read back by the game only to draw them and to save them (Export); expiry,
        /// absorption orders, the sail count and the swarm's power are kept on the CPU and do not use them.</summary>
        public static bool SwarmComputePrefix(DysonSwarm __instance)
        {
            if (!Enabled || !SwarmDrawnOnly) return true;
            DysonSphere s = __instance?.dysonSphere;
            if (s == null || IsDrawnSphere(s)) return true;
            SwarmPassesSkipped++;
            return false;
        }

        /// <summary>DysonSphere.Export: nrdPool is saved, so a sphere whose drawing data waited is brought up to date first
        /// (the game recomputes it every tick after loading anyway).</summary>
        public static void SphereExportPrefix(DysonSphere __instance)
        {
            int k = __instance?.starData?.index ?? -1;
            if (k < 0 || k >= sphereDirty.Length || !sphereDirty[k]) return;
            RefreshNodes(__instance, false);
        }

        // ------------------------------------------------------------------ runtime read / set (RenderTrimSet.cs, by reflection)
        public static Dictionary<string, object> Read() => new Dictionary<string, object>
        {
            ["version"] = PlanetFreeze.Plugin.VERSION, ["guardOk"] = GuardOk, ["guard"] = GuardInfo, ["lastError"] = LastError,
            ["enabled"] = Enabled, ["mode"] = Mode.ToString(), ["nearDistance"] = NearDistance, ["shipShadows"] = ShipShadows,
            ["cargoShadows"] = CargoShadows, ["beltShadows"] = BeltShadows, ["droneShadows"] = DroneShadows,
            ["shipsDrawnLastFrame"] = ShipsDrawn, ["shipsTotalLastFrame"] = ShipsTotal, ["stationsWithShips"] = StationsWithShips,
            ["selectionFrames"] = ShipFrames, ["selectionActive"] = GuardOk && Enabled && Mode != ShipMode.All, ["shipsMovingLastFrame"] = ShipsMoving,
            ["trimUploads"] = TrimUploads, ["uploadBytesSaved"] = UploadBytesSaved, ["idleStationsSkipped"] = IdleStationsSkipped,
            ["lazySphereUpload"] = LazySphereUpload, ["sphereUploadsSkipped"] = SphereUploadsSkipped, ["sphereUploadsLate"] = SphereUploadsLate,
            ["swarmDrawnOnly"] = SwarmDrawnOnly, ["swarmPassesSkipped"] = SwarmPassesSkipped,
        };

        /// <summary>Sets one option through its config entry (saves the cfg, raises SettingChanged). Returns the new value as text.</summary>
        public static string Set(string key, string value)
        {
            if (Options.Enabled == null) throw new InvalidOperationException("Render Trim options not bound");
            switch (key.Trim().ToLowerInvariant())
            {
                case "enabled": Options.Enabled.Value = ParseBool(value); return Options.Enabled.Value.ToString();
                case "mode": Options.Mode.Value = (ShipMode)Enum.Parse(typeof(ShipMode), value.Trim(), true); return Options.Mode.Value.ToString();
                case "neardistance": Options.NearDistance.Value = float.Parse(value, CultureInfo.InvariantCulture); return Options.NearDistance.Value.ToString(CultureInfo.InvariantCulture);
                case "shipshadows": Options.ShipShadows.Value = ParseBool(value); return Options.ShipShadows.Value.ToString();
                case "cargoshadows": Options.CargoShadows.Value = ParseBool(value); return Options.CargoShadows.Value.ToString();
                case "beltshadows": Options.BeltShadows.Value = ParseBool(value); return Options.BeltShadows.Value.ToString();
                case "droneshadows": Options.DroneShadows.Value = ParseBool(value); return Options.DroneShadows.Value.ToString();
                case "trimuploads": Options.TrimUploads.Value = ParseBool(value); return Options.TrimUploads.Value.ToString();
                case "lazysphereupload": Options.LazySphereUpload.Value = ParseBool(value); return Options.LazySphereUpload.Value.ToString();
                case "swarmdrawnonly": Options.SwarmDrawnOnly.Value = ParseBool(value); return Options.SwarmDrawnOnly.Value.ToString();
            }
            throw new ArgumentException("unknown option " + key + " (enabled, mode, neardistance, shipshadows, cargoshadows, beltshadows, droneshadows, trimuploads, lazysphereupload, swarmdrawnonly)");
        }

        static bool ParseBool(string v)
        {
            string s = v.Trim().ToLowerInvariant();
            if (s == "1" || s == "true" || s == "on" || s == "yes") return true;
            if (s == "0" || s == "false" || s == "off" || s == "no") return false;
            throw new ArgumentException("not a boolean: " + v);
        }
    }
}
