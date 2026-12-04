using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using UnityEngine;

namespace PlanetFreeze
{
    /// <summary>
    /// PlanetFreeze fork (2026-12-04): split the interstellar ship flight of heavy planets across the transport workers.
    ///
    /// The game ticks one planet's stations on ONE worker (PlanetTransport.GameTick: per station InternalTickLocal, then
    /// InternalTickRemote = that station's ships). A planet with 622 ILS and 5 000 ships in flight takes 2.7 ms there
    /// while the other 22 workers are idle after ~1 ms: the whole phase waits for it.
    ///
    /// Here: before the transport phase (main thread) planets whose working ships exceed max(MinShips, total / (2 x
    /// workers)) are marked; their GameTick skips InternalTickRemote (transpiled call site), and after the planet loop
    /// every worker takes chunks of ~ChunkShips ships of those planets and runs InternalTickRemote for them. A chunk
    /// starts only after its planet's GameTick returned, so a station's local and remote tick never overlap; different
    /// stations' remote ticks already run concurrently in the game (one planet per worker) and lock what they share
    /// (storages, statistics). Still inside the transport phase: Planet Freeze's Before/AfterTransport snapshots bracket
    /// it as before. What changes: UpdateNeeds and the dustbin cut of such a planet see the storage before its ships of
    /// this tick (one tick later), and its stations' ship order within the tick.
    /// </summary>
    public static class ShipSplit
    {
        public static bool Enabled = true;
        public static int MinShips = 256;
        public static int ChunkShips = 160;
        public const int ReplanTicks = 60;

        static long activeTick = -1;
        static long plannedTick = -1000;
        static bool[] deferred = new bool[0];
        static int[] done = new int[0];
        static int[] chunkFactory = new int[64], chunkStart = new int[64], chunkEnd = new int[64];
        static int chunkCount, chunkCursor;
        static bool transpiled;

        // per-tick arguments, identical to the ones PlanetTransport.GameTick computes
        static int timeGene, shipCarries;
        static float sailSpeed, warpSpeed;
        static StationComponent[] gStationPool;
        static AstroData[] astros;
        static VectorLF3 relPos;
        static Quaternion relRot;
        static bool starmap;

        // read-only statistics (FreezeRead)
        public static int DeferredPlanets, Chunks, LateChunks, SpinTimeouts;
        public static long TicksSplit;

