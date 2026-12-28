using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Quick Stockpile Creation by Slofa</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1742151109"/>
    [MpCompatFor("longwater.smartstockpilecreation")]
    internal class SmartStockpileCreation
    {

        static Type designatorType;
        static FastInvokeHandler allowedThingsGetter;
        static AccessTools.FieldRef<object, SpecialThingFilterDef> specialThingFilterDefLabel;
        static AccessTools.FieldRef<object, StoragePriority> priorityLabel;
        static AccessTools.FieldRef<object, string> contentsLabel;

        static Type reallowGizmoType;
        static AccessTools.FieldRef<object, ThingDef> thingDefLabel;
        static AccessTools.FieldRef<object, Zone_Stockpile> zoneStockpileLabel;
        static AccessTools.FieldRef<object, ThingCategoryDef> categoryLabel;

        static Type disallowGizmoType;
        static AccessTools.FieldRef<object, Thing> thingLabel;

        private sealed class BulkBuildFilterData
        {
            public List<ThingDef> AllowedDefs;
            public StoragePriority Priority;
        }

        private static readonly ConditionalWeakTable<object, BulkBuildFilterData> bulkBuildFilters = new();
        private static Type bulkBuildType;
        private static ConstructorInfo bulkBuildCtor;
        private static FastInvokeHandler bulkBuildDragStartSetter;
        private static FastInvokeHandler bulkBuildDragStopSetter;
        private static FastInvokeHandler blueprintPostMakeHandlerSetter;

        public SmartStockpileCreation(ModContentPack mod) 
        {
            // Create Stockpile from Thing
            {
                designatorType = AccessTools.TypeByName("SmartStockpileCreation.RimObjs.SmartStockpile.SmartStockpileDesignator");
                
                allowedThingsGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(designatorType, "AllowedThingsDefs"));
                specialThingFilterDefLabel = AccessTools.FieldRefAccess<SpecialThingFilterDef>(designatorType, "_specialThingFilterDef");
                priorityLabel = AccessTools.FieldRefAccess<StoragePriority>(designatorType, "_priority");
                contentsLabel = AccessTools.FieldRefAccess<string>(designatorType, "_stockpileContentsLabel");

                MP.RegisterSyncWorker<Designator_ZoneAddStockpile>(SmartStockpileDesignatorWorker, designatorType);
            }

            // Reallow Thing in Stockpile
            {
                reallowGizmoType = AccessTools.TypeByName("SmartStockpileCreation.RimObjs.DisallowInStockpile.ReallowInStockpileGizmo");

                thingDefLabel = AccessTools.FieldRefAccess<ThingDef>(reallowGizmoType, "_thingDef");
                zoneStockpileLabel = AccessTools.FieldRefAccess<Zone_Stockpile>(reallowGizmoType, "_zoneStockpile");
                categoryLabel = AccessTools.FieldRefAccess<ThingCategoryDef>(reallowGizmoType, "_category");

                MP.RegisterSyncMethod(AccessTools.Method(reallowGizmoType, "ProcessInput")).SetContext(SyncContext.MapSelected);
                MP.RegisterSyncWorker<Command>(ReallowInStockpileGizmoWorker, reallowGizmoType);
            }

            // Disallow Thing in Stockpile
            {
                disallowGizmoType = AccessTools.TypeByName("SmartStockpileCreation.RimObjs.DisallowInStockpile.RemoveFromStockpileGizmo");

                thingLabel = AccessTools.FieldRefAccess<Thing>(disallowGizmoType, "_thing");

                MP.RegisterSyncMethod(AccessTools.Method(disallowGizmoType, "Process")).SetContext(SyncContext.MapSelected);
                MP.RegisterSyncWorker<Command>(RemoveFromStockpileGizmoWorker, disallowGizmoType);
            }

            // Smart Shelves / DesignatorBulkBuild (fixes MissingMethodException + preserves filter & priority on MP replay)
            {
                bulkBuildType = AccessTools.TypeByName("SmartStockpileCreation.RimObjs.DesignatorBulkBuild");
                var smartStorageGizmoType = AccessTools.TypeByName("SmartStockpileCreation.RimObjs.SmartShelves.SmartStorageBlueprintGizmo");
                var bpStoragePatchType = AccessTools.TypeByName("SmartStockpileCreation.Mod.Blueprint_Storage_Patch");
                if (bulkBuildType != null)
                {
                    bulkBuildCtor = AccessTools.DeclaredConstructor(bulkBuildType, new[] { typeof(BuildableDef) });
                    var dragStartSet = AccessTools.PropertySetter(bulkBuildType, "DragStart");
                    var dragStopSet = AccessTools.PropertySetter(bulkBuildType, "DragStop");
                    var postMakeSet = bpStoragePatchType == null ? null : AccessTools.PropertySetter(bpStoragePatchType, "PostPostMakeHandler");
                    if (dragStartSet != null) bulkBuildDragStartSetter = MethodInvoker.GetHandler(dragStartSet);
                    if (dragStopSet != null) bulkBuildDragStopSetter = MethodInvoker.GetHandler(dragStopSet);
                    if (postMakeSet != null) blueprintPostMakeHandlerSetter = MethodInvoker.GetHandler(postMakeSet);

                    if (bulkBuildCtor != null)
                    {
                        MP.RegisterSyncWorker<Designator_Build>(DesignatorBulkBuildWorker, bulkBuildType);
                        var createDesig = smartStorageGizmoType == null
                            ? null
                            : AccessTools.DeclaredMethod(smartStorageGizmoType, "CreateDesignator", new[] { typeof(IEnumerable<ThingDef>), typeof(StoragePriority) });
                        if (createDesig != null)
                        {
                            MpCompat.harmony.Patch(createDesig,
                                postfix: new HarmonyMethod(typeof(SmartStockpileCreation), nameof(PostCreateBulkDesignator)));
                        }
                        if (blueprintPostMakeHandlerSetter != null)
                        {
                            Track2SMF.RegisterReset(() =>
                            {
                                try { blueprintPostMakeHandlerSetter(null, new object[] { null }); }
                                catch { }
                            });
                        }
                        Log.Message("[MPCompat - SmartStockpileCreation] Registered DesignatorBulkBuild SyncWorker + filter/priority capture.");
                    }
                }
            }
        }

        void SmartStockpileDesignatorWorker(SyncWorker sync, ref Designator_ZoneAddStockpile obj) {
            if (sync.isWriting) {
                sync.Write(new List<ThingDef>((IEnumerable<ThingDef>) allowedThingsGetter.Invoke(obj)));
                sync.Write(specialThingFilterDefLabel(obj));
                sync.Write(priorityLabel(obj));
                sync.Write(contentsLabel(obj));
            } else {
                var allowedThings = sync.Read<List<ThingDef>>();
                var specialThingFilterDef = sync.Read<SpecialThingFilterDef>();
                var priority = sync.Read<StoragePriority>();
                var label = sync.Read<string>();
                obj = (Designator_ZoneAddStockpile) Activator.CreateInstance(designatorType, allowedThings, specialThingFilterDef, priority, label);
            }
        }

        void ReallowInStockpileGizmoWorker(SyncWorker sync, ref Command obj) {
            if (sync.isWriting) {
                sync.Write(thingDefLabel(obj));
                sync.Write(zoneStockpileLabel(obj));
                sync.Write(categoryLabel(obj));
            } else {
                obj = (Command)FormatterServices.GetUninitializedObject(reallowGizmoType);
                thingDefLabel(obj) = sync.Read<ThingDef>();
                zoneStockpileLabel(obj) = sync.Read<Zone_Stockpile>();
                categoryLabel(obj) = sync.Read<ThingCategoryDef>();
            }
        }

        void RemoveFromStockpileGizmoWorker(SyncWorker sync, ref Command obj) {
            if (sync.isWriting) {
                sync.Write(thingLabel(obj));
            } else {
                obj = (Command)FormatterServices.GetUninitializedObject(disallowGizmoType);
                thingLabel(obj) = sync.Read<Thing>();
            }
        }

        private static void PostCreateBulkDesignator(Designator_Build __result, IEnumerable<ThingDef> itemDefs, StoragePriority priority)
        {
            if (__result == null)
                return;

            var list = new List<ThingDef>();
            if (itemDefs != null)
            {
                var seen = new HashSet<ThingDef>();
                foreach (var td in itemDefs)
                {
                    if (td != null && seen.Add(td))
                        list.Add(td);
                }
            }
            bulkBuildFilters.AddOrUpdate(__result, new BulkBuildFilterData
            {
                AllowedDefs = list,
                Priority = priority,
            });
        }

        private static void DesignatorBulkBuildWorker(SyncWorker sync, ref Designator_Build obj)
        {
            if (sync.isWriting)
            {
                var entDef = obj.PlacingDef;
                sync.Write(entDef);
                if (entDef != null && entDef.MadeFromStuff)
                    sync.Write(obj.stuffDef);
                sync.Write(obj.placingRot);
                bool hasFilter = bulkBuildFilters.TryGetValue(obj, out var data) && data != null;
                sync.Write(hasFilter);
                if (hasFilter)
                {
                    sync.Write(data.AllowedDefs ?? new List<ThingDef>());
                    sync.Write(data.Priority);
                }
            }
            else
            {
                var entDef = sync.Read<BuildableDef>();
                ThingDef stuffDef = entDef != null && entDef.MadeFromStuff ? sync.Read<ThingDef>() : null;
                var placingRot = sync.Read<Rot4>();
                bool hasFilter = sync.Read<bool>();
                List<ThingDef> allowedDefs = null;
                StoragePriority priority = StoragePriority.Normal;
                if (hasFilter)
                {
                    allowedDefs = sync.Read<List<ThingDef>>();
                    priority = sync.Read<StoragePriority>();
                }

                obj = (Designator_Build)bulkBuildCtor.Invoke(new object[] { entDef });
                obj.placingRot = placingRot;
                if (entDef != null && entDef.MadeFromStuff)
                    obj.stuffDef = stuffDef;

                if (hasFilter && bulkBuildDragStartSetter != null && bulkBuildDragStopSetter != null && blueprintPostMakeHandlerSetter != null)
                {
                    var capturedDefs = allowedDefs;
                    var capturedPriority = priority;
                    Action dragStart = () =>
                    {
                        Action<Blueprint_Storage> handler = storage =>
                        {
                            if (storage?.settings?.filter == null)
                                return;
                            storage.settings.filter.SetDisallowAll();
                            if (capturedDefs != null)
                            {
                                for (int i = 0; i < capturedDefs.Count; i++)
                                {
                                    var td = capturedDefs[i];
                                    if (td != null)
                                        storage.settings.filter.SetAllow(td, allow: true);
                                }
                            }
                            storage.settings.Priority = capturedPriority;
                        };
                        blueprintPostMakeHandlerSetter(null, handler);
                    };
                    Action dragStop = () => blueprintPostMakeHandlerSetter(null, new object[] { null });
                    bulkBuildDragStartSetter(obj, dragStart);
                    bulkBuildDragStopSetter(obj, dragStop);
                }
            }
        }
    }
}