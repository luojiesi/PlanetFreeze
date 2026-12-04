using System;
using System.Threading;
using UnityEngine;

// PlanetFreeze 1.2.0 (FreezeLaunchers): factories with EM-rail ejectors / vertical launching silos may freeze.
//
// Measuring: the transpilers on EjectorComponent.InternalUpdate / SiloComponent.InternalUpdate (DysonLogic.cs) call
// LaunchHooks after every launch; a Measuring factory counts sails per swarm orbit (the orbit the bullet flies to,
// runtimeOrbitId) and rockets. Slow measuring's idle ticks count what upstream's DysonIdleTick replays.
//
// Frozen (frame begin, task 1001, main thread, nothing else touches the sphere then): the averaged launches with exact carry
//   sails:   DysonSwarm.AddSolarSailList, the game's own deferred insertion of an arriving bullet (GameLogic
//            _dyson_sphere_bullet_parallel). DysonSwarmGameTickPost (task 3321, main thread) adds them with the normal
//            sail life (expiry = now + solarSailLife), orbit count, and registers 11901 on the sphere's statistics as
//            for a real sail. No bullet is simulated: the flight (a few seconds) is skipped. Position / velocity as a
//            bullet from this planet arriving: the orbit point the planet's ejectors aim at, the game's scatter.
//   rockets: per rocket DysonSphere.OrderConstructSp + ConstructSp on the sphere's auto node, i.e. what AddDysonRocket
//            does at launch and RocketGameTick at arrival (structure point, 11902 statistics), without the flight.
//            Only while the sphere has an auto node (what the silos test); otherwise the rockets wait (bank) and the
//            factory wakes after FreezeCore.NoTargetWakeTicks.
// The sails / rockets the launchers take from their belts are the towers' measured flow (station replay) and the
// factory's measured consumption statistics, as before: nothing is registered twice.
namespace PlanetFreeze
{
    /// <summary>Entry points of the ejector / silo transpilers, and the test seams of the frozen launch replay.</summary>
    public static class LaunchHooks
    {
        /// <summary>The ejector / silo transpiler is in place (else such factories never freeze).</summary>
        public static bool EjectorHooked, SiloHooked;
        /// <summary>The launch replay threw once: launcher factories are no longer candidates (until restart).</summary>
        public static string ReplayBroken;
        /// <summary>Tests: replaces putting sails into the swarm (factory, swarm, orbit, count).</summary>
        public static Action<FactoryManager, DysonSwarm, int, long> SailSink;
        /// <summary>Tests: replaces building structure points (factory, sphere, rockets).</summary>
        public static Action<FactoryManager, DysonSphere, long> RocketSink;
        /// <summary>Galaxy totals of the frozen replay since the game started (diagnostics).</summary>
        public static long ReplayedSails, ReplayedRockets;

        /// <summary>After swarm.AddBullet in EjectorComponent.InternalUpdate (any worker thread).</summary>
        public static void OnEjectorFired(int planetId, Vector3 localPos, int orbitId, int runtimeOrbitId)
        {
            if (!MainManager.Planets.TryGetValue(planetId, out var m)) return;
            if (m.IsNextIdle) m.AddDysonData(planetId, -orbitId, localPos);   // upstream: replayed on its idle ticks
            m.CountSail(runtimeOrbitId);
        }

        /// <summary>After sphere.AddDysonRocket in SiloComponent.InternalUpdate (any worker thread).</summary>
        public static void OnSiloFired(int planetId, Vector3 localPos, DysonNode node)
        {
            if (!MainManager.Planets.TryGetValue(planetId, out var m)) return;
            // Assume layerId < 16, nodeId < 4096 (upstream)
            if (m.IsNextIdle) m.AddDysonData(planetId, (node.layerId << 12) | (node.id & 0x0FFF), localPos);
            m.CountRocket();
        }
    }

