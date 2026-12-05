using HarmonyLib;

namespace PlanetFreeze
{
    /// <summary>
    /// 1.3.0, config [Performance] BeltStackCheckFirst. A sorter that stacks onto a belt (stack output, mostly two-way
    /// sorters) calls CargoPath.TryInsertItemWithStackIncreasement every tick while it holds items; that method first tries
    /// to add the items to the two cargos next to the insert point (CargoContainer.AddItemStackToCargo), and each try takes
    /// the planet's ONE cargo spin lock (cargoContainer_sl) before it looks whether the cargo holds the same item with room
    /// in its stack. On a backed-up belt nearly every try finds a full stack or another item, so thousands of sorters on all
    /// workers queue on that one lock: measured 15 800 such calls a tick at 4.8 us each on a stalled 45k-sorter planet
    /// (75 CPU-ms a tick, the sorter phase 9 ms on its ticks), 6.3 us each on the local full planet.
    ///
    /// Here the same test is made before the lock; only a cargo that passes it goes on to the game's locked method (which
    /// tests again and adds). The result is the game's: the caller holds the belt path's buffer lock, and everything that
    /// changes a cargo of that path (adding to its stack, picking it, removing it) holds that same lock, so the cargo's item
    /// and stack cannot change between this test and the game's. The one difference: while the planet's cargo pool is being
    /// enlarged (CargoContainer.Expand2x, under the spin lock, rare), the new array is still empty for a moment and a stack
    /// that would fit is not added this tick; the sorter keeps its items and tries again next tick.
    /// Measured with only this changed: failed tries 6.3 -> 0.6 us, the sorter phase 1.90 -> 0.34 ms a tick.
    /// </summary>
    public static class BeltStackCheck
    {
        public static volatile bool Enabled = true;

        [HarmonyPrefix, HarmonyPatch(typeof(CargoContainer), nameof(CargoContainer.AddItemStackToCargo))]
        static bool Prefix(CargoContainer __instance, int cargoId, int itemId, int maxStack)
        {
            if (!Enabled) return true;
            Cargo[] pool = __instance.cargoPool;
            return pool[cargoId].item == itemId && pool[cargoId].stack < maxStack;
        }
    }
}