        [HarmonyTranspiler]
        [HarmonyPatch(typeof(PlanetTransport), nameof(PlanetTransport.GameTick))]
        static IEnumerable<CodeInstruction> GameTick_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo remote = AccessTools.Method(typeof(StationComponent), nameof(StationComponent.InternalTickRemote));
            MethodInfo mine = AccessTools.Method(typeof(ShipSplit), nameof(TickRemote));
            var list = new List<CodeInstruction>(instructions);
            int hits = 0;
            foreach (CodeInstruction ci in list)
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo m && m == remote) hits++;
            if (hits != 1 || remote == null || mine == null)
            {
                Log.Warn($"ShipSplit: InternalTickRemote call sites in PlanetTransport.GameTick = {hits} (expected 1): ship split off");
                transpiled = false;
                return list;
            }
            foreach (CodeInstruction ci in list)
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo m && m == remote)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = mine;
                }
            transpiled = true;
            return list;
        }

        /// <summary>Replaces the call in PlanetTransport.GameTick (same arguments, the station first).</summary>
        public static void TickRemote(StationComponent st, PlanetFactory factory, int timeGene, float shipSailSpeed, float shipWarpSpeed, int shipCarries,
            StationComponent[] gStationPool, AstroData[] astroPoses, ref VectorLF3 relativePos, ref Quaternion relativeRot, bool starmap, int[] consumeRegister)
        {
            if (activeTick == GameMain.gameTick)
            {
                int f = factory.index;
                bool[] d = deferred;
                if (f >= 0 && f < d.Length && d[f]) return;
            }
            st.InternalTickRemote(factory, timeGene, shipSailSpeed, shipWarpSpeed, shipCarries, gStationPool, astroPoses, ref relativePos, ref relativeRot, starmap, consumeRegister);
        }

        /// <summary>Main thread, before the transport phase (multithreaded logic only).</summary>
        public static void Prepare(int workerThreads)
        {
            activeTick = -1;
            if (!Enabled || !transpiled) return;
            GameData data = GameMain.data;
            if (data == null || data.factories == null) return;
            int n = data.factoryCount;
            long tick = GameMain.gameTick;
            if (deferred.Length < n) { deferred = new bool[n + 16]; done = new int[n + 16]; plannedTick = -1000; }
            if (tick - plannedTick >= ReplanTicks || tick < plannedTick) Plan(data, n, Math.Max(1, workerThreads));
            if (chunkCount == 0) return;
            Array.Clear(done, 0, done.Length);
            chunkCursor = 0;
            int g = (int)(tick % 60);
            timeGene = g < 0 ? g + 60 : g;
            GameHistoryData history = GameMain.history;
            sailSpeed = history.logisticShipSailSpeedModified;
            warpSpeed = history.logisticShipWarpDrive ? history.logisticShipWarpSpeedModified : sailSpeed;
            shipCarries = history.logisticShipCarries;
            gStationPool = data.galacticTransport.stationPool;
            astros = data.galaxy.astrosData;
            relPos = data.relativePos;
            relRot = data.relativeRot;
            starmap = UIGame.viewMode == EViewMode.Starmap;
            activeTick = tick;
            TicksSplit++;
        }

        static void Plan(GameData data, int n, int workers)
        {
            plannedTick = GameMain.gameTick;
            Array.Clear(deferred, 0, deferred.Length);
            chunkCount = 0;
            int[] ships = new int[n];
            long total = 0;
            for (int f = 0; f < n; f++)
            {
                PlanetTransport t = data.factories[f]?.transport;
                if (t == null || t.stationPool == null) continue;
                int s = 0;
                for (int i = 1; i < t.stationCursor; i++)
                {
                    StationComponent st = t.stationPool[i];
                    if (st != null && st.id == i && st.isStellar) s += st.workShipCount;
                }
                ships[f] = s;
                total += s;
            }
            long threshold = Math.Max(MinShips, total / (2 * workers));
            int planets = 0;
            for (int f = 0; f < n; f++)
            {
                if (ships[f] < threshold) continue;
                PlanetTransport t = data.factories[f].transport;
                deferred[f] = true;
                planets++;
                int start = 1, acc = 0;
                for (int i = 1; i < t.stationCursor; i++)
                {
                    StationComponent st = t.stationPool[i];
                    if (st != null && st.id == i && st.isStellar) acc += st.workShipCount + 1;
                    if (acc >= ChunkShips) { AddChunk(f, start, i + 1); start = i + 1; acc = 0; }
                }
                AddChunk(f, start, int.MaxValue); // to the end of the pool at run time: towers built later are covered
            }
            DeferredPlanets = planets;
            Chunks = chunkCount;
        }

        static void AddChunk(int f, int start, int end)
        {
            if (chunkCount == chunkFactory.Length)
            {
                Array.Resize(ref chunkFactory, chunkCount * 2);
                Array.Resize(ref chunkStart, chunkCount * 2);
                Array.Resize(ref chunkEnd, chunkCount * 2);
            }
            chunkFactory[chunkCount] = f; chunkStart[chunkCount] = start; chunkEnd[chunkCount] = end;
            chunkCount++;
        }

        /// <summary>Worker, right after its planet's GameTick returned (also when it threw).</summary>
        public static void MarkDone(int factoryIndex)
        {
            int[] d = done;
            if (activeTick == GameMain.gameTick && factoryIndex >= 0 && factoryIndex < d.Length) Volatile.Write(ref d[factoryIndex], 1);
        }

        /// <summary>Worker, after the planet loop of the transport phase.</summary>
        public static void RunChunks(int threadOrdinal)
        {
            if (activeTick != GameMain.gameTick) return;
            while (true)
            {
                int c = Interlocked.Increment(ref chunkCursor) - 1;
                if (c >= chunkCount) return;
                RunChunk(c, threadOrdinal, true);
            }
        }

        static void RunChunk(int c, int threadOrdinal, bool wait)
        {
            int f = chunkFactory[c];
            if (wait)
            {
                // the planet was taken by another worker before this one left the planet loop: wait for its GameTick
                var spin = new SpinWait();
                long t0 = 0;
                while (Volatile.Read(ref done[f]) == 0)
                {
                    spin.SpinOnce();
                    if (spin.Count % 64 == 0)
                    {
                        long now = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (t0 == 0) t0 = now;
                        else if (now - t0 > System.Diagnostics.Stopwatch.Frequency / 2) { Interlocked.Increment(ref SpinTimeouts); break; }
                    }
                }
            }
            PlanetFactory factory = GameMain.data.factories[f];
            PlanetTransport t = factory?.transport;
            if (t == null) return;
            int[] consumeRegister = GameMain.statistics.production.factoryStatPool[f].consumeRegister;
            StationComponent[] pool = t.stationPool;
            int end = Math.Min(chunkEnd[c], t.stationCursor);
            VectorLF3 rp = relPos;
            Quaternion rr = relRot;
            if (threadOrdinal >= 0) DeepProfiler.BeginSample(DPEntry.Transport, threadOrdinal, factory.planetId);
            for (int i = chunkStart[c]; i < end; i++)
            {
                StationComponent st = pool[i];
                if (st == null || st.id != i || !st.isStellar) continue;
                st.InternalTickRemote(factory, timeGene, sailSpeed, warpSpeed, shipCarries, gStationPool, astros, ref rp, ref rr, starmap, consumeRegister);
            }
            if (threadOrdinal >= 0) DeepProfiler.EndSample(threadOrdinal, -2L);
        }

        /// <summary>Main thread, after the transport phase barrier: any chunk no worker ran is run here, then off.</summary>
        public static void Finish()
        {
            if (activeTick != GameMain.gameTick) { activeTick = -1; return; }
            while (true)
            {
                int c = Interlocked.Increment(ref chunkCursor) - 1;
                if (c >= chunkCount) break;
                Interlocked.Increment(ref LateChunks);
                RunChunk(c, -1, false);
            }
            activeTick = -1;
        }
    }
}
