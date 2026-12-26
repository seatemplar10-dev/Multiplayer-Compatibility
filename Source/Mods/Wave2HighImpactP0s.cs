using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Shared helpers for Wave 2 high-impact P0 MP determinism fixes (FIELD1r).
    /// Every behavioral patch is a strict no-op in single-player, null-safe at startup,
    /// and uses only natively MP-serializable parameter types in synced methods.
    /// </summary>
    internal static class Wave2Helpers
    {
        internal const string Tag = "[MPCompat - Wave2] ";

        private static bool localIdsLookedUp;
        private static FieldInfo useLocalIdsOverrideField;
        private static bool wholeMapChangedGuarded;

        private static FieldInfo GetUseLocalIdsOverrideField()
        {
            if (!localIdsLookedUp)
            {
                localIdsLookedUp = true;
                var t = AccessTools.TypeByName("Multiplayer.Client.Patches.UniqueIdsPatch");
                useLocalIdsOverrideField = t == null ? null : AccessTools.Field(t, "useLocalIdsOverride");
            }
            return useLocalIdsOverrideField;
        }

        internal struct RandAndIdState
        {
            public bool Active;
            public bool HasLocalIdsField;
            public bool PrevLocalIdsOverride;
        }

        /// <summary>
        /// Isolates UI/render-time ThingMaker/PawnGenerator calls in MP by pushing Rand state
        /// AND setting MP17's UniqueIdsPatch.useLocalIdsOverride = true (so generated dummy things
        /// always receive negative local IDs even if MP.InInterface is false — never colliding with
        /// real positive thingIDNumbers).
        /// </summary>
        internal static void EnterIsolatedUiSim(out RandAndIdState state)
        {
            if (!MP.IsInMultiplayer)
            {
                state = default;
                return;
            }
            var f = GetUseLocalIdsOverrideField();
            bool prev = false;
            if (f != null)
            {
                prev = (bool)f.GetValue(null);
                f.SetValue(null, true);
            }
            state = new RandAndIdState
            {
                Active = true,
                HasLocalIdsField = f != null,
                PrevLocalIdsOverride = prev
            };
            Rand.PushState();
        }

        internal static void ExitIsolatedUiSim(RandAndIdState state)
        {
            if (!state.Active) return;
            try
            {
                if (state.HasLocalIdsField)
                    useLocalIdsOverrideField?.SetValue(null, state.PrevLocalIdsOverride);
            }
            finally
            {
                Rand.PopState();
            }
        }

        /// <summary>
        /// MapDrawer.WholeMapChanged dereferences sections[,] without a null check, throwing NRE
        /// if CCC or GlitterNet flushes a newly generated map before ExecuteWhenFinished initializes sections.
        /// Safe to skip when sections == null because RegenerateEverythingNow() rebuilds all sections once created.
        /// </summary>
        internal static void EnsureWholeMapChangedGuard()
        {
            if (wholeMapChangedGuarded) return;
            wholeMapChangedGuarded = true;
            try
            {
                var m = AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.WholeMapChanged), new[] { typeof(ulong) });
                if (m != null)
                    MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(Wave2Helpers), nameof(PreWholeMapChanged)) { priority = Priority.First });
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "MapDrawer.WholeMapChanged guard failed: " + ex.Message);
            }
        }

        private static bool PreWholeMapChanged(MapDrawer __instance)
        {
            if ((Wave2CccAirFlow.InTickRebuild || Wave2GlitterNet.InTickRebuild) && __instance?.sections == null)
                return false;
            return true;
        }
    }

    // 1. cyanobot.toddlers: ToddlerPlayUtility.GetLoneliness lazily calls pawn.health.AddHediff(ToddlerLonely) from Need.GetTipString (OnGUI).
    [MpCompatFor("cyanobot.toddlers")]
    public class Wave2Toddlers
    {
        private static FieldInfo lonelyDefField;

        public Wave2Toddlers(ModContentPack mod)
        {
            try
            {
                var utilT = AccessTools.TypeByName("Toddlers.ToddlerPlayUtility");
                var defOfT = AccessTools.TypeByName("Toddlers.Toddlers_DefOf");
                lonelyDefField = defOfT == null ? null : AccessTools.Field(defOfT, "ToddlerLonely");
                var m = utilT == null ? null : AccessTools.DeclaredMethod(utilT, "GetLoneliness", new[] { typeof(Pawn) });
                if (m == null || lonelyDefField == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "Toddlers: GetLoneliness or ToddlerLonely not found, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(Wave2Toddlers), nameof(PreGetLoneliness)) { priority = Priority.First });
                Log.Message(Wave2Helpers.Tag + "Toddlers: guarded GetLoneliness against UI AddHediff.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "Toddlers patch failed: " + ex);
            }
        }

        private static bool PreGetLoneliness(Pawn pawn, ref float __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var def = lonelyDefField?.GetValue(null) as HediffDef;
            var hediff = (pawn?.health?.hediffSet != null && def != null)
                ? pawn.health.hediffSet.GetFirstHediffOfDef(def, false)
                : null;
            __result = hediff?.Severity ?? 0f;
            return false;
        }
    }

    // 2. ancot.milirarace: CompGenerator_SunLightFuel.LabelCapWithTotalCount calls ThingMaker.MakeThing 60x/sec in CompInspectStringExtra.
    [MpCompatFor("ancot.milirarace")]
    public class Wave2MiliraSunLightFuel
    {
        private static PropertyInfo propsProp;
        private static FieldInfo productField;
        private static PropertyInfo productPerGenProp;

        public Wave2MiliraSunLightFuel(ModContentPack mod)
        {
            try
            {
                var compT = AccessTools.TypeByName("Milira.CompGenerator_SunLightFuel");
                var propsT = AccessTools.TypeByName("Milira.CompProperties_Generator_SunLightFuel");
                propsProp = compT == null ? null : AccessTools.Property(compT, "Props");
                productPerGenProp = compT == null ? null : AccessTools.Property(compT, "ProductPerGen");
                productField = propsT == null ? null : AccessTools.Field(propsT, "product");
                var getter = compT == null ? null : AccessTools.DeclaredPropertyGetter(compT, "LabelCapWithTotalCount");
                if (getter == null || propsProp == null || productField == null || productPerGenProp == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "Milira: CompGenerator_SunLightFuel targets missing, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(getter, prefix: new HarmonyMethod(typeof(Wave2MiliraSunLightFuel), nameof(PreLabelCap)) { priority = Priority.First });
                Log.Message(Wave2Helpers.Tag + "Milira: bypassed ThingMaker.MakeThing in CompGenerator_SunLightFuel.LabelCapWithTotalCount.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "Milira patch failed: " + ex);
            }
        }

        private static bool PreLabelCap(ThingComp __instance, ref string __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (__instance?.parent == null)
            {
                __result = null;
                return false;
            }
            var props = propsProp.GetValue(__instance);
            var product = props == null ? null : productField.GetValue(props) as ThingDef;
            if (product == null)
            {
                __result = null;
                return false;
            }
            int perGen = Convert.ToInt32(productPerGenProp.GetValue(__instance));
            __result = product.LabelCap + " x" + GenString.ToStringCached(perGen);
            return false;
        }
    }

    // 3. oskarpotocki.vfe.medieval2: JobDriver_PlayArchery.DrawEquipment lazily calls ThingMaker.MakeThing(Bow_Great) on render.
    [MpCompatFor("oskarpotocki.vfe.medieval2")]
    public class Wave2VfeMedieval2Archery
    {
        private static FieldInfo bowField;

        public Wave2VfeMedieval2Archery(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VFEMedieval.JobDriver_PlayArchery");
                bowField = t == null ? null : AccessTools.DeclaredField(t, "bow");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "DrawEquipment");
                if (m == null || bowField == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "VFEMedieval2: JobDriver_PlayArchery.DrawEquipment not found, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(
                    m,
                    prefix: new HarmonyMethod(typeof(Wave2VfeMedieval2Archery), nameof(PreDraw)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(Wave2VfeMedieval2Archery), nameof(FinDraw)));
                Log.Message(Wave2Helpers.Tag + "VFEMedieval2: isolated lazy MakeThing in JobDriver_PlayArchery.DrawEquipment.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "VFEMedieval2 patch failed: " + ex);
            }
        }

        private static void PreDraw(object __instance, out Wave2Helpers.RandAndIdState __state)
        {
            if (MP.IsInMultiplayer && __instance != null && bowField.GetValue(__instance) == null)
                Wave2Helpers.EnterIsolatedUiSim(out __state);
            else
                __state = default;
        }

        private static void FinDraw(Wave2Helpers.RandAndIdState __state)
        {
            Wave2Helpers.ExitIsolatedUiSim(__state);
        }
    }

    // 4. pb3n.simpleleadership: Utils.GetDoctrines & HasDoctrine lazily generate doctrines with Rand during OnGUI tab/letter hover.
    [MpCompatFor("pb3n.simpleleadership")]
    public class Wave2SimpleLeadership
    {
        private static PropertyInfo trackerInstProp;
        private static FieldInfo trackerInstField;
        private static MethodInfo getDataMethod;
        private static FieldInfo doctrinesGeneratedField;
        private static FieldInfo doctrinesListField;
        private static FieldInfo doctrineDefField;
        private static MethodInfo startInvestigationMethod;
        private static MethodInfo cancelInvestigationMethod;
        private static MethodInfo completeInvestigationMethod;
        private static Type listFactionDoctrineType;

        public Wave2SimpleLeadership(ModContentPack mod)
        {
            try
            {
                var utilsT = AccessTools.TypeByName("SimpleLeadership.Utils");
                var trackerT = AccessTools.TypeByName("SimpleLeadership.WorldComponent_LeaderTracker");
                var dataT = AccessTools.TypeByName("SimpleLeadership.FactionLeadershipData");
                var docT = AccessTools.TypeByName("SimpleLeadership.FactionDoctrine");
                if (utilsT == null || trackerT == null || dataT == null || docT == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "SimpleLeadership: types missing, skipped.");
                    return;
                }

                trackerInstProp = AccessTools.Property(trackerT, "Instance");
                trackerInstField = AccessTools.Field(trackerT, "Instance");
                getDataMethod = AccessTools.DeclaredMethod(trackerT, "GetLeadershipDataFor", new[] { typeof(Faction) });
                doctrinesGeneratedField = AccessTools.Field(dataT, "doctrinesGenerated");
                doctrinesListField = AccessTools.Field(dataT, "doctrines");
                doctrineDefField = AccessTools.Field(docT, "def");
                listFactionDoctrineType = typeof(List<>).MakeGenericType(docT);

                int patched = 0;
                var getDocs = AccessTools.DeclaredMethod(utilsT, "GetDoctrines", new[] { typeof(Faction) });
                if (getDocs != null)
                {
                    MpCompat.harmony.Patch(getDocs, prefix: new HarmonyMethod(typeof(Wave2SimpleLeadership), nameof(PreGetDoctrines)) { priority = Priority.First });
                    patched++;
                }
                var hasDoc = AccessTools.DeclaredMethod(utilsT, "HasDoctrine");
                if (hasDoc != null)
                {
                    MpCompat.harmony.Patch(hasDoc, prefix: new HarmonyMethod(typeof(Wave2SimpleLeadership), nameof(PreHasDoctrine)) { priority = Priority.First });
                    patched++;
                }

                // Council (10 Dec): WITab_FactionLeadership & Settlement_GetGizmos_Patch call Start/Cancel/CompleteInvestigation
                // directly from UI without syncing WorldComponent_LeaderTracker state.
                int invPatched = 0;
                startInvestigationMethod = AccessTools.DeclaredMethod(trackerT, "StartInvestigation", new[] { typeof(Faction), docT });
                cancelInvestigationMethod = AccessTools.DeclaredMethod(trackerT, "CancelInvestigation", Type.EmptyTypes);
                completeInvestigationMethod = AccessTools.DeclaredMethod(trackerT, "CompleteInvestigation", Type.EmptyTypes);

                if (startInvestigationMethod != null && doctrinesListField != null && doctrineDefField != null)
                {
                    MP.RegisterSyncMethod(typeof(Wave2SimpleLeadership), nameof(SyncStartInvestigation));
                    MpCompat.harmony.Patch(startInvestigationMethod, prefix: new HarmonyMethod(typeof(Wave2SimpleLeadership), nameof(PreStartInvestigation)) { priority = Priority.First });
                    invPatched++;
                }
                if (cancelInvestigationMethod != null)
                {
                    MP.RegisterSyncMethod(typeof(Wave2SimpleLeadership), nameof(SyncCancelInvestigation));
                    MpCompat.harmony.Patch(cancelInvestigationMethod, prefix: new HarmonyMethod(typeof(Wave2SimpleLeadership), nameof(PreCancelInvestigation)) { priority = Priority.First });
                    invPatched++;
                }
                if (completeInvestigationMethod != null)
                {
                    MP.RegisterSyncMethod(typeof(Wave2SimpleLeadership), nameof(SyncCompleteInvestigation)).SetDebugOnly();
                    MpCompat.harmony.Patch(completeInvestigationMethod, prefix: new HarmonyMethod(typeof(Wave2SimpleLeadership), nameof(PreCompleteInvestigation)) { priority = Priority.First });
                    invPatched++;
                }

                Log.Message($"{Wave2Helpers.Tag}SimpleLeadership: guarded {patched}/2 UI lazy doctrine sites + synced {invPatched}/3 investigation actions.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "SimpleLeadership patch failed: " + ex);
            }
        }

        private static object GetTrackerInstance()
            => trackerInstProp != null ? trackerInstProp.GetValue(null) : trackerInstField?.GetValue(null);

        private static bool PreStartInvestigation(Faction faction, object doctrine)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface || faction == null || doctrine == null)
                return true;
            var def = doctrineDefField?.GetValue(doctrine) as Def;
            if (def == null || string.IsNullOrEmpty(def.defName))
                return true;
            SyncStartInvestigation(faction, def.defName);
            return false;
        }

        private static void SyncStartInvestigation(Faction faction, string doctrineDefName)
        {
            if (faction == null || string.IsNullOrEmpty(doctrineDefName)) return;
            var inst = GetTrackerInstance();
            if (inst == null || getDataMethod == null || doctrinesListField == null || doctrineDefField == null) return;
            var data = getDataMethod.Invoke(inst, new object[] { faction });
            var list = data == null ? null : doctrinesListField.GetValue(data) as IEnumerable;
            if (list == null) return;
            foreach (var doc in list)
            {
                var def = doc == null ? null : doctrineDefField.GetValue(doc) as Def;
                if (def != null && def.defName == doctrineDefName)
                {
                    startInvestigationMethod?.Invoke(inst, new object[] { faction, doc });
                    return;
                }
            }
        }

        private static bool PreCancelInvestigation()
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface)
                return true;
            SyncCancelInvestigation();
            return false;
        }

        private static void SyncCancelInvestigation()
        {
            var inst = GetTrackerInstance();
            if (inst != null)
                cancelInvestigationMethod?.Invoke(inst, null);
        }

        private static bool PreCompleteInvestigation()
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface)
                return true;
            SyncCompleteInvestigation();
            return false;
        }

        private static void SyncCompleteInvestigation()
        {
            var inst = GetTrackerInstance();
            if (inst != null)
                completeInvestigationMethod?.Invoke(inst, null);
        }

        private static bool NeedsLazyGeneration(Faction faction)
        {
            if (faction == null || getDataMethod == null || doctrinesGeneratedField == null)
                return false;
            object inst = trackerInstProp != null ? trackerInstProp.GetValue(null) : trackerInstField?.GetValue(null);
            if (inst == null) return false;
            object data = getDataMethod.Invoke(inst, new object[] { faction });
            if (data == null) return false;
            return !(bool)doctrinesGeneratedField.GetValue(data);
        }

        private static bool PreGetDoctrines(Faction faction, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (!NeedsLazyGeneration(faction))
                return true;
            __result = Activator.CreateInstance(listFactionDoctrineType);
            return false;
        }

        private static bool PreHasDoctrine(Faction faction, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (!NeedsLazyGeneration(faction))
                return true;
            __result = false;
            return false;
        }
    }

    // 5. oskarpotocki.vfe.empire: WorldComponent_Vassals.GetTitheInfo mutates titheInfo + rolls Rand in UI; DoDay iterates unsorted dict;
    //    RoyaltyTabWorker_Vassals UI clicks (Vassalize, Deliver setting, ReleaseAllVassalsOf) are unsynced.
    [MpCompatFor("oskarpotocki.vfe.empire")]
    public class Wave2VfeEmpireVassals
    {
        private static FieldInfo wcInstanceField;
        private static MethodInfo getTitheInfoMethod;
        private static FieldInfo titheDictField;
        private static FieldInfo titheLordField;
        private static FieldInfo titheDaysField;
        private static FieldInfo titheSettingField;
        private static FieldInfo titheTypeField;
        private static FieldInfo titheSettlementField;
        private static Type titheSettingType;
        private static object settingSpecialVal;
        private static object settingEveryWeekVal;
        private static PropertyInfo titheTypeWorkerProp;
        private static FieldInfo titheTypeWorkerField;
        private static MethodInfo isDisabledMethod;
        private static MethodInfo isSpecialMethod;
        private static MethodInfo deliveryDaysMethod;
        private static MethodInfo deliverMethod;
        private static MethodInfo removeDestroyedSettlementsMethod;

        // Stable per-settlement UI preview cache (cleared on load/reset) so CheckSearch's HashSet<TitheInfo> highlight
        // preserves reference identity across OnGUI frames without mutating WorldComponent_Vassals.titheInfo.
        private static readonly Dictionary<int, object> uiPreviewCache = new Dictionary<int, object>();

        private struct TitheGuardState
        {
            public bool PushedRand;
            public bool RemoveFromDictOnExit;
            public IDictionary Dict;
            public Settlement Settlement;
        }

        public Wave2VfeEmpireVassals(ModContentPack mod)
        {
            try
            {
                var wcT = AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals");
                var infoT = AccessTools.TypeByName("VFEEmpire.TitheInfo");
                var typeDefT = AccessTools.TypeByName("VFEEmpire.TitheTypeDef");
                var workerT = AccessTools.TypeByName("VFEEmpire.TitheWorker");
                var tabT = AccessTools.TypeByName("VFEEmpire.RoyaltyTabWorker_Vassals");
                if (wcT == null || infoT == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "VFEEmpire: WorldComponent_Vassals/TitheInfo not found, skipped.");
                    return;
                }

                wcInstanceField = AccessTools.Field(wcT, "Instance");
                titheDictField = AccessTools.DeclaredField(wcT, "titheInfo");
                getTitheInfoMethod = AccessTools.DeclaredMethod(wcT, "GetTitheInfo", new[] { typeof(Settlement) });
                titheLordField = AccessTools.Field(infoT, "Lord");
                titheDaysField = AccessTools.Field(infoT, "DaysSinceDelivery");
                titheSettingField = AccessTools.Field(infoT, "Setting");
                titheTypeField = AccessTools.Field(infoT, "Type");
                titheSettlementField = AccessTools.Field(infoT, "Settlement");
                titheSettingType = titheSettingField?.FieldType;
                if (titheSettingType != null && titheSettingType.IsEnum)
                {
                    settingSpecialVal = Enum.Parse(titheSettingType, "Special");
                    settingEveryWeekVal = Enum.Parse(titheSettingType, "EveryWeek");
                }
                titheTypeWorkerProp = typeDefT == null ? null : AccessTools.Property(typeDefT, "Worker");
                titheTypeWorkerField = typeDefT == null ? null : AccessTools.Field(typeDefT, "workerInt");
                deliverMethod = workerT == null ? null : AccessTools.Method(workerT, "Deliver", new[] { infoT });

                // Resolve TitheSetting extension methods with EXACT parameter-type filtering.
                var asm = wcT.Assembly;
                if (titheSettingType != null)
                {
                    foreach (var t in asm.GetTypes())
                    {
                        if (!t.IsAbstract || !t.IsSealed) continue;
                        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                        {
                            var ps = m.GetParameters();
                            if (isDisabledMethod == null && m.Name == "IsDisabled" && ps.Length == 1 && ps[0].ParameterType == titheSettingType)
                                isDisabledMethod = m;
                            else if (isSpecialMethod == null && m.Name == "IsSpecial" && ps.Length == 1 && ps[0].ParameterType == titheSettingType)
                                isSpecialMethod = m;
                            else if (deliveryDaysMethod == null && m.Name == "DeliveryDays" && ps.Length == 2
                                && ps[0].ParameterType == titheSettingType && ps[1].ParameterType == infoT)
                                deliveryDaysMethod = m;
                        }
                    }
                }

                int patched = 0;
                if (getTitheInfoMethod != null && titheDictField != null)
                {
                    MpCompat.harmony.Patch(
                        getTitheInfoMethod,
                        prefix: new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(PreGetTitheInfo)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(FinGetTitheInfo)));
                    Track2SMF.RegisterReset(() => uiPreviewCache.Clear());
                    patched++;
                }

                // Optional (null before the 10 Dec 2026 VFEEmpire): DoDay's new first step, WorldComponent_Vassals.cs:112.
                // ExposeData also calls RemoveDestroyedSettlements() during Saving (WorldComponent_Vassals.cs:81-84), which
                // mutates live titheInfo on the saving PC only (non-reload manual save / autosave). Skip live mutation during
                // Saving and save a filtered shallow copy of titheInfo instead.
                removeDestroyedSettlementsMethod = AccessTools.DeclaredMethod(wcT, "RemoveDestroyedSettlements", Type.EmptyTypes);
                if (removeDestroyedSettlementsMethod != null)
                {
                    MpCompat.harmony.Patch(removeDestroyedSettlementsMethod,
                        prefix: new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(PreRemoveDestroyedSettlements)) { priority = Priority.First });
                    var exposeM = AccessTools.DeclaredMethod(wcT, "ExposeData", Type.EmptyTypes);
                    if (exposeM != null && titheDictField != null && titheSettlementField != null)
                    {
                        MpCompat.harmony.Patch(exposeM,
                            prefix: new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(PreVassalsExposeData)) { priority = Priority.First },
                            finalizer: new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(FinVassalsExposeData)));
                    }
                }

                var doDayM = AccessTools.DeclaredMethod(wcT, "DoDay");
                if (doDayM != null && titheDictField != null && titheLordField != null && titheDaysField != null
                    && titheSettingField != null && titheTypeField != null && (titheTypeWorkerProp != null || titheTypeWorkerField != null)
                    && isDisabledMethod != null && deliveryDaysMethod != null && deliverMethod != null)
                {
                    MpCompat.harmony.Patch(doDayM, prefix: new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(PreDoDay)) { priority = Priority.First });
                    patched++;
                }

                // Sync Vassals UI mutations so clicking Vassalize / Deliver persists in real titheInfo on all peers.
                // ReleaseAllVassalsOf is registered once, by Source_Referenced\VanillaFactionsEmpire.cs (a second
                // registration here made that one fail with "Method is already registered as a SyncMethod").
                MP.RegisterSyncMethod(typeof(Wave2VfeEmpireVassals), nameof(SyncVassalize));
                MP.RegisterSyncMethod(typeof(Wave2VfeEmpireVassals), nameof(SyncSetTitheSetting));

                if (tabT != null && titheLordField != null && titheSettingField != null && titheSettlementField != null)
                {
                    var doPotM = AccessTools.DeclaredMethod(tabT, "DoPotentialVassal");
                    if (doPotM != null)
                    {
                        MpCompat.harmony.Patch(doPotM, transpiler: new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(TranspileDoPotentialVassal)));
                        patched++;
                    }

                    int settingClosures = 0;
                    var settingTr = new HarmonyMethod(typeof(Wave2VfeEmpireVassals), nameof(TranspileDoVassalSettingLambda));
                    foreach (var nt in tabT.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        foreach (var nm in nt.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (nm.IsAbstract) continue;
                            bool writesSetting = false;
                            foreach (var ins in PatchProcessor.GetOriginalInstructions(nm))
                            {
                                if (ins.StoresField(titheSettingField)) { writesSetting = true; break; }
                            }
                            if (writesSetting)
                            {
                                MpCompat.harmony.Patch(nm, transpiler: settingTr);
                                settingClosures++;
                            }
                        }
                    }
                    if (settingClosures > 0) patched++;
                    else Log.Warning(Wave2Helpers.Tag + "VFEEmpire: 0 DoVassal Setting closures found to sync.");
                }

                Log.Message($"{Wave2Helpers.Tag}VFEEmpire: patched {patched}/4 WorldComponent_Vassals & RoyaltyTabWorker_Vassals sites.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "VFEEmpire patch failed: " + ex);
            }
        }

        private static bool PreGetTitheInfo(object __instance, Settlement settlement, ref object __result, out TitheGuardState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null || settlement == null)
                return true;

            var dict = titheDictField.GetValue(__instance) as IDictionary;
            if (dict == null || dict.Contains(settlement))
                return true;

            if (MP.InInterface && uiPreviewCache.TryGetValue(settlement.ID, out var cached))
            {
                __result = cached;
                return false;
            }

            // Deterministically seed by settlement.ID for BOTH UI preview and sim creation so preview matches real creation.
            Rand.PushState(Gen.HashCombineInt(settlement.ID, 0x56464545));
            __state = new TitheGuardState
            {
                PushedRand = true,
                RemoveFromDictOnExit = MP.InInterface,
                Dict = dict,
                Settlement = settlement
            };
            return true;
        }

        private static void FinGetTitheInfo(object __result, TitheGuardState __state)
        {
            if (!__state.PushedRand) return;
            try
            {
                if (__state.Settlement != null)
                {
                    if (__state.RemoveFromDictOnExit)
                    {
                        __state.Dict?.Remove(__state.Settlement);
                        if (__result != null)
                            uiPreviewCache[__state.Settlement.ID] = __result;
                    }
                    else
                    {
                        uiPreviewCache.Remove(__state.Settlement.ID);
                    }
                }
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDoPotentialVassal(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var handlerM = AccessTools.Method(typeof(Wave2VfeEmpireVassals), nameof(HandleVassalizeClick));

            // Find the single `stfld TitheInfo::Lord` inside `if (Widgets.ButtonText("VFEE.Vassalize")) { ... }`
            int lordIdx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].StoresField(titheLordField)) { lordIdx = i; break; }
            }
            if (lordIdx < 2)
            {
                Log.Warning(Wave2Helpers.Tag + "VFEEmpire: TitheInfo.Lord store not found in DoPotentialVassal, skipped.");
                return list;
            }

            // Walk backward to the `brfalse(.s)` gating the ButtonText block
            int brFalseIdx = -1;
            Label afterIfLabel = default;
            for (int i = lordIdx - 1; i >= Math.Max(0, lordIdx - 8); i--)
            {
                if ((list[i].opcode == OpCodes.Brfalse || list[i].opcode == OpCodes.Brfalse_S) && list[i].operand is Label lbl)
                {
                    brFalseIdx = i;
                    afterIfLabel = lbl;
                    break;
                }
            }
            if (brFalseIdx < 0)
            {
                Log.Warning(Wave2Helpers.Tag + "VFEEmpire: brfalse before TitheInfo.Lord store not found in DoPotentialVassal, skipped.");
                return list;
            }

            int afterIdx = -1;
            for (int i = lordIdx + 1; i < list.Count; i++)
            {
                if (list[i].labels.Contains(afterIfLabel)) { afterIdx = i; break; }
            }
            if (afterIdx <= lordIdx)
            {
                Log.Warning(Wave2Helpers.Tag + "VFEEmpire: afterIfLabel not found in DoPotentialVassal, skipped.");
                return list;
            }

            // Replace `if (ButtonText)` body (brFalseIdx+1 .. afterIdx-1) with HandleVassalizeClick(vassal [arg2], pawn [arg3]).
            var output = new List<CodeInstruction>(list.Count);
            for (int i = 0; i <= brFalseIdx; i++)
                output.Add(list[i]);

            output.Add(new CodeInstruction(OpCodes.Ldarg_2));
            output.Add(new CodeInstruction(OpCodes.Ldarg_3));
            output.Add(new CodeInstruction(OpCodes.Call, handlerM));

            for (int i = afterIdx; i < list.Count; i++)
                output.Add(list[i]);

            return output;
        }

        private static void HandleVassalizeClick(object vassal, Pawn pawn)
        {
            if (vassal == null || pawn == null) return;
            var settlement = titheSettlementField?.GetValue(vassal) as Settlement;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                if (settlement != null)
                    SyncVassalize(settlement, pawn);
                return;
            }
            ApplyVassalize(vassal, pawn);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVassalize(Settlement settlement, Pawn pawn)
        {
            if (settlement == null || pawn == null || wcInstanceField == null || getTitheInfoMethod == null)
                return;
            var wc = wcInstanceField.GetValue(null);
            if (wc == null) return;
            var realVassal = getTitheInfoMethod.Invoke(wc, new object[] { settlement });
            if (realVassal != null)
                ApplyVassalize(realVassal, pawn);
        }

        private static void ApplyVassalize(object vassal, Pawn pawn)
        {
            titheLordField.SetValue(vassal, pawn);
            titheDaysField.SetValue(vassal, 0);
            object curSetting = titheSettingField.GetValue(vassal);
            bool special = isSpecialMethod != null && (bool)isSpecialMethod.Invoke(null, new[] { curSetting });
            titheSettingField.SetValue(vassal, special ? settingSpecialVal : settingEveryWeekVal);
        }

        private static IEnumerable<CodeInstruction> TranspileDoVassalSettingLambda(IEnumerable<CodeInstruction> instructions)
        {
            var helperM = AccessTools.Method(typeof(Wave2VfeEmpireVassals), nameof(InterceptSetTitheSetting));
            foreach (var ci in instructions)
            {
                if (ci.StoresField(titheSettingField))
                {
                    // Stack holds (TitheInfo vassal, int32 TitheSetting). Call InterceptSetTitheSetting(object, int).
                    yield return new CodeInstruction(OpCodes.Call, helperM).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                }
                else
                {
                    yield return ci;
                }
            }
        }

        private static void InterceptSetTitheSetting(object vassal, int settingInt)
        {
            if (vassal == null || titheSettingType == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var settlement = titheSettlementField?.GetValue(vassal) as Settlement;
                if (settlement != null)
                    SyncSetTitheSetting(settlement, settingInt);
                return;
            }
            titheSettingField.SetValue(vassal, Enum.ToObject(titheSettingType, settingInt));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetTitheSetting(Settlement settlement, int settingInt)
        {
            if (settlement == null || wcInstanceField == null || getTitheInfoMethod == null || titheSettingType == null)
                return;
            var wc = wcInstanceField.GetValue(null);
            if (wc == null) return;
            var realVassal = getTitheInfoMethod.Invoke(wc, new object[] { settlement });
            if (realVassal != null)
                titheSettingField.SetValue(realVassal, Enum.ToObject(titheSettingType, settingInt));
        }

        private static bool PreRemoveDestroyedSettlements()
            => !(MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving);

        private static void PreVassalsExposeData(object __instance, out object __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || titheDictField == null)
                return;
            var orig = titheDictField.GetValue(__instance) as IDictionary;
            if (orig == null || orig.Count == 0)
                return;

            // Only allocate a filtered copy if at least one entry is destroyed/invalid.
            bool hasInvalid = false;
            foreach (DictionaryEntry de in orig)
            {
                var key = de.Key as Settlement;
                var valSettlement = de.Value == null ? null : titheSettlementField.GetValue(de.Value) as Settlement;
                if (key == null || key.Destroyed || valSettlement == null || valSettlement.Destroyed)
                {
                    hasInvalid = true;
                    break;
                }
            }
            if (!hasInvalid)
                return;

            var filtered = Activator.CreateInstance(orig.GetType()) as IDictionary;
            if (filtered == null)
                return;
            foreach (DictionaryEntry de in orig)
            {
                var key = de.Key as Settlement;
                var valSettlement = de.Value == null ? null : titheSettlementField.GetValue(de.Value) as Settlement;
                if (key != null && !key.Destroyed && valSettlement != null && !valSettlement.Destroyed)
                    filtered.Add(de.Key, de.Value);
            }
            __state = orig;
            titheDictField.SetValue(__instance, filtered);
        }

        private static void FinVassalsExposeData(object __instance, object __state)
        {
            if (__state != null && __instance != null && titheDictField != null)
                titheDictField.SetValue(__instance, __state);
        }

        private static bool PreDoDay(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;

            // This prefix replaces DoDay, so the 10 Dec 2026 first step (drop tithe entries of destroyed settlements)
            // is run here, before the entries are sorted and iterated.
            removeDestroyedSettlementsMethod?.Invoke(__instance, null);

            var dict = titheDictField.GetValue(__instance) as IDictionary;
            if (dict == null || dict.Count == 0)
                return false;

            var ordered = new List<KeyValuePair<int, object>>(dict.Count);
            foreach (DictionaryEntry de in dict)
            {
                var s = de.Key as Settlement;
                int keyId = s != null ? s.ID : int.MaxValue;
                if (de.Value != null)
                    ordered.Add(new KeyValuePair<int, object>(keyId, de.Value));
            }
            ordered.Sort((a, b) => a.Key.CompareTo(b.Key));

            for (int i = 0; i < ordered.Count; i++)
            {
                object info = ordered[i].Value;
                var lord = titheLordField.GetValue(info) as Pawn;
                if (lord == null) continue;

                int days = (int)titheDaysField.GetValue(info) + 1;
                titheDaysField.SetValue(info, days);

                object setting = titheSettingField.GetValue(info);
                if ((bool)isDisabledMethod.Invoke(null, new[] { setting }))
                    continue;

                int required = (int)deliveryDaysMethod.Invoke(null, new[] { setting, info });
                if (days < required)
                    continue;

                object typeDef = titheTypeField.GetValue(info);
                object worker = typeDef == null ? null : (titheTypeWorkerProp != null ? titheTypeWorkerProp.GetValue(typeDef) : titheTypeWorkerField.GetValue(typeDef));
                if (worker != null && (bool)deliverMethod.Invoke(worker, new[] { info }))
                    titheDaysField.SetValue(info, 0);
            }
            return false;
        }
    }

    // 6. oskarpotocki.vfe.classical: Beacon.LightCommand calls InRandomOrder() (Rand) every OnGUI frame while selected.
    [MpCompatFor("oskarpotocki.vfe.classical")]
    public class Wave2VfeClassicalBeacon
    {
        public Wave2VfeClassicalBeacon(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VFEC.Buildings.Beacon");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "LightCommand");
                if (m == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "VFEClassical: VFEC.Buildings.Beacon.LightCommand not found, skipped.");
                    return;
                }
                Track2SMF.PatchPushPopRandMp(m, "VFEClassical Beacon.LightCommand");
                Log.Message(Wave2Helpers.Tag + "VFEClassical: isolated Rand in Beacon.LightCommand.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "VFEClassical patch failed: " + ex);
            }
        }
    }

    // 7. bodlosh.weaponstats: MainTabWindow_WeaponStats.UpdateList calls ThingMaker.MakeThing on craftable items during OnGUI.
    [MpCompatFor("bodlosh.weaponstats")]
    public class Wave2WeaponStats
    {
        public Wave2WeaponStats(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("WeaponStats.MainTabWindow_WeaponStats");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "UpdateList");
                if (m == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "WeaponStats: MainTabWindow_WeaponStats.UpdateList not found, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(
                    m,
                    prefix: new HarmonyMethod(typeof(Wave2WeaponStats), nameof(PreUpdateList)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(Wave2WeaponStats), nameof(FinUpdateList)));
                Log.Message(Wave2Helpers.Tag + "WeaponStats: isolated Rand + local IDs in UpdateList.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "WeaponStats patch failed: " + ex);
            }
        }

        private static void PreUpdateList(out Wave2Helpers.RandAndIdState __state)
        {
            Wave2Helpers.EnterIsolatedUiSim(out __state);
        }

        private static void FinUpdateList(Wave2Helpers.RandAndIdState __state)
        {
            Wave2Helpers.ExitIsolatedUiSim(__state);
        }
    }

    // 8. mehni.numbers: MainTabWindow_Numbers.{PopulateLists, GetHumanLikeStatDefs} generate and destroy dummy pawns in OnGUI
    //    with canGeneratePawnRelations: true, which consumes Rand, creates phantom relations on real colonists, and pushes
    //    ghost pawns into Find.WorldPawns / Anomaly / Tales.
    [MpCompatFor("mehni.numbers")]
    public class Wave2Numbers
    {
        [ThreadStatic]
        private static int suppressDepth;

        public Wave2Numbers(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Numbers.MainTabWindow_Numbers");
                if (t == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "Numbers: MainTabWindow_Numbers not found, skipped.");
                    return;
                }

                int patched = 0;
                var pre = new HarmonyMethod(typeof(Wave2Numbers), nameof(PreDummyStatScan)) { priority = Priority.First };
                var fin = new HarmonyMethod(typeof(Wave2Numbers), nameof(FinDummyStatScan));
                foreach (var name in new[] { "PopulateLists", "GetHumanLikeStatDefs" })
                {
                    var m = AccessTools.DeclaredMethod(t, name);
                    if (m != null)
                    {
                        MpCompat.harmony.Patch(m, prefix: pre, finalizer: fin);
                        patched++;
                    }
                }

                if (patched > 0)
                {
                    var sup = new HarmonyMethod(typeof(Wave2Numbers), nameof(SkipWhileSuppressed)) { priority = Priority.First };
                    var genPawn = AccessTools.Method(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn), new[] { typeof(PawnGenerationRequest) });
                    var genRels = AccessTools.Method(typeof(PawnGenerator), "GeneratePawnRelations");
                    var relDestroy = AccessTools.Method(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.Notify_PawnDestroyed), new[] { typeof(DestroyMode) });
                    var anomDied = AccessTools.Method(typeof(GameComponent_Anomaly), nameof(GameComponent_Anomaly.Notify_PawnDied), new[] { typeof(Pawn) });
                    var passToWorld = AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.PassToWorld), new[] { typeof(Pawn), typeof(PawnDiscardDecideMode) });
                    var wpNotify = AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.Notify_PawnDestroyed), new[] { typeof(Pawn) });
                    var taleNotify = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.Notify_PawnDestroyed), new[] { typeof(Pawn) });
                    var gameEnder = AccessTools.Method(typeof(GameEnder), nameof(GameEnder.CheckOrUpdateGameOver));

                    if (genPawn != null) MpCompat.harmony.Patch(genPawn, prefix: new HarmonyMethod(typeof(Wave2Numbers), nameof(PreGeneratePawn)) { priority = Priority.First });
                    if (genRels != null) MpCompat.harmony.Patch(genRels, prefix: sup);
                    if (relDestroy != null) MpCompat.harmony.Patch(relDestroy, prefix: sup);
                    if (anomDied != null) MpCompat.harmony.Patch(anomDied, prefix: sup);
                    if (passToWorld != null) MpCompat.harmony.Patch(passToWorld, prefix: sup);
                    if (wpNotify != null) MpCompat.harmony.Patch(wpNotify, prefix: sup);
                    if (taleNotify != null) MpCompat.harmony.Patch(taleNotify, prefix: sup);
                    if (gameEnder != null) MpCompat.harmony.Patch(gameEnder, prefix: sup);
                }

                Log.Message($"{Wave2Helpers.Tag}Numbers: isolated {patched}/2 dummy-pawn UI stat scans (Rand + local IDs + Relations + WorldPawns + Anomaly).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "Numbers patch failed: " + ex);
            }
        }

        private static void PreDummyStatScan(out Wave2Helpers.RandAndIdState __state)
        {
            Wave2Helpers.EnterIsolatedUiSim(out __state);
            if (__state.Active)
                suppressDepth++;
        }

        private static void FinDummyStatScan(Wave2Helpers.RandAndIdState __state)
        {
            if (__state.Active)
                suppressDepth = Math.Max(0, suppressDepth - 1);
            Wave2Helpers.ExitIsolatedUiSim(__state);
        }

        private static void PreGeneratePawn(ref PawnGenerationRequest request)
        {
            if (suppressDepth <= 0) return;
            request.CanGeneratePawnRelations = false;
            request.ColonistRelationChanceFactor = 0f;
            request.RelationWithExtraPawnChanceFactor = 0f;
            request.ForceGenerateNewPawn = true;
        }

        private static bool SkipWhileSuppressed()
        {
            return suppressDepth <= 0;
        }
    }

    // 9. shunthewitch.cvnmechanoidwarfarecore: TailBullet_cy.UpdateRateTicks returns 1 on-screen vs 4 off-screen.
    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    public class Wave2CvnTailBullet
    {
        public Wave2CvnTailBullet(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("CornStarchAdditionOne.TailBullet_cy");
                var getter = t == null ? null : AccessTools.DeclaredPropertyGetter(t, "UpdateRateTicks");
                if (getter == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "CVN: TailBullet_cy.UpdateRateTicks not found, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(getter, prefix: new HarmonyMethod(typeof(Wave2CvnTailBullet), nameof(PreUpdateRateTicks)) { priority = Priority.First });
                Log.Message(Wave2Helpers.Tag + "CVN: locked TailBullet_cy.UpdateRateTicks to 1 in MP.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "CVN patch failed: " + ex);
            }
        }

        private static bool PreUpdateRateTicks(ref int __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = 1;
            return false;
        }
    }

    // 10. mlie.centralizedclimatecontrol: AirFlowNetManager rebuilds pipe grid in MapComponentUpdate (unviewed maps never rebuild).
    [MpCompatFor("mlie.centralizedclimatecontrol")]
    public class Wave2CccAirFlow
    {
        [ThreadStatic]
        private static bool inTickRebuild;
        internal static bool InTickRebuild => inTickRebuild;

        private static FieldInfo isDirtyField;
        private static FastInvokeHandler updateInvoker;

        public Wave2CccAirFlow(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("CentralizedClimateControl.AirFlowNetManager");
                isDirtyField = t == null ? null : AccessTools.Field(t, "IsDirty");
                var upd = t == null ? null : AccessTools.DeclaredMethod(t, "MapComponentUpdate");
                var tick = t == null ? null : AccessTools.DeclaredMethod(t, "MapComponentTick");
                if (upd == null || tick == null || isDirtyField == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "CCC: AirFlowNetManager methods not found, skipped.");
                    return;
                }
                Wave2Helpers.EnsureWholeMapChangedGuard();
                updateInvoker = MethodInvoker.GetHandler(upd);
                MpCompat.harmony.Patch(upd, prefix: new HarmonyMethod(typeof(Wave2CccAirFlow), nameof(PreUpdate)) { priority = Priority.First });
                MpCompat.harmony.Patch(tick, prefix: new HarmonyMethod(typeof(Wave2CccAirFlow), nameof(PreTick)) { priority = Priority.First });
                Log.Message(Wave2Helpers.Tag + "CCC: moved AirFlowNetManager grid rebuild from MapComponentUpdate to MapComponentTick in MP.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "CCC patch failed: " + ex);
            }
        }

        private static bool PreUpdate()
        {
            return !MP.IsInMultiplayer || inTickRebuild;
        }

        private static void PreTick(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (!(bool)isDirtyField.GetValue(__instance)) return;
            inTickRebuild = true;
            try { updateInvoker(__instance); }
            finally { inTickRebuild = false; }
        }
    }

    // 11. k.glitternet: GlitterNetNetworkManager rebuilds cable grid & integrator cache in MapComponentUpdate (never runs on unviewed maps).
    [MpCompatFor("k.glitternet")]
    public class Wave2GlitterNet
    {
        [ThreadStatic]
        private static bool inTickRebuild;
        internal static bool InTickRebuild => inTickRebuild;

        private static FieldInfo shouldRebuildField;
        private static FieldInfo shouldRebuildIntField;
        private static FastInvokeHandler updateInvoker;

        public Wave2GlitterNet(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("GlitterNet.GlitterNetNetworkManager");
                shouldRebuildField = t == null ? null : AccessTools.Field(t, "shouldRebuild");
                shouldRebuildIntField = t == null ? null : AccessTools.Field(t, "shouldRebuildIntegratorCache");
                var upd = t == null ? null : AccessTools.DeclaredMethod(t, "MapComponentUpdate");
                var tick = t == null ? null : AccessTools.DeclaredMethod(t, "MapComponentTick");
                if (upd == null || tick == null || shouldRebuildField == null || shouldRebuildIntField == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "GlitterNet: GlitterNetNetworkManager targets not found, skipped.");
                    return;
                }
                Wave2Helpers.EnsureWholeMapChangedGuard();
                updateInvoker = MethodInvoker.GetHandler(upd);
                MpCompat.harmony.Patch(upd, prefix: new HarmonyMethod(typeof(Wave2GlitterNet), nameof(PreUpdate)) { priority = Priority.First });
                MpCompat.harmony.Patch(tick, prefix: new HarmonyMethod(typeof(Wave2GlitterNet), nameof(PreTick)) { priority = Priority.First });
                Log.Message(Wave2Helpers.Tag + "GlitterNet: moved GlitterNetNetworkManager rebuild from MapComponentUpdate to MapComponentTick in MP.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "GlitterNet patch failed: " + ex);
            }
        }

        private static bool PreUpdate()
        {
            return !MP.IsInMultiplayer || inTickRebuild;
        }

        private static void PreTick(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (!(bool)shouldRebuildField.GetValue(__instance) && !(bool)shouldRebuildIntField.GetValue(__instance))
                return;
            inTickRebuild = true;
            try { updateInvoker(__instance); }
            finally { inTickRebuild = false; }
        }
    }

    // 12. rebuild.cotr.doorsandcorners: MapComponent_Rebuild dirties glowGrid in MapComponentUpdate (unviewed maps never update glowGrid).
    [MpCompatFor("rebuild.cotr.doorsandcorners")]
    public class Wave2ReBuildDoorsAndCorners
    {
        [ThreadStatic]
        private static bool inFlush;
        private static FieldInfo regenField;
        private static FastInvokeHandler updateInvoker;

        public Wave2ReBuildDoorsAndCorners(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("ReBuildDoorsAndCorners.MapComponent_Rebuild");
                regenField = t == null ? null : AccessTools.Field(t, "regenerate");
                var upd = t == null ? null : AccessTools.DeclaredMethod(t, "MapComponentUpdate");
                var build = t == null ? null : AccessTools.DeclaredMethod(t, "BuildCellsCache");
                if (upd == null || build == null || regenField == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "ReBuildDoorsAndCorners: MapComponent_Rebuild targets not found, skipped.");
                    return;
                }
                updateInvoker = MethodInvoker.GetHandler(upd);
                MpCompat.harmony.Patch(upd, prefix: new HarmonyMethod(typeof(Wave2ReBuildDoorsAndCorners), nameof(PreUpdate)) { priority = Priority.First });
                MpCompat.harmony.Patch(build, postfix: new HarmonyMethod(typeof(Wave2ReBuildDoorsAndCorners), nameof(PostBuildCellsCache)));
                Log.Message(Wave2Helpers.Tag + "ReBuildDoorsAndCorners: flushed glowGrid dirtying synchronously from BuildCellsCache in MP.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "ReBuildDoorsAndCorners patch failed: " + ex);
            }
        }

        private static bool PreUpdate()
        {
            return !MP.IsInMultiplayer || inFlush;
        }

        private static void PostBuildCellsCache(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (!(bool)regenField.GetValue(__instance)) return;
            inFlush = true;
            try { updateInvoker(__instance); }
            finally { inFlush = false; }
        }
    }

    // 13. astryl.truerpginventory: sync remaining UI->Sim actions missed by FullCustN2.
    [MpCompatFor("astryl.truerpginventory")]
    public class Wave2TrueRpgInventory
    {
        private static FieldInfo exMineField;
        private static FieldInfo exTheirsField;
        private static FieldInfo exStagedMineField;
        private static FieldInfo exStagedTheirsField;
        private static MethodInfo exMoveItemToMethod;

        public Wave2TrueRpgInventory(ModContentPack mod)
        {
            try
            {
                int synced = 0;

                var stripT = AccessTools.TypeByName("TrueRPGInventory.StripMarkComponent");
                if (stripT != null && AccessTools.DeclaredMethod(stripT, "Toggle", new[] { typeof(Thing), typeof(Thing) }) != null)
                {
                    MP.RegisterSyncMethod(stripT, "Toggle");
                    synced++;
                }

                var gearT = AccessTools.TypeByName("TrueRPGInventory.GearCommands");
                if (gearT != null)
                {
                    foreach (var n in new[] { "ToggleStripDesignation", "MakeSidearm", "CycleWeapon" })
                    {
                        if (AccessTools.DeclaredMethod(gearT, n) != null)
                        {
                            MP.RegisterSyncMethod(gearT, n);
                            synced++;
                        }
                    }
                }

                var dwT = AccessTools.TypeByName("TrueRPGInventory.CompatDualWield");
                if (dwT != null && AccessTools.DeclaredMethod(dwT, "EquipOffHand") != null)
                {
                    MP.RegisterSyncMethod(dwT, "EquipOffHand");
                    synced++;
                }

                var actT = AccessTools.TypeByName("TrueRPGInventory.RPGExchangeActions");
                if (actT != null)
                {
                    foreach (var n in new[] { "Give", "Trade" })
                    {
                        if (AccessTools.DeclaredMethod(actT, n) != null)
                        {
                            MP.RegisterSyncMethod(actT, n);
                            synced++;
                        }
                    }
                }

                var dlgT = AccessTools.TypeByName("TrueRPGInventory.Dialog_RPGExchange");
                if (dlgT != null)
                {
                    exMineField = AccessTools.Field(dlgT, "mine");
                    exTheirsField = AccessTools.Field(dlgT, "theirs");
                    exStagedMineField = AccessTools.Field(dlgT, "stagedMine");
                    exStagedTheirsField = AccessTools.Field(dlgT, "stagedTheirs");
                    exMoveItemToMethod = AccessTools.DeclaredMethod(dlgT, "MoveItemTo", new[] { typeof(Pawn), typeof(Thing), typeof(Pawn) });
                    var commitM = AccessTools.DeclaredMethod(dlgT, "Commit");
                    if (commitM != null && exMineField != null && exTheirsField != null && exStagedMineField != null
                        && exStagedTheirsField != null && exMoveItemToMethod != null)
                    {
                        MP.RegisterSyncMethod(typeof(Wave2TrueRpgInventory), nameof(SyncExchangeCommit));
                        MpCompat.harmony.Patch(commitM, prefix: new HarmonyMethod(typeof(Wave2TrueRpgInventory), nameof(PreExchangeCommit)) { priority = Priority.First });
                        synced++;
                    }
                }

                Log.Message($"{Wave2Helpers.Tag}TrueRPGInventory: registered {synced} additional UI->Sim sync actions.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "TrueRPGInventory patch failed: " + ex);
            }
        }

        private static bool PreExchangeCommit(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            var mine = exMineField.GetValue(__instance) as Pawn;
            var theirs = exTheirsField.GetValue(__instance) as Pawn;
            var stagedMine = exStagedMineField.GetValue(__instance) as HashSet<Thing>;
            var stagedTheirs = exStagedTheirsField.GetValue(__instance) as HashSet<Thing>;
            if (mine == null || theirs == null || stagedMine == null || stagedTheirs == null)
                return false;

            var give = stagedMine.Where(t => t != null).OrderBy(t => t.thingIDNumber).ToList();
            var recv = stagedTheirs.Where(t => t != null).OrderBy(t => t.thingIDNumber).ToList();
            if (give.Count > 0 || recv.Count > 0)
                SyncExchangeCommit(mine, give, theirs, recv);

            stagedMine.Clear();
            stagedTheirs.Clear();
            SoundDefOf.Tick_Low.PlayOneShotOnCamera();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncExchangeCommit(Pawn mine, List<Thing> give, Pawn theirs, List<Thing> recv)
        {
            if (mine == null || theirs == null || exMoveItemToMethod == null)
                return;
            if (give != null)
            {
                for (int i = 0; i < give.Count; i++)
                    if (give[i] != null)
                        exMoveItemToMethod.Invoke(null, new object[] { mine, give[i], theirs });
            }
            if (recv != null)
            {
                for (int i = 0; i < recv.Count; i++)
                    if (recv[i] != null)
                        exMoveItemToMethod.Invoke(null, new object[] { theirs, recv[i], mine });
            }
        }
    }

    // 14. sbz.bookcase: ITab_BookcaseContents.{DoRow eject button, DoForbidToggle} mutate bookcase/book unsynced + roll Rand in UI.
    [MpCompatFor("sbz.bookcase")]
    public class Wave2SbzBookcase
    {
        public Wave2SbzBookcase(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("sbz.Storage.ITab_BookcaseContents");
                if (t == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "sbz.Bookcase: ITab_BookcaseContents not found, skipped.");
                    return;
                }

                MP.RegisterSyncMethod(typeof(Wave2SbzBookcase), nameof(SyncEjectBook));
                MP.RegisterSyncMethod(typeof(Wave2SbzBookcase), nameof(SyncForbidBook));

                int patched = 0;
                var doRow = AccessTools.DeclaredMethod(t, "DoRow");
                if (doRow != null)
                {
                    MpCompat.harmony.Patch(doRow, transpiler: new HarmonyMethod(typeof(Wave2SbzBookcase), nameof(TranspileDoRow)));
                    patched++;
                }

                var doForbid = AccessTools.DeclaredMethod(t, "DoForbidToggle");
                if (doForbid != null)
                {
                    MpCompat.harmony.Patch(doForbid, prefix: new HarmonyMethod(typeof(Wave2SbzBookcase), nameof(PreDoForbidToggle)) { priority = Priority.First });
                    patched++;
                }

                Log.Message($"{Wave2Helpers.Tag}sbz.Bookcase: synced {patched}/2 ITab_BookcaseContents actions (eject + forbid).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "sbz.Bookcase patch failed: " + ex);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDoRow(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var btnImg = AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonImage), new[] { typeof(Rect), typeof(Texture2D), typeof(bool), typeof(string) });
            var handlerM = AccessTools.Method(typeof(Wave2SbzBookcase), nameof(HandleEjectClick));

            int btnIdx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Calls(btnImg))
                {
                    btnIdx = i;
                    break;
                }
            }
            if (btnIdx < 0 || btnIdx + 1 >= list.Count)
            {
                Log.Warning(Wave2Helpers.Tag + "sbz.Bookcase: Widgets.ButtonImage not found in DoRow, transpiler skipped.");
                return list;
            }

            var brFalse = list[btnIdx + 1];
            if ((brFalse.opcode != OpCodes.Brfalse && brFalse.opcode != OpCodes.Brfalse_S) || !(brFalse.operand is Label elseLabel))
            {
                Log.Warning(Wave2Helpers.Tag + "sbz.Bookcase: expected brfalse after ButtonImage in DoRow, skipped.");
                return list;
            }

            int elseIdx = -1;
            for (int i = btnIdx + 2; i < list.Count; i++)
            {
                if (list[i].labels.Contains(elseLabel))
                {
                    elseIdx = i;
                    break;
                }
            }
            if (elseIdx <= btnIdx + 2)
            {
                Log.Warning(Wave2Helpers.Tag + "sbz.Bookcase: elseLabel not found in DoRow, skipped.");
                return list;
            }

            var endIfBr = list[elseIdx - 1];
            if ((endIfBr.opcode != OpCodes.Br && endIfBr.opcode != OpCodes.Br_S) || !(endIfBr.operand is Label afterIfLabel))
            {
                Log.Warning(Wave2Helpers.Tag + "sbz.Bookcase: expected end-if br before elseLabel in DoRow, skipped.");
                return list;
            }

            var output = new List<CodeInstruction>(list.Count);
            for (int i = 0; i <= btnIdx + 1; i++)
                output.Add(list[i]);

            output.Add(new CodeInstruction(OpCodes.Ldarg_0));
            output.Add(new CodeInstruction(OpCodes.Ldarg_1));
            output.Add(new CodeInstruction(OpCodes.Call, handlerM));
            output.Add(new CodeInstruction(OpCodes.Br, afterIfLabel));

            for (int i = elseIdx; i < list.Count; i++)
                output.Add(list[i]);

            return output;
        }

        private static void HandleEjectClick(ITab_ContentsBooks tab, Book book)
        {
            var bookcase = tab?.Bookcase;
            if (bookcase == null || book == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
                SyncEjectBook(bookcase, book);
            else
                ExecuteEjectBook(bookcase, book);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncEjectBook(Building_Bookcase bookcase, Book book)
        {
            ExecuteEjectBook(bookcase, book);
        }

        private static void ExecuteEjectBook(Building_Bookcase bookcase, Book book)
        {
            if (bookcase == null || book == null || !bookcase.Spawned || bookcase.Map == null)
                return;
            var owner = bookcase.GetDirectlyHeldThings();
            if (owner == null || !owner.Contains(book))
                return;

            CellRect rect = bookcase.OccupiedRect();
            if (!rect.AdjacentCells.Where(x => x.Walkable(bookcase.Map)).TryRandomElement(out IntVec3 pos))
                pos = bookcase.Position;

            if (owner.TryDrop(book, pos, bookcase.Map, ThingPlaceMode.Near, 1, out Thing dropped) && dropped != null)
            {
                if (dropped.TryGetComp<CompForbiddable>(out var forb))
                    forb.Forbidden = true;
            }
        }

        private static bool PreDoForbidToggle(ITab_ContentsBooks __instance, Book book, Rect rect)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            if (book == null || !book.TryGetComp<CompForbiddable>(out var comp))
                return false;

            bool allowed = !comp.Forbidden;
            bool before = allowed;
            TooltipHandler.TipRegion(rect, allowed
                ? Translator.TranslateWithBackup("CommandNotForbiddenDesc", "DesignatorForbidDesc")
                : Translator.TranslateWithBackup("CommandForbiddenDesc", "DesignatorUnforbidDesc"));
            Widgets.Checkbox(rect.x, rect.y, ref allowed, 24f, false, true);
            if (allowed != before && __instance?.Bookcase != null)
                SyncForbidBook(__instance.Bookcase, book, !allowed);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncForbidBook(Building_Bookcase bookcase, Book book, bool forbidden)
        {
            if (book == null || !book.TryGetComp<CompForbiddable>(out var comp))
                return;
            comp.Forbidden = forbidden;
            if (bookcase != null && bookcase.Spawned && bookcase.Map != null)
                bookcase.Map.listerHaulables.Notify_HaulSourceChanged(bookcase);
        }
    }

    // 15. lazyfridaystudio.uirethemed.animals: AnimalHandlers.Set unsynced (supports cross-map handlers -> sync via thingIDNumbers
    //     to avoid MP17 multi-map "map mismatch"); CompAnimalHandler.{get_Handler, PostExposeData} UI & Multifaction safe.
    [MpCompatFor("lazyfridaystudio.uirethemed.animals")]
    public class Wave2UiRethemedAnimals
    {
        private static FieldInfo handlerField;
        private static MethodInfo setMethod;

        public Wave2UiRethemedAnimals(ModContentPack mod)
        {
            try
            {
                var ahT = AccessTools.TypeByName("UIRethemed.Animals.AnimalHandlers");
                var compT = AccessTools.TypeByName("UIRethemed.Animals.CompAnimalHandler");
                int patched = 0;

                setMethod = ahT == null ? null : AccessTools.DeclaredMethod(ahT, "Set", new[] { typeof(Pawn), typeof(Pawn) });
                if (setMethod != null)
                {
                    MP.RegisterSyncMethod(typeof(Wave2UiRethemedAnimals), nameof(SyncSetHandler));
                    MpCompat.harmony.Patch(setMethod, prefix: new HarmonyMethod(typeof(Wave2UiRethemedAnimals), nameof(PreSetHandler)) { priority = Priority.First });
                    patched++;
                }

                if (compT != null)
                {
                    handlerField = AccessTools.DeclaredField(compT, "handler");
                    var getter = AccessTools.DeclaredPropertyGetter(compT, "Handler");
                    var expose = AccessTools.DeclaredMethod(compT, "PostExposeData");
                    if (handlerField != null && getter != null)
                    {
                        MpCompat.harmony.Patch(getter, prefix: new HarmonyMethod(typeof(Wave2UiRethemedAnimals), nameof(PreGetHandler)) { priority = Priority.First });
                        patched++;
                    }
                    if (handlerField != null && expose != null)
                    {
                        MpCompat.harmony.Patch(expose, prefix: new HarmonyMethod(typeof(Wave2UiRethemedAnimals), nameof(PrePostExposeData)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"{Wave2Helpers.Tag}UIRethemed.Animals: patched {patched}/3 sites (cross-map Set sync, UI-safe get_Handler, Multifaction PostExposeData).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "UIRethemed.Animals patch failed: " + ex);
            }
        }

        [ThreadStatic]
        private static bool inSyncSet;

        private static bool PreSetHandler(Pawn animal, Pawn handler)
        {
            if (inSyncSet || !MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface)
                return true;
            if (animal == null) return false;
            SyncSetHandler(animal.thingIDNumber, handler != null ? handler.thingIDNumber : -1);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetHandler(int animalId, int handlerId)
        {
            if (setMethod == null) return;
            Pawn animal = FindPawnById(animalId);
            if (animal == null || animal.Destroyed) return;
            Pawn handler = handlerId >= 0 ? FindPawnById(handlerId) : null;
            if (handlerId >= 0 && handler == null) return; // handler died/vanished in flight: do not silently wipe existing handler
            if (handler != null && (handler.Discarded || handler.Dead || handler.Destroyed || handler.Faction != animal.Faction))
                return;
            inSyncSet = true;
            try { setMethod.Invoke(null, new object[] { animal, handler }); }
            finally { inSyncSet = false; }
        }

        private static bool IsValidHandlerForParent(ThingComp comp, Pawn h)
        {
            if (h == null || h.Discarded || h.Dead || h.Destroyed)
                return false;
            Faction owner = comp?.parent?.Faction;
            return owner != null && h.Faction == owner;
        }

        private static Pawn FindPawnById(int thingId)
        {
            var all = PawnsFinder.AllMapsWorldAndTemporary_Alive;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    var p = all[i];
                    if (p != null && p.thingIDNumber == thingId)
                        return p;
                }
            }
            return null;
        }

        private static bool PreGetHandler(ThingComp __instance, ref Pawn __result)
        {
            if (!MP.IsInMultiplayer || __instance == null || handlerField == null)
                return true;

            var h = handlerField.GetValue(__instance) as Pawn;
            if (h == null)
            {
                __result = null;
                return false;
            }

            if (IsValidHandlerForParent(__instance, h))
            {
                __result = h;
                return false;
            }

            if (MP.InInterface)
            {
                __result = null;
                return false;
            }

            handlerField.SetValue(__instance, null);
            if (__instance.parent is Pawn animal && animal.Spawned)
            {
                Messages.Message(
                    "UIRethemedAnimals_HandlerGone".Translate(h.LabelShortCap, animal.LabelShortCap),
                    animal,
                    MessageTypeDefOf.NeutralEvent,
                    false);
            }
            __result = null;
            return false;
        }

        private static bool PrePostExposeData(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || handlerField == null)
                return true;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                // Never mutate live state on the saving peer only; pass a filtered local to Scribe_References.
                var h = handlerField.GetValue(__instance) as Pawn;
                Pawn toSave = IsValidHandlerForParent(__instance, h) ? h : null;
                Scribe_References.Look(ref toSave, "UIRethemedAnimals_handler", false);
                return false;
            }
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Pawn tmp = null;
                Scribe_References.Look(ref tmp, "UIRethemedAnimals_handler", false);
                return false;
            }
            if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs)
            {
                Pawn tmp = null;
                Scribe_References.Look(ref tmp, "UIRethemedAnimals_handler", false);
                handlerField.SetValue(__instance, tmp);
                return false;
            }

            return false;
        }
    }

    // 16. phonicmas.rimdark.mankindsfinest: GameComponent_Perpetual.{GetMapToSpawnIn, GameComponentTick}
    //     falls back to Find.CurrentMap under Spectator and iterates unsorted Dictionary<Pawn, int>.
    [MpCompatFor("phonicmas.rimdark.mankindsfinest")]
    public class Wave2MankindsFinestPerpetual
    {
        private static FieldInfo perpetualsField;
        private static FieldInfo currentTickField;
        private static MethodInfo keepPawnMethod;
        private static MethodInfo removePerpMethod;
        private static MethodInfo getMapMethod;
        private static Type genePerpType;
        private static FieldInfo goldenLetterDefField;

        public Wave2MankindsFinestPerpetual(ModContentPack mod)
        {
            try
            {
                var gcT = AccessTools.TypeByName("Genes40k.GameComponent_Perpetual");
                genePerpType = AccessTools.TypeByName("Genes40k.Gene_Perpetual");
                var defOfT = AccessTools.TypeByName("Genes40k.Genes40kDefOf");
                goldenLetterDefField = defOfT == null ? null : AccessTools.Field(defOfT, "BEWH_GoldenPositive");
                if (gcT == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "MankindsFinest: GameComponent_Perpetual not found, skipped.");
                    return;
                }

                perpetualsField = AccessTools.DeclaredField(gcT, "perpetuals");
                currentTickField = AccessTools.DeclaredField(gcT, "currentTick");
                keepPawnMethod = AccessTools.DeclaredMethod(gcT, "KeepPawnForResurrection", new[] { typeof(Pawn) });
                removePerpMethod = AccessTools.DeclaredMethod(gcT, "RemovePerpetual", new[] { typeof(Pawn) });
                getMapMethod = AccessTools.DeclaredMethod(gcT, "GetMapToSpawnIn", new[] { typeof(Pawn) });
                var tickM = AccessTools.DeclaredMethod(gcT, "GameComponentTick");

                int patched = 0;
                if (getMapMethod != null)
                {
                    MpCompat.harmony.Patch(getMapMethod, prefix: new HarmonyMethod(typeof(Wave2MankindsFinestPerpetual), nameof(PreGetMapToSpawnIn)) { priority = Priority.First });
                    patched++;
                }
                if (tickM != null && perpetualsField != null && currentTickField != null && keepPawnMethod != null
                    && removePerpMethod != null && genePerpType != null && goldenLetterDefField != null)
                {
                    MpCompat.harmony.Patch(tickM, prefix: new HarmonyMethod(typeof(Wave2MankindsFinestPerpetual), nameof(PreGameComponentTick)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Wave2Helpers.Tag}MankindsFinest: patched {patched}/2 GameComponent_Perpetual sites (deterministic map + sorted tick).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "MankindsFinest Perpetual patch failed: " + ex);
            }
        }

        private static bool PreGetMapToSpawnIn(Pawn pawn, ref Map __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = ResolveDeterministicMapForPawn(pawn);
            return false;
        }

        private static Map ResolveDeterministicMapForPawn(Pawn pawn)
        {
            if (pawn?.Map != null) return pawn.Map;
            if (pawn?.Corpse?.Map != null) return pawn.Corpse.Map;

            var maps = Find.Maps;
            if (maps == null || maps.Count == 0) return null;

            // Note: Map.IsPlayerHome compares ParentFaction == Faction.OfPlayer, which is false for every real player
            // during world tick (where Faction.OfPlayer == spectatorFaction). Use Parent.def.canBePlayerHome instead.
            Map best = null;
            if (pawn?.Faction != null && pawn.Faction.IsPlayer && !FullCust3.IsSpectator(pawn.Faction))
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m != null && m.ParentFaction == pawn.Faction && m.Parent?.def?.canBePlayerHome == true && (best == null || m.uniqueID < best.uniqueID))
                        best = m;
                }
                if (best != null) return best;

                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m != null && m.ParentFaction == pawn.Faction && (best == null || m.uniqueID < best.uniqueID))
                        best = m;
                }
                if (best != null) return best;
            }

            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m != null && m.ParentFaction != null && m.ParentFaction.IsPlayer && !FullCust3.IsSpectator(m.ParentFaction) && m.Parent?.def?.canBePlayerHome == true && (best == null || m.uniqueID < best.uniqueID))
                    best = m;
            }
            if (best != null) return best;

            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m != null && m.ParentFaction != null && m.ParentFaction.IsPlayer && !FullCust3.IsSpectator(m.ParentFaction) && (best == null || m.uniqueID < best.uniqueID))
                    best = m;
            }
            if (best != null) return best;

            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m != null && (best == null || m.uniqueID < best.uniqueID))
                    best = m;
            }
            return best;
        }

        private static bool HasPerpetualGene(Pawn pawn)
        {
            var list = pawn?.genes?.GenesListForReading;
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                if (g != null && genePerpType.IsInstanceOfType(g))
                    return true;
            }
            return false;
        }

        private static bool PreGameComponentTick(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;

            var perpetuals = perpetualsField.GetValue(__instance) as Dictionary<Pawn, int>;
            if (perpetuals == null)
                return true;

            // Fast path: zero allocations when no perpetuals are pending resurrection.
            if (perpetuals.Count == 0)
            {
                int ct = (int)currentTickField.GetValue(__instance);
                currentTickField.SetValue(__instance, ct == 4000 ? 0 : ct + 1);
                return false;
            }

            var keys = new List<Pawn>(perpetuals.Count);
            foreach (var k in perpetuals.Keys) keys.Add(k);
            if (keys.Count > 1)
                keys.Sort((a, b) => (a?.thingIDNumber ?? int.MaxValue).CompareTo(b?.thingIDNumber ?? int.MaxValue));

            List<Pawn> discarded = null;
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                if (key == null || key.Discarded)
                {
                    if (key != null)
                        Log.Warning("[Mankind's Finest] Perpetual " + key.LabelShortCap + " was discarded and cannot resurrect.");
                    (discarded ?? (discarded = new List<Pawn>())).Add(key);
                }
                else
                {
                    keepPawnMethod.Invoke(null, new object[] { key });
                }
            }
            if (discarded != null)
            {
                for (int i = 0; i < discarded.Count; i++)
                    perpetuals.Remove(discarded[i]);
            }

            int curTick = (int)currentTickField.GetValue(__instance);
            if (curTick != 4000)
            {
                currentTickField.SetValue(__instance, curTick + 1);
                return false;
            }
            currentTickField.SetValue(__instance, 0);

            int now = Find.TickManager.TicksGame;
            var due = new List<Pawn>();
            foreach (var kv in perpetuals)
                if (kv.Key != null && now >= kv.Value) due.Add(kv.Key);
            if (due.Count == 0) return false;
            if (due.Count > 1)
                due.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));

            var letterDef = goldenLetterDefField.GetValue(null) as LetterDef ?? LetterDefOf.PositiveEvent;

            for (int i = 0; i < due.Count; i++)
            {
                Pawn pawn = due[i];
                if (!HasPerpetualGene(pawn))
                {
                    removePerpMethod.Invoke(__instance, new object[] { pawn });
                    continue;
                }

                Map map = ResolveDeterministicMapForPawn(pawn);
                Faction owner = (pawn.Faction != null && pawn.Faction.IsPlayer && !FullCust3.IsSpectator(pawn.Faction))
                    ? pawn.Faction
                    : (map?.ParentFaction != null && map.ParentFaction.IsPlayer && !FullCust3.IsSpectator(map.ParentFaction)
                        ? map.ParentFaction
                        : FullCust3.LowestRealPlayer());

                bool pushed = owner != null;
                if (pushed) FullCust3.Push(map, owner);
                try
                {
                    if (pawn.Dead)
                        ResurrectionUtility.TryResurrect(pawn);

                    bool needsSpawn = !pawn.Spawned && (pawn.Corpse == null || !pawn.Corpse.Spawned);
                    if (needsSpawn && map != null)
                    {
                        CellFinder.TryFindRandomCell(map, cell => cell.Walkable(map), out IntVec3 cellPos);
                        Thing spawned = GenSpawn.Spawn(pawn, cellPos, map, WipeMode.Vanish);
                        ChoiceLetter letter = LetterMaker.MakeLetter(
                            "BEWH.MankindsFinest.Perpetual.PerpetualReturn".Translate(),
                            "BEWH.MankindsFinest.Perpetual.PerpetualReturnMessage".Translate(spawned),
                            letterDef,
                            spawned);
                        Find.LetterStack.ReceiveLetter(letter);
                    }
                }
                finally
                {
                    if (pushed) FullCust3.Pop(map);
                }
                removePerpMethod.Invoke(__instance, new object[] { pawn });
            }

            return false;
        }
    }

    // 17. emitbreaker.mim.wh40k.core: PawnRaceConversionQueue drains pending conversions & DeliverNotices in GameComponentUpdate.
    //     Drain spawned-pawn conversions at the end of their own Map.MapPostTick (owning faction & AsyncTime active!),
    //     and drain unspawned fallback + faction-pushed DeliverNotices in GameComponentTick.
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    public class Wave2MimRaceConversion
    {
        private static Type queueType;
        private static FieldInfo pendingField;
        private static FieldInfo noticesField;
        private static MethodInfo deliverNoticesMethod;
        private static FieldInfo noticeLetterField;
        private static object cachedQueue;
        private static Game cachedGame;

        public Wave2MimRaceConversion(ModContentPack mod)
        {
            try
            {
                queueType = AccessTools.TypeByName("MIM40kFactions.RaceConversion.PawnRaceConversionQueue");
                var noticeT = AccessTools.TypeByName("MIM40kFactions.RaceConversion.PawnReplacementNotice");
                if (queueType == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "MIM40k: PawnRaceConversionQueue not found, skipped.");
                    return;
                }

                pendingField = AccessTools.DeclaredField(queueType, "pending");
                noticesField = AccessTools.DeclaredField(queueType, "notices");
                deliverNoticesMethod = AccessTools.DeclaredMethod(queueType, "DeliverNotices");
                noticeLetterField = noticeT == null ? null : AccessTools.Field(noticeT, "Letter");
                var upd = AccessTools.DeclaredMethod(queueType, "GameComponentUpdate");
                var gcTick = AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentTick));
                var mapPostTick = AccessTools.DeclaredMethod(typeof(Map), nameof(Map.MapPostTick));
                if (upd == null || gcTick == null || mapPostTick == null || pendingField == null || noticesField == null || deliverNoticesMethod == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "MIM40k: PawnRaceConversionQueue members incomplete, skipped.");
                    return;
                }

                MpCompat.harmony.Patch(upd, prefix: new HarmonyMethod(typeof(Wave2MimRaceConversion), nameof(PreUpdate)) { priority = Priority.First });
                MpCompat.harmony.Patch(mapPostTick, postfix: new HarmonyMethod(typeof(Wave2MimRaceConversion), nameof(PostMapPostTick)));
                MpCompat.harmony.Patch(gcTick, postfix: new HarmonyMethod(typeof(Wave2MimRaceConversion), nameof(PostGameComponentTick)));
                Track2SMF.RegisterReset(() => { cachedQueue = null; cachedGame = null; });
                Log.Message(Wave2Helpers.Tag + "MIM40k: moved PawnRaceConversionQueue drain to MapPostTick + faction-pushed GameComponentTick in MP.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "MIM40k RaceConversion patch failed: " + ex);
            }
        }

        private static bool PreUpdate()
        {
            return !MP.IsInMultiplayer;
        }

        private static object GetQueue()
        {
            var game = Current.Game;
            if (game == null) return null;
            if (cachedGame != game || cachedQueue == null)
            {
                cachedGame = game;
                cachedQueue = game.GetComponent(queueType);
            }
            return cachedQueue;
        }

        private static Faction ResolveOwnerFaction(Pawn p, Map map)
        {
            if (p?.Faction != null && p.Faction.IsPlayer && !FullCust3.IsSpectator(p.Faction))
                return p.Faction;
            if (map?.ParentFaction != null && map.ParentFaction.IsPlayer && !FullCust3.IsSpectator(map.ParentFaction))
                return map.ParentFaction;
            return FullCust3.LowestRealPlayer();
        }

        private static void PostMapPostTick(Map __instance)
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing || __instance == null)
                return;

            var q = GetQueue();
            if (q == null) return;

            var pending = pendingField.GetValue(q) as Dictionary<Pawn, Action>;
            if (pending == null || pending.Count == 0) return;

            List<KeyValuePair<Pawn, Action>> forMap = null;
            foreach (var kv in pending)
            {
                if (kv.Key != null && kv.Key.Map == __instance)
                    (forMap ?? (forMap = new List<KeyValuePair<Pawn, Action>>())).Add(kv);
            }
            if (forMap == null) return;

            if (forMap.Count > 1)
                forMap.Sort((a, b) => a.Key.thingIDNumber.CompareTo(b.Key.thingIDNumber));

            for (int i = 0; i < forMap.Count; i++)
                pending.Remove(forMap[i].Key);

            for (int i = 0; i < forMap.Count; i++)
            {
                var p = forMap[i].Key;
                Faction owner = ResolveOwnerFaction(p, __instance);
                bool pushed = owner != null && Faction.OfPlayer != owner;
                if (pushed) FullCust3.Push(__instance, owner);
                try { forMap[i].Value?.Invoke(); }
                catch (Exception ex) { Log.Error($"Queued pawn conversion failed: {ex}"); }
                finally { if (pushed) FullCust3.Pop(__instance); }
            }
        }

        private static void PostGameComponentTick()
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return;

            var q = GetQueue();
            if (q == null) return;

            var pending = pendingField.GetValue(q) as Dictionary<Pawn, Action>;
            if (pending != null && pending.Count > 0)
            {
                var ordered = new List<KeyValuePair<Pawn, Action>>(pending.Count);
                foreach (var kv in pending) ordered.Add(kv);
                pending.Clear();
                if (ordered.Count > 1)
                    ordered.Sort((a, b) => (a.Key?.thingIDNumber ?? int.MaxValue).CompareTo(b.Key?.thingIDNumber ?? int.MaxValue));

                for (int i = 0; i < ordered.Count; i++)
                {
                    var p = ordered[i].Key;
                    var map = p?.Map;
                    Faction owner = ResolveOwnerFaction(p, map);
                    bool pushed = owner != null;
                    if (pushed) FullCust3.Push(map, owner);
                    try { ordered[i].Value?.Invoke(); }
                    catch (Exception ex) { Log.Error($"Queued pawn conversion failed: {ex}"); }
                    finally { if (pushed) FullCust3.Pop(map); }
                }
            }

            var notices = noticesField.GetValue(q) as IList;
            if (notices != null && notices.Count > 0)
            {
                // Resolve owning faction from first pending notice's Letter lookTargets so LetterStackReceiveOnlyMyFaction
                // does not silently drop the letter under Multifaction spectatorFaction.
                Map letterMap = null;
                Faction letterOwner = null;
                if (noticeLetterField != null && notices[0] != null)
                {
                    var letter = noticeLetterField.GetValue(notices[0]) as Letter;
                    var target = letter?.lookTargets?.PrimaryTarget;
                    if (target.HasValue && target.Value.IsValid)
                    {
                        letterMap = target.Value.Map;
                        letterOwner = ResolveOwnerFaction(target.Value.Thing as Pawn, letterMap);
                    }
                }
                if (letterOwner == null) letterOwner = FullCust3.LowestRealPlayer();

                bool pushed = letterOwner != null;
                if (pushed) FullCust3.Push(letterMap, letterOwner);
                try { deliverNoticesMethod.Invoke(q, null); }
                finally { if (pushed) FullCust3.Pop(letterMap); }
            }
        }
    }

    // 18. emitbreaker.mim.wh40k.weapons: WeaponAttackLifecycle.MapComponentTick builds List<int> from unsorted Dictionary<int, Attack>.
    [MpCompatFor("emitbreaker.mim.wh40k.weapons")]
    public class Wave2MimWeaponAttackLifecycle
    {
        public Wave2MimWeaponAttackLifecycle(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MIM40kFactions.Weapons.WeaponAttackLifecycle");
                var tick = t == null ? null : AccessTools.DeclaredMethod(t, "MapComponentTick");
                if (tick == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "MIM40k Weapons: WeaponAttackLifecycle.MapComponentTick not found, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(tick, transpiler: new HarmonyMethod(typeof(Wave2MimWeaponAttackLifecycle), nameof(TranspileTick)));
                Log.Message(Wave2Helpers.Tag + "MIM40k Weapons: sorted closed-attack IDs in WeaponAttackLifecycle.MapComponentTick.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "MIM40k Weapons patch failed: " + ex);
            }
        }

        private static void SortIfMp(List<int> list)
        {
            if (MP.IsInMultiplayer && list != null && list.Count > 1)
                list.Sort();
        }

        private static IEnumerable<CodeInstruction> TranspileTick(IEnumerable<CodeInstruction> instructions)
        {
            var getEnumM = AccessTools.Method(typeof(List<int>), nameof(List<int>.GetEnumerator));
            var sortHelperM = AccessTools.Method(typeof(Wave2MimWeaponAttackLifecycle), nameof(SortIfMp));
            bool patched = false;

            foreach (var ci in instructions)
            {
                if (!patched && ci.Calls(getEnumM))
                {
                    var dup = new CodeInstruction(OpCodes.Dup) { labels = new List<Label>(ci.labels), blocks = new List<ExceptionBlock>(ci.blocks) };
                    ci.labels.Clear();
                    ci.blocks.Clear();
                    yield return dup;
                    yield return new CodeInstruction(OpCodes.Call, sortHelperM);
                    patched = true;
                }
                yield return ci;
            }
            if (!patched)
                Log.Warning(Wave2Helpers.Tag + "MIM40k Weapons: List<int>.GetEnumerator not found in WeaponAttackLifecycle.MapComponentTick.");
        }
    }

    // 19. dcszar.skipdoorpathing: SkipdoorTransitManager.MapComponentTick populates tmpPawns from unsorted Dictionary<Pawn, Plan>.
    [MpCompatFor("dcszar.skipdoorpathing")]
    public class Wave2SkipdoorPathing
    {
        private static FieldInfo tmpPawnsField;

        public Wave2SkipdoorPathing(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("SkipdoorPathing.SkipdoorTransitManager");
                tmpPawnsField = t == null ? null : AccessTools.DeclaredField(t, "tmpPawns");
                var tick = t == null ? null : AccessTools.DeclaredMethod(t, "MapComponentTick");
                if (tick == null || tmpPawnsField == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "SkipdoorPathing: SkipdoorTransitManager.MapComponentTick/tmpPawns not found, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(tick, transpiler: new HarmonyMethod(typeof(Wave2SkipdoorPathing), nameof(TranspileTick)));
                Log.Message(Wave2Helpers.Tag + "SkipdoorPathing: sorted tmpPawns by thingIDNumber in SkipdoorTransitManager.MapComponentTick.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "SkipdoorPathing patch failed: " + ex);
            }
        }

        private static void SortPawnsIfMp(List<Pawn> pawns)
        {
            if (MP.IsInMultiplayer && pawns != null && pawns.Count > 1)
                pawns.Sort((a, b) => (a?.thingIDNumber ?? int.MaxValue).CompareTo(b?.thingIDNumber ?? int.MaxValue));
        }

        private static IEnumerable<CodeInstruction> TranspileTick(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var clearM = AccessTools.Method(typeof(List<Pawn>), nameof(List<Pawn>.Clear));
            var sortHelperM = AccessTools.Method(typeof(Wave2SkipdoorPathing), nameof(SortPawnsIfMp));

            int clearCount = 0;
            int secondClearIdx = -1;
            for (int i = 1; i < list.Count; i++)
            {
                if (list[i].Calls(clearM) && list[i - 1].LoadsField(tmpPawnsField))
                {
                    clearCount++;
                    if (clearCount == 2)
                    {
                        secondClearIdx = i;
                        break;
                    }
                }
            }

            if (secondClearIdx < 0)
            {
                Log.Warning(Wave2Helpers.Tag + "SkipdoorPathing: second tmpPawns.Clear() not found, transpiler skipped.");
                return list;
            }

            int endFinallyIdx = -1;
            for (int i = secondClearIdx + 1; i < list.Count; i++)
            {
                if (list[i].opcode == OpCodes.Endfinally)
                {
                    endFinallyIdx = i;
                    break;
                }
            }

            if (endFinallyIdx < 0 || endFinallyIdx + 1 >= list.Count)
            {
                Log.Warning(Wave2Helpers.Tag + "SkipdoorPathing: foreach endfinally not found after second tmpPawns.Clear(), skipped.");
                return list;
            }

            var nextIns = list[endFinallyIdx + 1];
            var ldThis = new CodeInstruction(OpCodes.Ldarg_0) { labels = new List<Label>(nextIns.labels) };
            nextIns.labels.Clear();

            var output = new List<CodeInstruction>(list.Count + 3);
            for (int i = 0; i <= endFinallyIdx; i++)
                output.Add(list[i]);
            output.Add(ldThis);
            output.Add(new CodeInstruction(OpCodes.Ldfld, tmpPawnsField));
            output.Add(new CodeInstruction(OpCodes.Call, sortHelperM));
            for (int i = endFinallyIdx + 1; i < list.Count; i++)
                output.Add(list[i]);

            return output;
        }
    }

    // 20. redmattis.betterprerequisites:
    //     (a) HealthManager.ExposeData passes already-absolute x.time into QueueHealthEvent (doubles TicksGame + 10 on load).
    //     (b) HealthScheduler.lastTick is unsaved -> null on load -> skips tick T+1 on reload (/joinpoint desync!).
    //     (c) HealthScheduler.UpdateSchedule iterates schedule[currentTick] in enqueue vs XML load order -> sort deterministically.
    [MpCompatFor("redmattis.betterprerequisites")]
    public class Wave2RedHealthExposeData
    {
        private static Type healthEventType;
        private static ConstructorInfo healthEventCtor;
        private static FieldInfo queuedEventsField;
        private static FieldInfo eventNameField;
        private static FieldInfo eventHealthCompField;
        private static FieldInfo schedulerInstField;
        private static FieldInfo scheduleDictField;
        private static FieldInfo schedulerLastTickField;
        private static Type listHealthEventType;

        public Wave2RedHealthExposeData(ModContentPack mod)
        {
            try
            {
                var hmT = AccessTools.TypeByName("RedHealth.HealthManager");
                var schedT = AccessTools.TypeByName("RedHealth.HealthScheduler");
                healthEventType = AccessTools.TypeByName("RedHealth.HealthEvent");
                if (hmT == null || schedT == null || healthEventType == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "RedHealth: types not found (RedHealth inactive?), skipped.");
                    return;
                }

                healthEventCtor = AccessTools.Constructor(healthEventType, new[] { hmT, typeof(string), typeof(int) });
                queuedEventsField = AccessTools.Field(hmT, "queuedHealthEvents");
                eventNameField = AccessTools.Field(healthEventType, "name");
                eventHealthCompField = AccessTools.Field(healthEventType, "healthComp");
                schedulerInstField = AccessTools.Field(schedT, "instance");
                scheduleDictField = AccessTools.Field(schedT, "schedule");
                schedulerLastTickField = AccessTools.DeclaredField(schedT, "lastTick");
                listHealthEventType = typeof(List<>).MakeGenericType(healthEventType);

                int patched = 0;
                var qm = AccessTools.DeclaredMethod(hmT, "QueueHealthEvent", new[] { typeof(string), typeof(int) });
                if (qm != null && healthEventCtor != null && queuedEventsField != null && eventNameField != null
                    && schedulerInstField != null && scheduleDictField != null)
                {
                    MpCompat.harmony.Patch(qm, prefix: new HarmonyMethod(typeof(Wave2RedHealthExposeData), nameof(PreQueueHealthEvent)) { priority = Priority.First });
                    patched++;
                }

                var gcTickM = AccessTools.DeclaredMethod(schedT, "GameComponentTick");
                if (gcTickM != null && schedulerLastTickField != null)
                {
                    MpCompat.harmony.Patch(gcTickM, prefix: new HarmonyMethod(typeof(Wave2RedHealthExposeData), nameof(PreSchedulerTick)) { priority = Priority.First });
                    patched++;
                }

                var updSchedM = AccessTools.DeclaredMethod(schedT, "UpdateSchedule", new[] { typeof(int) });
                if (updSchedM != null && scheduleDictField != null && eventHealthCompField != null && eventNameField != null)
                {
                    MpCompat.harmony.Patch(updSchedM, prefix: new HarmonyMethod(typeof(Wave2RedHealthExposeData), nameof(PreUpdateSchedule)) { priority = Priority.First });
                    patched++;
                }

                Log.Message($"{Wave2Helpers.Tag}RedHealth: patched {patched}/3 sites (ExposeData exact tick, lastTick T+1 fix, deterministic schedule order).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "RedHealth patch failed: " + ex);
            }
        }

        private static bool PreQueueHealthEvent(object __instance, string name, int time)
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.LoadingVars || __instance == null)
                return true;

            var schedInst = schedulerInstField.GetValue(null);
            var schedule = schedInst == null ? null : scheduleDictField.GetValue(schedInst) as IDictionary;
            var queued = queuedEventsField.GetValue(__instance) as IList;
            if (schedule == null || queued == null)
                return true;

            object item = healthEventCtor.Invoke(new object[] { __instance, name, time });

            for (int i = queued.Count - 1; i >= 0; i--)
            {
                var existing = queued[i];
                if (existing != null && string.Equals(eventNameField.GetValue(existing) as string, name, StringComparison.Ordinal))
                    queued.RemoveAt(i);
            }
            queued.Add(item);

            if (!schedule.Contains(time))
                schedule[time] = Activator.CreateInstance(listHealthEventType);
            ((IList)schedule[time]).Add(item);
            return false;
        }

        private static void PreSchedulerTick(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || schedulerLastTickField == null)
                return;
            if (schedulerLastTickField.GetValue(__instance) == null)
                schedulerLastTickField.SetValue(__instance, (int?)(Find.TickManager.TicksGame - 1));
        }

        private static void PreUpdateSchedule(object __instance, int currentTick)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            var schedule = scheduleDictField.GetValue(__instance) as IDictionary;
            if (schedule == null || !schedule.Contains(currentTick))
                return;
            var bucket = schedule[currentTick] as IList;
            if (bucket == null || bucket.Count <= 1)
                return;

            var sorted = new List<object>(bucket.Count);
            for (int i = 0; i < bucket.Count; i++) sorted.Add(bucket[i]);
            sorted.Sort((a, b) =>
            {
                var ha = a == null ? null : eventHealthCompField.GetValue(a) as Hediff;
                var hb = b == null ? null : eventHealthCompField.GetValue(b) as Hediff;
                int idA = ha?.pawn != null ? ha.pawn.thingIDNumber : int.MaxValue;
                int idB = hb?.pawn != null ? hb.pawn.thingIDNumber : int.MaxValue;
                int cmp = idA.CompareTo(idB);
                if (cmp != 0) return cmp;
                string na = a == null ? string.Empty : (eventNameField.GetValue(a) as string ?? string.Empty);
                string nb = b == null ? string.Empty : (eventNameField.GetValue(b) as string ?? string.Empty);
                return string.CompareOrdinal(na, nb);
            });
            bucket.Clear();
            for (int i = 0; i < sorted.Count; i++) bucket.Add(sorted[i]);
        }
    }

    // 21. owlchemist.toggleableoverlays (Desync-10): WriteSettings mutates def.graphic.color.a without updating def.graphicData.color.a,
    //     forcing GraphicColoredFor -> Graphic.Shader -> Graphic_Random.MatSingle on cold blueprints during sim ticks.
    [MpCompatFor("owlchemist.toggleableoverlays")]
    public class Wave2ToggleableOverlays
    {
        public Wave2ToggleableOverlays(ModContentPack mod)
        {
            try
            {
                var modT = AccessTools.TypeByName("ToggleableOverlays.Mod_ToggleableOverlays");
                var writeM = modT == null ? null : AccessTools.DeclaredMethod(modT, "WriteSettings");
                if (writeM == null)
                {
                    Log.Warning(Wave2Helpers.Tag + "ToggleableOverlays: Mod_ToggleableOverlays.WriteSettings not found, skipped.");
                    return;
                }
                MpCompat.harmony.Patch(writeM, postfix: new HarmonyMethod(typeof(Wave2ToggleableOverlays), nameof(PostWriteSettings)));
                LongEventHandler.ExecuteWhenFinished(SyncBlueprintGraphicDataAlpha);
                Log.Message(Wave2Helpers.Tag + "ToggleableOverlays: synced blueprint graphicData.color.a with graphic.color.a.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "ToggleableOverlays patch failed: " + ex);
            }
        }

        private static void PostWriteSettings()
        {
            SyncBlueprintGraphicDataAlpha();
        }

        private static void SyncBlueprintGraphicDataAlpha()
        {
            var defs = DefDatabase<ThingDef>.AllDefsListForReading;
            if (defs == null) return;
            for (int i = 0; i < defs.Count; i++)
            {
                var def = defs[i];
                if (def != null && def.IsBlueprint && !def.IsFrame && def.graphic != null && def.graphicData != null)
                    def.graphicData.color.a = def.graphic.color.a;
            }
        }
    }

    // 22. meathax.showmeyourtools (Desync-10 bonus audit): JobEffects gates unguarded Rand.Range calls behind GenView.ShouldSpawnMotesAt
    //     inside sim-tick and render hooks (pure visual flecks/tool animations).
    [MpCompatFor("meathax.showmeyourtools")]
    public class Wave2JobEffects
    {
        public Wave2JobEffects(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var targets = new[]
                {
                    ("JobEffects.CompletionBurst", "Spawn"),
                    ("JobEffects.EffectsUtil", "QualityBurst"),
                    ("JobEffects.EffectsUtil", "PlantBurst"),
                    ("JobEffects.EffectsUtil", "ResearchBurst"),
                    ("JobEffects.EffectsUtil", "EffortPuff"),
                    ("JobEffects.ToolAnimator", "SpawnTreeFallLeaves"),
                    ("JobEffects.Patch_PawnRenderer_RenderPawnAt", "Postfix"),
                };
                foreach (var (typeName, methodName) in targets)
                {
                    var t = AccessTools.TypeByName(typeName);
                    var m = t == null ? null : AccessTools.DeclaredMethod(t, methodName);
                    if (m != null && Track2SMF.PatchPushPopRandMp(m, $"JobEffects {typeName}:{methodName}"))
                        patched++;
                }
                Log.Message($"{Wave2Helpers.Tag}ShowMeYourTools: isolated Rand in {patched}/{targets.Length} JobEffects visual hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2Helpers.Tag + "ShowMeYourTools patch failed: " + ex);
            }
        }
    }
}