    public partial class FactoryManager
    {
        public const int MaxLaunchOrbit = 64;
        readonly long[] sailCounter = new long[MaxLaunchOrbit];
        long rocketCounter;
        volatile bool launchSeen;
        /// <summary>The factory has EM-rail ejectors / vertical launching silos (known after the building check).</summary>
        public bool HasEjectors, HasSilos;
        long sigEjectors, orbitSigAtFreeze, layerSigAtFreeze;
        bool targetsAtFreeze;
        int rocketIndex;
        long[] sailDue;
        string launcherBlock;
        /// <summary>What the frozen replay launched since this factory's manager exists (diagnostics).</summary>
        public long SailsReplayed, RocketsReplayed;

        bool LauncherFactory => (HasEjectors || HasSilos) && FreezeManager.Options.Launchers;

        /// <summary>Hook (worker thread): one sail launched to <paramref name="orbit"/>; counted while Measuring.</summary>
        internal void CountSail(int orbit)
        {
            if (Mode != FactoryMode.Measuring || orbit <= 0 || orbit >= MaxLaunchOrbit) return;
            Interlocked.Increment(ref sailCounter[orbit]);
            launchSeen = true;
        }

        /// <summary>Hook (worker thread): one rocket launched; counted while Measuring.</summary>
        internal void CountRocket()
        {
            if (Mode != FactoryMode.Measuring) return;
            Interlocked.Increment(ref rocketCounter);
            launchSeen = true;
        }

        void ResetLaunchCounters()
        {
            for (int o = 0; o < MaxLaunchOrbit; o++) Interlocked.Exchange(ref sailCounter[o], 0);
            Interlocked.Exchange(ref rocketCounter, 0);
            launchSeen = false;
        }

        /// <summary>MeasureEnd: this tick's launches into the window.</summary>
        void TakeLaunches(WindowRecord cur)
        {
            if (!launchSeen) return;
            launchSeen = false;
            for (int o = 1; o < MaxLaunchOrbit; o++)
            {
                if (Interlocked.Read(ref sailCounter[o]) == 0) continue;
                cur.AddSails(o, Interlocked.Exchange(ref sailCounter[o], 0));
            }
            cur.Rockets += Interlocked.Exchange(ref rocketCounter, 0);
        }

        // ------------------------------------------------------------------ signatures

        /// <summary>The ejectors' orbit settings (orbit id, auto orbit) of a factory.</summary>
        public static long EjectorSignature(PlanetFactory f)
        {
            var fs = f?.factorySystem;
            if (fs?.ejectorPool == null) return 0;
            unchecked
            {
                long h = fs.ejectorCursor * 1000003L;
                for (int i = 1; i < fs.ejectorCursor; i++)
                {
                    ref var e = ref fs.ejectorPool[i];
                    if (e.id != i) continue;
                    h = h * 31 + i;
                    h = h * 1000003L + e.orbitId;
                    h = h * 31 + (e.autoOrbit ? 1 : 0);
                }
                return h;
            }
        }

        /// <summary>The swarm's orbits: id, enabled, radius, plane (not the sail counts).</summary>
        public static long OrbitSignature(DysonSwarm sw)
        {
            if (sw?.orbits == null) return 0;
            unchecked
            {
                long h = sw.orbitCursor * 1000003L;
                int n = Math.Min(sw.orbits.Length, Math.Max(sw.orbitCursor, 31));
                for (int o = 1; o < n; o++)
                {
                    var so = sw.orbits[o];
                    h = h * 31 + so.id;
                    h = h * 31 + (so.enabled ? 1 : 0);
                    h = h * 1000003L + (long)Math.Round(so.radius * 16.0);
                    h = h * 1000003L + (long)Math.Round(so.up.x * 1e5);
                    h = h * 1000003L + (long)Math.Round(so.up.y * 1e5);
                    h = h * 1000003L + (long)Math.Round(so.up.z * 1e5);
                }
                return h;
            }
        }

