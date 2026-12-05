using HarmonyLib;

namespace PlanetFreeze
{
    /// <summary>
    /// Planet Freeze 1.3.0: a Dyson sphere's power is recalculated at most once every <see cref="EveryTicks"/> ticks.
    ///
    /// DysonSphere.BeforeGameTick sums the generation of every node and shell of the sphere (and its swarm's sails) whenever
    /// needRecalculatePower is set. A sphere still absorbing sails into its shells, or whose swarm loses expiring sails, sets
    /// it every tick: 15 such spheres of 900 nodes / 650 shells took 1.0 ms of main-thread time a tick. Here the first
    /// request after a quiet spell is served at once (a single change applies the same tick, as in the game); while requests
    /// keep coming the sum is redone every EveryTicks ticks, so the sphere's power lags its growth by at most that long.
    /// The flag stays set until it is served; energyReqCurrentTick is reset every tick as in the game.
    /// </summary>
    public static class SphereRecalc
    {
        public static int EveryTicks = 30;
        public static long Skipped, Served;
        static long[] last = new long[0];

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DysonSphere), nameof(DysonSphere.BeforeGameTick))]
        static bool BeforeGameTick_Prefix(DysonSphere __instance, long times)
        {
            if (EveryTicks <= 1 || !__instance.needRecalculatePower) return true;
            int k = __instance.starData != null ? __instance.starData.index : -1;
            if (k < 0) return true;
            if (k >= last.Length)
            {
                long[] n = new long[k + 16];
                for (int i = 0; i < n.Length; i++) n[i] = long.MinValue;
                System.Array.Copy(last, n, last.Length);
                last = n;
            }
            long t = last[k];
            if (t != long.MinValue && times >= t && times - t < EveryTicks)
            {
                __instance.energyReqCurrentTick = 0L;
                Skipped++;
                return false;
            }
            last[k] = times;
            Served++;
            return true;
        }
    }
}
