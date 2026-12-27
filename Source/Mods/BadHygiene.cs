using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Dubs Bad Hygiene and Dubs Bad Hygiene Lite by Dubwise</summary>
    /// <see href="https://github.com/Dubwise56/Dubs-Bad-Hygiene"/>
    /// <see href="https://github.com/Dubwise56/Dubs-Bad-Hygiene-Lite"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=836308268"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2570319432"/>
    [MpCompatFor("Dubwise.DubsBadHygiene")]
    [MpCompatFor("Dubwise.DubsBadHygiene.Lite")]
    [MpCompatFor("farxmai2.dbh.expanded")]
    public class BadHygiene
    {
        private static AccessTools.FieldRef<Designator, ThingDef> removePlumbingRemovalModeField;
        private static AccessTools.FieldRef<Designator, bool> placeFertilizerAddingField;
        private static AccessTools.FieldRef<object, Zone_Growing> fertilizeToggleZone;
        private static Type hygieneComp;
        private static System.Reflection.FieldInfo fertilizeZonesField;
        internal static bool fertilizeTogglePatched;

        private static bool initialized;
        private static FieldInfo poolBodiesField;
        private static FieldInfo poolDirtyField;
        private static MethodInfo poolRebuildMethod;
        private static FieldInfo fixtureBedRefsField;
        private static FieldInfo plumbingAirconsField;
        private static FieldInfo plumbingWaterTowersField;
        private static FieldInfo plumbingBoilersField;

        public BadHygiene(ModContentPack mod)
        {
            if (initialized) return;
            initialized = true;

            // RNG
            {
                var type = AccessTools.TypeByName("DubsBadHygiene.Comp_SaunaHeater");
                var methods = new[]
                {
                    AccessTools.Method(type, "SteamyNow"),
                    AccessTools.Method(type, "CompTick"),
                };

                PatchingUtilities.PatchPushPopRand(methods);
            }

            // Designators
            {
                var type = AccessTools.TypeByName("DubsBadHygiene.Designator_AreaPlaceFertilizer");
                placeFertilizerAddingField = AccessTools.FieldRefAccess<bool>(type, "Adding");
                MP.RegisterSyncWorker<Designator>(SyncFertilizerAreaDesignator, type, shouldConstruct: true);

                type = AccessTools.TypeByName("DubsBadHygiene.Designator_RemovePlumbing");
                removePlumbingRemovalModeField = AccessTools.FieldRefAccess<ThingDef>(type, "RemovalMode");
                MP.RegisterSyncWorker<Designator>(SyncRemovePlumbingDesignator, type, shouldConstruct: true);
            }

            // FIXES row 460 (26 Nov 2026): the 21 Nov update added a "Fertilize zone" toggle on growing zones
            // (HarmonyPatch_FertilizeZone, a Zone_Growing.GetGizmos postfix). Its toggleAction adds or removes the zone in
            // MapComponent_Hygiene.FertilizeZones on the clicking PC only, and WorkGiver_PlaceFertilizer reads that list.
            // The click now runs as one synced SyncedToggleFertilizeZone on every PC.
            if (LabOff.Row(460))
                Log.Message("[MPCompat - Dubs Bad Hygiene] row 460 switched off by the lab, fertilize zone toggle not synced");
            else
                PatchFertilizeToggle();

            // FIXES row 462 (26 Nov 2026): the "allow auto refuel" toggles on the wash bucket and on CompWaterFillable flip
            // allowAutoRefuel on the clicking PC only; the refill WorkGiver reads it. Each click lambda is synced.
            if (LabOff.Row(462))
                Log.Message("[MPCompat - Dubs Bad Hygiene] row 462 switched off by the lab, auto refuel toggles not synced");
            else
                PatchAutoRefuelToggles();

            // Wave 2B: PoolTiles UI rebuild guard + deterministic tick rebuild, AssignableFixture.AllSpawnedBeds read-only UI,
            // PlumbingNet.InitNet deterministic ordering, and WorkGiver/JobGiver multifaction OfPlayer checks.
            PatchWave2BDbhDeterminism();
        }

        private static void PatchWave2BDbhDeterminism()
        {
            var me = typeof(BadHygiene);

            // 1. MapComponent_PoolTiles (present in 1.7 DBH; null-guarded for 1.6 DBH Expanded)
            var poolType = AccessTools.TypeByName("DubsBadHygiene.MapComponent_PoolTiles");
            if (poolType != null)
            {
                poolBodiesField   = AccessTools.Field(poolType, "bodies");
                poolDirtyField    = AccessTools.Field(poolType, "dirty");
                poolRebuildMethod = AccessTools.DeclaredMethod(poolType, "Rebuild", Type.EmptyTypes);
                var bodiesGetter  = AccessTools.PropertyGetter(poolType, "Bodies");
                var tickMethod    = AccessTools.DeclaredMethod(poolType, "MapComponentTick", Type.EmptyTypes);
                if (poolBodiesField != null && bodiesGetter != null)
                    Track2SMF.Patch(bodiesGetter, me, prefix: nameof(PrePoolTilesGetBodies), prefixPriority: Priority.First, label: "DBH PoolTiles.get_Bodies");
                if (poolDirtyField != null && poolRebuildMethod != null && tickMethod != null)
                    Track2SMF.Patch(tickMethod, me, postfix: nameof(PostPoolTilesTick), label: "DBH PoolTiles.MapComponentTick");
            }

            // 2. Building_AssignableFixture.AllSpawnedBeds UI read-only + TickRare prune
            var fixtureType = AccessTools.TypeByName("DubsBadHygiene.Building_AssignableFixture");
            if (fixtureType != null)
            {
                fixtureBedRefsField = AccessTools.Field(fixtureType, "BedRefs");
                var allBeds = AccessTools.DeclaredMethod(fixtureType, "AllSpawnedBeds", Type.EmptyTypes);
                var tickRare = AccessTools.DeclaredMethod(fixtureType, "TickRare", Type.EmptyTypes);
                if (fixtureBedRefsField != null && allBeds != null)
                    Track2SMF.Patch(allBeds, me, prefix: nameof(PreAllSpawnedBeds), prefixPriority: Priority.First, label: "DBH AssignableFixture.AllSpawnedBeds");
                if (fixtureBedRefsField != null && tickRare != null)
                    Track2SMF.Patch(tickRare, me, postfix: nameof(PostFixtureTickRare), label: "DBH AssignableFixture.TickRare");
            }

            // 3. PlumbingNet.InitNet deterministic sort by parent.thingIDNumber
            var netType = AccessTools.TypeByName("DubsBadHygiene.PlumbingNet");
            if (netType != null)
            {
                plumbingAirconsField     = AccessTools.Field(netType, "Aircons");
                plumbingWaterTowersField = AccessTools.Field(netType, "WaterTowers");
                plumbingBoilersField     = AccessTools.Field(netType, "Boilers");
                var initNet = AccessTools.DeclaredMethod(netType, "InitNet", Type.EmptyTypes);
                if (initNet != null)
                    Track2SMF.Patch(initNet, me, postfix: nameof(PostPlumbingInitNet), label: "DBH PlumbingNet.InitNet");
            }

            // 4. Multifaction Faction.OfPlayer checks on WorkGiver_CleanBedpan / washChild / washPatient / JobGiver_UseToilet
            var ofPlayerTargets = new[]
            {
                ("DubsBadHygiene.WorkGiver_CleanBedpan", "HasJobOnThing"),
                ("DubsBadHygiene.WorkGiver_washChild",   "ShouldBeWashed"),
                ("DubsBadHygiene.WorkGiver_washPatient", "ShouldBeWashed"),
                ("DubsBadHygiene.JobGiver_UseToilet",    "TryGiveJob"),
            };
            var tr = new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks));
            foreach (var (tName, mName) in ofPlayerTargets)
            {
                var t = AccessTools.TypeByName(tName);
                var m = t == null ? null : AccessTools.DeclaredMethod(t, mName);
                if (m != null)
                    MpCompat.harmony.Patch(m, transpiler: tr);
            }
        }

        private static bool PrePoolTilesGetBodies(object __instance, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null || poolBodiesField == null)
                return true;
            __result = poolBodiesField.GetValue(__instance);
            return false;
        }

        private static void PostPoolTilesTick(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || poolDirtyField == null || poolRebuildMethod == null)
                return;
            if ((bool)poolDirtyField.GetValue(__instance))
                poolRebuildMethod.Invoke(__instance, null);
        }

        private static bool PreAllSpawnedBeds(object __instance, ref List<Building_Bed> __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null || fixtureBedRefsField == null)
                return true;
            var refs = fixtureBedRefsField.GetValue(__instance) as List<Building_Bed>;
            if (refs == null)
            {
                __result = new List<Building_Bed>();
                return false;
            }
            var copy = new List<Building_Bed>(refs.Count);
            for (int i = 0; i < refs.Count; i++)
                if (refs[i] != null && refs[i].Spawned) copy.Add(refs[i]);
            __result = copy;
            return false;
        }

        private static void PostFixtureTickRare(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fixtureBedRefsField == null)
                return;
            if (fixtureBedRefsField.GetValue(__instance) is List<Building_Bed> refs)
                refs.RemoveAll(x => x == null || !x.Spawned);
        }

        private static void PostPlumbingInitNet(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            SortCompList(plumbingAirconsField?.GetValue(__instance) as IList);
            SortCompList(plumbingWaterTowersField?.GetValue(__instance) as IList);
            SortCompList(plumbingBoilersField?.GetValue(__instance) as IList);
        }

        private static void SortCompList(IList list)
        {
            if (list == null || list.Count < 2) return;
            var items = new List<(int id, object obj)>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i] as ThingComp;
                items.Add((c?.parent?.thingIDNumber ?? int.MaxValue, list[i]));
            }
            items.Sort((a, b) => a.id.CompareTo(b.id));
            list.Clear();
            for (int i = 0; i < items.Count; i++) list.Add(items[i].obj);
        }

        private static void PatchAutoRefuelToggles()
        {
            var targets = new[]
            {
                ("DubsBadHygiene.Building_washbucket", "<GetGizmos>b__22_1"),
                ("DubsBadHygiene.CompWaterFillable", "<CompGetGizmosExtra>b__9_1"),
            };
            int count = 0;
            foreach (var (typeName, name) in targets)
            {
                var type = AccessTools.TypeByName(typeName);
                var method = type == null ? null : AccessTools.DeclaredMethod(type, name);
                if (method == null || method.IsStatic || method.ReturnType != typeof(void) || method.GetParameters().Length != 0
                    || !WritesAutoRefuel(method))
                {
                    Log.Error($"[MPCompat - Dubs Bad Hygiene] row 462: {typeName}.{name} (flips allowAutoRefuel) not found, that toggle can desync");
                    continue;
                }
                MP.RegisterSyncMethod(method);
                count++;
            }
            Log.Message($"[MPCompat - Dubs Bad Hygiene] row 462: {count} of {targets.Length} auto refuel toggles synced");
        }

        private static bool WritesAutoRefuel(System.Reflection.MethodInfo method)
        {
            var il = method.GetMethodBody()?.GetILAsByteArray();
            if (il == null) return false;
            for (int i = 0; i < il.Length - 4; i++)
            {
                if (il[i] != 0x7D) continue; // stfld
                try
                {
                    if (method.Module.ResolveField(BitConverter.ToInt32(il, i + 1), method.DeclaringType.GetGenericArguments(), null).Name == "allowAutoRefuel")
                        return true;
                }
                catch { }
            }
            return false;
        }

        private static void PatchFertilizeToggle()
        {
            var patchType = AccessTools.TypeByName("DubsBadHygiene.HarmonyPatch_FertilizeZone");
            if (patchType == null)
            {
                Log.Message("[MPCompat - Dubs Bad Hygiene] row 460: no fertilize zone toggle in this version, nothing to sync");
                return;
            }
            var display = AccessTools.Inner(patchType, "<>c__DisplayClass1_0");
            var toggle = display == null ? null : AccessTools.Method(display, "<Postfix>b__1");
            var zoneField = display == null ? null : AccessTools.Field(display, "__instance");
            hygieneComp = AccessTools.TypeByName("DubsBadHygiene.MapComponent_Hygiene");
            fertilizeZonesField = hygieneComp == null ? null : AccessTools.Field(hygieneComp, "FertilizeZones");
            if (toggle == null || toggle.ReturnType != typeof(void) || toggle.GetParameters().Length != 0 || zoneField == null
                || zoneField.FieldType != typeof(Zone_Growing) || fertilizeZonesField == null || fertilizeZonesField.FieldType != typeof(List<Zone>))
            {
                Log.Error("[MPCompat - Dubs Bad Hygiene] row 460: fertilize zone toggle lambda or MapComponent_Hygiene.FertilizeZones not found, the toggle can desync");
                return;
            }
            fertilizeToggleZone = AccessTools.FieldRefAccess<object, Zone_Growing>(zoneField);
            MP.RegisterSyncMethod(typeof(BadHygiene), nameof(SyncedToggleFertilizeZone));
            MpCompat.harmony.Patch(toggle, prefix: new HarmonyMethod(typeof(BadHygiene), nameof(PreToggleFertilizeZone)));
            fertilizeTogglePatched = true;
            Log.Message("[MPCompat - Dubs Bad Hygiene] row 460: fertilize zone toggle synced");
        }

        internal static bool PreToggleFertilizeZone(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var zone = fertilizeToggleZone(__instance);
            if (zone == null) return true;
            SyncedToggleFertilizeZone(zone);
            return false;
        }

        internal static void SyncedToggleFertilizeZone(Zone_Growing zone)
        {
            var map = zone?.Map;
            if (map?.components == null) return;
            foreach (var comp in map.components)
            {
                if (comp == null || !hygieneComp.IsInstanceOfType(comp)) continue;
                var zones = (List<Zone>)fertilizeZonesField.GetValue(comp);
                if (zones == null) return;
                if (!zones.Remove(zone)) zones.Add(zone);
                return;
            }
        }

        private static void SyncRemovePlumbingDesignator(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
                sync.Write(removePlumbingRemovalModeField(designator));
            else
                removePlumbingRemovalModeField(designator) = sync.Read<ThingDef>();
        }

        private static void SyncFertilizerAreaDesignator(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
                sync.Write(placeFertilizerAddingField(designator));
            else
                placeFertilizerAddingField(designator) = sync.Read<bool>();
        }
    }
}