        /// <summary>The sphere's layers: ids, node / frame / shell cursors, radius (not the construction progress).</summary>
        public static long LayerSignature(DysonSphere s)
        {
            var layers = s?.layersIdBased;
            if (layers == null) return 0;
            unchecked
            {
                long h = layers.Length * 1000003L;
                for (int i = 1; i < layers.Length; i++)
                {
                    var l = layers[i];
                    if (l == null || l.id != i) continue;
                    h = h * 31 + i;
                    h = h * 1000003L + l.nodeCursor;
                    h = h * 1000003L + l.frameCursor;
                    h = h * 1000003L + l.shellCursor;
                    h = h * 1000003L + (long)Math.Round(l.orbitRadius);
                }
                return h;
            }
        }

        /// <summary>The sphere has a node that still needs structure points (what SiloComponent.InternalUpdate tests).</summary>
        public static bool HasRocketTarget(DysonSphere s)
        {
            if (s?.autoNodes == null) return false;
            return s.GetAutoNodeCount() > 0;
        }

        /// <summary>DoFreeze / restore: the sphere as it was.</summary>
        void TakeLauncherFreezeState()
        {
            if (!LauncherFactory) { orbitSigAtFreeze = 0; layerSigAtFreeze = 0; targetsAtFreeze = false; return; }
            var sph = SafeSphere();
            orbitSigAtFreeze = OrbitSignature(sph?.swarm);
            layerSigAtFreeze = LayerSignature(sph);
            targetsAtFreeze = HasRocketTarget(sph);
        }

        /// <summary>Frozen, every 60 ticks: the star's swarm / sphere changed in a way that changes this factory's launches.</summary>
        bool LauncherChanged(out string note)
        {
            note = "";
            if (!LauncherFactory || Core == null) return false;
            var sph = SafeSphere();
            if (HasEjectors && OrbitSignature(sph?.swarm) != orbitSigAtFreeze) { note = "swarm orbits changed (added / removed / enabled / edited)"; return true; }
            if (HasSilos && LayerSignature(sph) != layerSigAtFreeze) { note = "sphere layers changed (layers / nodes / frames / shells added or removed)"; return true; }
            if (HasSilos && Core.NumRockets == 0 && !targetsAtFreeze && HasRocketTarget(sph)) { note = "the sphere has something to build again (silos idle while measured)"; return true; }
            return false;
        }

        // ------------------------------------------------------------------ frozen replay (frame begin, main thread)

        /// <summary>Frozen launchers: this tick's averaged sails and rockets (FreezeManager.AddFrozenLaunches).</summary>
        internal void FrozenLaunch()
        {
            var core = Core;
            if (core == null || !core.HasLaunches) return;
            var sph = SafeSphere();
            if (sph == null) return;
            if (core.NumSails != null)
            {
                var sw = sph.swarm;
                if (sailDue == null || sailDue.Length != core.NumSails.Length) sailDue = new long[core.NumSails.Length];
                core.SailStep(sailDue);
                for (int o = 1; o < sailDue.Length; o++)
                {
                    long n = sailDue[o];
                    if (n <= 0) continue;
                    // a real ejector stops when its orbit is gone or disabled; a bullet in flight needs the orbit to exist
                    if (sw?.orbits == null || o >= sw.orbitCursor || o >= sw.orbits.Length || sw.orbits[o].id != o || !sw.orbits[o].enabled)
                    {
                        if (PendingWake < 0) { PendingDetail = new WakeDetail { Note = $"swarm orbit {o} gone or disabled ({core.SailsPerMinute(o):0.#} sails/min were going there)" }; PendingWake = (int)WakeReason.Dyson; }
                        continue;
                    }
                    if (LaunchHooks.SailSink != null) LaunchHooks.SailSink(this, sw, o, n);
                    else AddSailsToSwarm(sw, o, (int)n);
                    SailsReplayed += n;
                    LaunchHooks.ReplayedSails += n;
                }
            }
            if (core.NumRockets > 0)
            {
                long r = core.RocketStep(HasRocketTarget(sph), out bool wake);
                if (r > 0)
                {
                    long built = LaunchHooks.RocketSink != null ? Sink(sph, r) : BuildRockets(sph, r);
                    if (built < r) core.RocketBank += r - built;   // the targets ran out within this tick: they wait
                    RocketsReplayed += built;
                    LaunchHooks.ReplayedRockets += built;
                }
                if (wake && PendingWake < 0)
                {
                    PendingDetail = new WakeDetail { Note = $"the sphere has nothing to build: no rocket target for {core.NoTargetRun} ticks ({core.RocketsPerMinute:0.#} rockets/min frozen, {core.RocketBank} waiting)" };
                    PendingWake = (int)WakeReason.Dyson;
                }
            }
        }

