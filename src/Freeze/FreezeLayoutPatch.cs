using HarmonyLib;

// PlanetFreeze fork: a frozen (or measuring) planet hears about layout changes at once. Without this the entity / prebuild
// / station signature is compared every 60 ticks only; nothing in the frozen path touches belts or buildings, but a
// station removed and another built at the same id with the same slot items in between would get the frozen flow for up
// to 60 ticks. The postfixes only set a flag; DecideMode wakes the factory (Layout) at the next tick start.
namespace PlanetFreeze
{
    [HarmonyPatch]
    public static class FreezeLayoutPatch
    {
        static void Mark(PlanetFactory f, string what)
        {
            if (f == null || FreezeManager.Mode == FreezeMode.Off) return;
            if (MainManager.TryGet(f.index, out var m) && (m.Mode == FactoryMode.Frozen || m.Mode == FactoryMode.Shadow || m.Mode == FactoryMode.Measuring))
                m.LayoutChanged = what;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.RemoveEntityWithComponents))]
        static void AfterRemoveEntity(PlanetFactory __instance, int id) => Mark(__instance, "entity " + id + " removed");

        [HarmonyPostfix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.AddPrebuildDataWithComponents))]
        static void AfterAddPrebuild(PlanetFactory __instance) => Mark(__instance, "prebuild added");

        [HarmonyPostfix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.RemovePrebuildWithComponents))]
        static void AfterRemovePrebuild(PlanetFactory __instance, int id) => Mark(__instance, "prebuild " + id + " removed");

        [HarmonyPostfix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.AddEntityDataWithComponents))]
        static void AfterAddEntity(PlanetFactory __instance) => Mark(__instance, "entity built");

        [HarmonyPostfix, HarmonyPatch(typeof(PlanetTransport), nameof(PlanetTransport.SetStationStorage))]
        static void AfterSetStorage(PlanetTransport __instance, int stationId, int storageIdx) => Mark(__instance.factory, $"station {stationId} slot {storageIdx} set");
    }
}
