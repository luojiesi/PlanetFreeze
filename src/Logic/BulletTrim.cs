using HarmonyLib;

namespace PlanetFreeze
{
    /// <summary>
    /// 1.3.0, config [Performance] TrimEmptyBulletPools. Every star's sail-bullet pool (DysonSwarm.bulletPool) is walked
    /// from 1 to its high-water mark bulletCursor on every tick (the worker task GameLogic.DysonSwarmBullet over ordinals
    /// built from bulletCursor, plus DysonSwarm.GameTick's own loops), whether the slots hold bullets or not. The cursor
    /// never comes down: RemoveBullet only empties the slot and pushes its id on bulletRecycle. A launch planet that was
    /// awake once (measuring, or before launch freezing) leaves a pool of 20 000 - 110 000 slots behind; with its planet
    /// frozen (sails replayed straight into the swarm, no bullets) the pool is empty but still walked. Measured
    /// 2026-12-05 on the 37-white-planet save: 15 pools, 959 900 slots, 0 live bullets, 45 CPU-ms a frame on the workers.
    ///
    /// Here, every 60 ticks on the main thread before the tick's tasks (GameLogic.LogicFrame prefix), a pool holding NO
    /// live bullet (bulletCursor - 1 == bulletRecycleCursor: every slot ever used is on the recycle list) is set back to
    /// bulletCursor = 1, bulletRecycleCursor = 0, i.e. the state of a pool that never fired (slots are already empty:
    /// SetEmpty). Nothing else holds bullet ids (EjectorComponent drops AddBullet's result); the only other reader,
    /// ACH_CompleteNoLaunchSail, counts cursor - recycle - 1 = 0 before and after. The next AddBullet takes id 1 instead
    /// of a recycled id: ids only order the bullet loop. Pools with live bullets are left alone.
    /// Measured: the bullet task gone from the profile (45 worker-ms a frame); steps / frames a second unchanged within the
    /// noise in a side-by-side lab (the workers did it in otherwise idle time). CPU only.
    /// </summary>
    public static class BulletTrim
    {
        public static volatile bool Enabled = true;
        public static int EveryTicks = 60;
        public static long PoolsTrimmed, SlotsTrimmed;

        [HarmonyPrefix, HarmonyPatch(typeof(GameLogic), nameof(GameLogic.LogicFrame))]
        static void Prefix()
        {
            if (!Enabled) return;
            GameData data = GameMain.data;
            if (data == null || data.dysonSpheres == null) return;
            if (EveryTicks > 1 && GameMain.gameTick % EveryTicks != 0) return;
            Trim(data.dysonSpheres);
        }

        /// <summary>Resets every pool without a live bullet; returns how many pools were reset.</summary>
        public static int Trim(DysonSphere[] spheres)
        {
            int n = 0;
            for (int i = 0; i < spheres.Length; i++)
            {
                DysonSwarm w = spheres[i]?.swarm;
                if (w == null || w.bulletCursor <= 1) continue;
                lock (w.bullet_pool_lock)
                {
                    if (w.bulletCursor > 1 && w.bulletCursor - 1 == w.bulletRecycleCursor)
                    {
                        SlotsTrimmed += w.bulletCursor - 1;
                        w.bulletCursor = 1;
                        w.bulletRecycleCursor = 0;
                        PoolsTrimmed++;
                        n++;
                    }
                }
            }
            return n;
        }
    }
}