        long Sink(DysonSphere sph, long r) { LaunchHooks.RocketSink(this, sph, r); return r; }

        /// <summary>
        /// n sails arriving at orbit <paramref name="orbit"/> from this planet, as GameLogic's bullet tick hands them over:
        /// position = the orbit point the planet's ejectors aim at (EjectorComponent: star + Cross(up, star - muzzle).normalized
        /// x radius) with AddBullet's scatter, velocity = the circular orbit speed there with AddBullet's and the arrival's scatter.
        /// </summary>
        void AddSailsToSwarm(DysonSwarm sw, int orbit, int n)
        {
            var astro = GameMain.data.galaxy.astrosData;
            int pid = factory.planetId, sid = pid / 100 * 100;
            VectorLF3 star = astro[sid].uPos, planet = astro[pid].uPos;
            VectorLF3 up = sw.orbits[orbit].up;
            double radius = sw.orbits[orbit].radius;
            VectorLF3 end = VectorLF3.Cross(up, star - planet).normalized * radius;   // relative to the star
            double maxt = (star + end - planet).magnitude / 5000.0;                   // flight seconds (EjectorComponent: targetDist / 5000)
            double sc = maxt * 0.15;
            if (sc > 1) { sc = Math.Log(sc) + 1; sc = Math.Log(sc) + 1; }
            VectorLF3 vel = VectorLF3.Cross(end, up).normalized * Math.Sqrt(sw.dysonSphere.gravity / radius);
            for (int i = 0; i < n; i++)
            {
                VectorLF3 p = end + RandomTable.SphericNormal(ref sw.randSeed, sc * 150.0);
                VectorLF3 v = vel + RandomTable.SphericNormal(ref sw.randSeed, sc * 0.48) + RandomTable.SphericNormal(ref sw.randSeed, 0.5);
                var ss = default(DysonSail);
                ss.px = (float)p.x; ss.py = (float)p.y; ss.pz = (float)p.z;
                ss.vx = (float)v.x; ss.vy = (float)v.y; ss.vz = (float)v.z;
                ss.gs = 1f;
                sw.AddSolarSailList(ref ss, orbit);
            }
        }

        /// <summary>
        /// n rockets: per rocket the auto node the silo would aim at, its structure point ordered (AddDysonRocket) and built
        /// (RocketGameTick on arrival). Returns how many found a target.
        /// </summary>
        long BuildRockets(DysonSphere sph, long n)
        {
            long built = 0;
            lock (sph.dysonSphere_mx)
            {
                for (long k = 0; k < n; k++)
                {
                    if (sph.GetAutoNodeCount() <= 0) break;
                    rocketIndex = (rocketIndex + 1) & 0x3FFFFFFF;
                    var node = sph.GetAutoDysonNode(rocketIndex);
                    if (node == null) break;
                    sph.OrderConstructSp(node);
                    sph.ConstructSp(node);
                    built++;
                }
            }
            if (built > 0)
            {
                try { sph.gameData?.spaceSector?.AddHivePlanetHatred(sph.starData.index, factory.planetId, (int)built); }   // as SiloComponent does per launch
                catch { }
            }
            return built;
        }
    }
}
