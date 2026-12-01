using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI.Group;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>Ritual Size Attenuation (delmaintweaks.ritualsizeattenuation, Steam 3262033797)</summary>
    /// <remarks>
    /// Fixes Desync #1 (69061):
    /// 1) The mod's 3 GetQualityFactor postfixes populate an unsaved UI-only assignmentToDataMap on whichever peer
    ///    opened Dialog_BeginRitual, and LordJob_Ritual_RitualFinished.Prefix promotes that map into ritualData.
    ///    Peers that did not open the ritual dialog have an empty assignmentToDataMap and fall back to vanilla quality.
    ///    Fix: in MP, GetQualityFactor postfixes compute previews locally without touching assignmentToDataMap,
    ///    Window_Overrides.Close is skipped, and RitualExtendedData is populated deterministically from simulation
    ///    state on every peer at ritual start (LordJob_Ritual.Notify_AddedToLord / LordToil_BestowingCeremony_Wait.StartRitual)
    ///    with fallback in RitualFinished / Count / QualityOffset / GetDesc for already-running rituals loaded from saves.
    /// 2) PopulationUtility.GetCurrentColonyPopulation() reads Find.CurrentMap; guarded in MP to use deterministic
    ///    colony population without camera state.
    /// 3) Mod.settings (uncapMode, requiredPopulationPercentage, bonusExponent, maximumBonusPercentage) are synced
    ///    across peers via a GameComponent + Scribe + Mod.WriteSettings sync method, restoring local values on
    ///    MemoryUtility.ClearAllMapsAndWorld.
    /// </remarks>
    [MpCompatFor("delmaintweaks.ritualsizeattenuation")]
    public class RitualAttenuationCompat
    {
        private const string LogPrefix = "[MPCompat - Ritual Attenuation] ";

        internal static volatile bool Active;

        // Rachek128.RitualAttenuation.Mod / Settings / UncapMode
        internal static Type modType;
        private static FieldInfo modSettingsField;
        private static Type uncapModeType;
        private static FieldInfo uncapModeField;
        private static FieldInfo requiredPopPctField;
        private static FieldInfo bonusExponentField;
        private static FieldInfo maxBonusPctField;

        // Local settings backup restored on ClearAllMapsAndWorld
        private static bool localBackupSaved;
        private static int localUncapMode;
        private static float localRequiredPopPct = 0.75f;
        private static float localBonusExponent = 2f;
        private static float localMaxBonusPct = 0.25f;

        // Rachek128.RitualAttenuation.RitualExtendedDataManager / Ref / Data
        private static PropertyInfo managerInstanceProp;
        private static FieldInfo managerRitualDataField;
        private static FastInvokeHandler managerGetForRitual;
        private static FastInvokeHandler managerGetForLord;

        private static ConstructorInfo dataRefRitualCtor;
        private static ConstructorInfo dataRefLordCtor;
        private static FieldInfo dataRefDataField;
        private static FieldInfo dataRefCompIndexField;

        private static Type extendedDataType;
        private static FieldInfo dataRequiredAttendanceField;
        private static FieldInfo dataScheduledAttendanceField;
        private static FieldInfo dataMaxQualityField;
        private static FieldInfo dataBaseAttendanceField;

        // Rachek128.RitualAttenuation.PopulationUtility / Tools
        private static FastInvokeHandler getBaseAttendanceFor;
        private static FastInvokeHandler getMaxAttendanceFor;
        private static FastInvokeHandler getScaledAttendanceFor;
        private static FastInvokeHandler getCurrentAttendanceFor;
        private static FastInvokeHandler getCurrentDrumsFor;
        private static FastInvokeHandler getBaseQualityFor;
        private static FastInvokeHandler evaluateQualityFor;
        private static FastInvokeHandler expectedOffsetDesc;
        private static FastInvokeHandler toolsGetRequiredParticipants;

        // RimWorld.LordJob_BestowingCeremony.outcome
        private static FieldInfo bestowingOutcomeField;
        // RimWorld.LordToil_BestowingCeremony_Wait.lord (inherited from LordToil)
        private static FieldInfo lordToilLordField;

        private static bool runtimeErrorLogged;

        public RitualAttenuationCompat(ModContentPack mod)
        {
            modType = AccessTools.TypeByName("Rachek128.RitualAttenuation.Mod");
            var settingsType = AccessTools.TypeByName("Rachek128.RitualAttenuation.Settings");
            uncapModeType = AccessTools.TypeByName("Rachek128.RitualAttenuation.UncapMode");
            var popUtilType = AccessTools.TypeByName("Rachek128.RitualAttenuation.PopulationUtility");
            var toolsType = AccessTools.TypeByName("Rachek128.RitualAttenuation.Tools");
            var managerType = AccessTools.TypeByName("Rachek128.RitualAttenuation.RitualExtendedDataManager");
            var dataRefType = AccessTools.TypeByName("Rachek128.RitualAttenuation.RitualExtendedDataRef");
            extendedDataType = AccessTools.TypeByName("Rachek128.RitualAttenuation.RitualExtendedData");

            if (modType == null || settingsType == null || uncapModeType == null || popUtilType == null
                || toolsType == null || managerType == null || dataRefType == null || extendedDataType == null)
            {
                Log.Error(LogPrefix + "core RitualAttenuation types not found, compat not installed");
                return;
            }

            modSettingsField = AccessTools.DeclaredField(modType, "settings");
            uncapModeField = AccessTools.DeclaredField(settingsType, "uncapMode");
            requiredPopPctField = AccessTools.DeclaredField(settingsType, "requiredPopulationPercentage");
            bonusExponentField = AccessTools.DeclaredField(settingsType, "bonusExponent");
            maxBonusPctField = AccessTools.DeclaredField(settingsType, "maximumBonusPercentage");

            managerInstanceProp = AccessTools.DeclaredProperty(managerType, "Instance");
            managerRitualDataField = AccessTools.DeclaredField(managerType, "ritualData");
            var getForRitualM = AccessTools.DeclaredMethod(managerType, "GetFor", new[] { typeof(LordJob_Ritual), typeof(RitualOutcomeComp_Quality) });
            var getForLordM = AccessTools.DeclaredMethod(managerType, "GetFor", new[] { typeof(Lord), typeof(RitualOutcomeComp_Quality) });

            dataRefRitualCtor = AccessTools.DeclaredConstructor(dataRefType, new[] { typeof(LordJob_Ritual), typeof(RitualOutcomeComp_Quality) });
            dataRefLordCtor = AccessTools.DeclaredConstructor(dataRefType, new[] { typeof(Lord), typeof(RitualOutcomeComp_Quality) });
            dataRefDataField = AccessTools.DeclaredField(dataRefType, "Data");
            dataRefCompIndexField = AccessTools.DeclaredField(dataRefType, "compIndex");

            dataRequiredAttendanceField = AccessTools.DeclaredField(extendedDataType, "RequiredAttendance");
            dataScheduledAttendanceField = AccessTools.DeclaredField(extendedDataType, "ScheduledAttendance");
            dataMaxQualityField = AccessTools.DeclaredField(extendedDataType, "MaxQuality");
            dataBaseAttendanceField = AccessTools.DeclaredField(extendedDataType, "BaseAttendance");

            var getBaseAttM = AccessTools.DeclaredMethod(popUtilType, "GetBaseAttendanceFor", new[] { typeof(RitualOutcomeComp_Quality) });
            var getMaxAttM = AccessTools.DeclaredMethod(popUtilType, "GetMaxAttendanceFor", new[] { typeof(RitualOutcomeComp_Quality) });
            var getScaledAttM = AccessTools.DeclaredMethod(popUtilType, "GetScaledAttendanceFor", new[] { typeof(RitualRoleAssignments), typeof(RitualOutcomeComp_Quality) });
            var getCurAttM = AccessTools.DeclaredMethod(popUtilType, "GetCurrentAttendanceFor", new[] { typeof(RitualRoleAssignments) });
            var getCurDrumsM = AccessTools.DeclaredMethod(popUtilType, "GetCurrentDrumsFor", new[] { typeof(TargetInfo), typeof(int) });
            var getBaseQualM = AccessTools.DeclaredMethod(popUtilType, "GetBaseQualityFor", new[] { typeof(RitualOutcomeComp_Quality) });
            var evalQualM = AccessTools.DeclaredMethod(popUtilType, "EvaluateQualityFor", new[] { extendedDataType, typeof(RitualOutcomeComp_Quality) });
            var getColonyPopM = AccessTools.DeclaredMethod(popUtilType, "GetCurrentColonyPopulation", Type.EmptyTypes);

            var expectedOffsetM = AccessTools.DeclaredMethod(toolsType, "ExpectedOffsetDesc", new[] { typeof(object), typeof(bool), typeof(float) });
            var toolsReqPartM = AccessTools.DeclaredMethod(toolsType, "GetRequiredParticipants", new[] { typeof(LordJob_Ritual), typeof(RitualOutcomeComp_ParticipantCount) });

            bestowingOutcomeField = AccessTools.DeclaredField(typeof(LordJob_BestowingCeremony), "outcome");
            lordToilLordField = AccessTools.Field(typeof(LordToil), "lord");

            if (modSettingsField == null || uncapModeField == null || requiredPopPctField == null
                || bonusExponentField == null || maxBonusPctField == null
                || managerInstanceProp == null || managerRitualDataField == null
                || getForRitualM == null || getForLordM == null
                || dataRefRitualCtor == null || dataRefLordCtor == null
                || dataRefDataField == null || dataRefCompIndexField == null
                || dataRequiredAttendanceField == null || dataScheduledAttendanceField == null
                || dataMaxQualityField == null || dataBaseAttendanceField == null
                || getBaseAttM == null || getMaxAttM == null || getScaledAttM == null
                || getCurAttM == null || getCurDrumsM == null || getBaseQualM == null
                || evalQualM == null || expectedOffsetM == null || toolsReqPartM == null)
            {
                Log.Error(LogPrefix + "required RitualAttenuation members missing, compat not installed");
                return;
            }

            managerGetForRitual = MethodInvoker.GetHandler(getForRitualM);
            managerGetForLord = MethodInvoker.GetHandler(getForLordM);
            getBaseAttendanceFor = MethodInvoker.GetHandler(getBaseAttM);
            getMaxAttendanceFor = MethodInvoker.GetHandler(getMaxAttM);
            getScaledAttendanceFor = MethodInvoker.GetHandler(getScaledAttM);
            getCurrentAttendanceFor = MethodInvoker.GetHandler(getCurAttM);
            getCurrentDrumsFor = MethodInvoker.GetHandler(getCurDrumsM);
            getBaseQualityFor = MethodInvoker.GetHandler(getBaseQualM);
            evaluateQualityFor = MethodInvoker.GetHandler(evalQualM);
            expectedOffsetDesc = MethodInvoker.GetHandler(expectedOffsetM);
            toolsGetRequiredParticipants = MethodInvoker.GetHandler(toolsReqPartM);

            var h = MpCompat.harmony;
            var self = typeof(RitualAttenuationCompat);

            // 1. UI preview postfixes: keep preview accurate in MP without mutating unsaved assignmentToDataMap.
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_ParticipantCount_GetQualityFactor", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreParticipantCountGetQualityFactor)) { priority = Priority.First });
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_NumParticipantsWithTag_GetQualityFactor", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreNumParticipantsWithTagGetQualityFactor)) { priority = Priority.First });
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_NumPlayedDrums_GetQualityFactor", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreNumPlayedDrumsGetQualityFactor)) { priority = Priority.First });

            // Never let closing Dialog_BeginRitual promote UI-only assignmentToDataMap in MP.
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.Window_Overrides", "Close",
                prefix: new HarmonyMethod(self, nameof(SkipInMp)) { priority = Priority.First });

            // 2. Deterministic simulation population at ritual start + fallbacks on RitualFinished / Count / QualityOffset / GetDesc.
            var notifyAdded = AccessTools.DeclaredMethod(typeof(LordJob_Ritual), nameof(LordJob_Ritual.Notify_AddedToLord));
            if (notifyAdded != null)
                h.Patch(notifyAdded, postfix: new HarmonyMethod(self, nameof(PostRitualNotifyAddedToLord)));

            var startBestowing = AccessTools.DeclaredMethod(typeof(LordToil_BestowingCeremony_Wait), "StartRitual");
            if (startBestowing != null)
                h.Patch(startBestowing, postfix: new HarmonyMethod(self, nameof(PostBestowingStartRitual)));

            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.LordJob_Ritual_RitualFinished", "Prefix",
                prefix: new HarmonyMethod(self, nameof(PreRitualFinishedPatch)) { priority = Priority.First });

            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_ParticipantCount_Count", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreCompSimCallback)) { priority = Priority.First });
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_NumParticipantsWithTag_Count", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreCompSimCallback)) { priority = Priority.First });
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_NumPlayedDrums_Count", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreCompSimCallback)) { priority = Priority.First });
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_Quality_QualityOffset", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreCompSimCallback)) { priority = Priority.First });
            PatchRequired(h, "Rachek128.RitualAttenuation.Patches.RitualOutcomeComp_Quality_GetDesc", "Postfix",
                prefix: new HarmonyMethod(self, nameof(PreCompSimCallback)) { priority = Priority.First });

            // 3. Guard PopulationUtility.GetCurrentColonyPopulation() against Find.CurrentMap in MP.
            if (getColonyPopM != null)
                h.Patch(getColonyPopM, prefix: new HarmonyMethod(self, nameof(PreGetCurrentColonyPopulation)) { priority = Priority.First });

            // 4. Host-sync Mod.settings and restore local settings on ClearAllMapsAndWorld.
            h.Patch(AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings)),
                postfix: new HarmonyMethod(self, nameof(PostWriteSettings)));
            h.Patch(AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)),
                prefix: new HarmonyMethod(self, nameof(PreClearAllMapsAndWorld)));
            MP.RegisterSyncMethod(self, nameof(SyncedSetSettings));

            Active = true;
            Log.Message(LogPrefix + "deterministic ritual extended data, CurrentMap guard, and synced mod settings active (Desync #1 / 69061 fix)");
        }

        private static void PatchRequired(Harmony h, string typeName, string methodName, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            var type = AccessTools.TypeByName(typeName);
            var method = type == null ? null : AccessTools.DeclaredMethod(type, methodName);
            if (method == null)
            {
                Log.Warning($"{LogPrefix}target {typeName}:{methodName} not found, skipped");
                return;
            }
            h.Patch(method, prefix: prefix, postfix: postfix);
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        #region UI preview without mutating assignmentToDataMap

        private static bool PreParticipantCountGetQualityFactor(
            RitualOutcomeComp_ParticipantCount __0,
            RitualRoleAssignments __1,
            ref QualityFactor __2)
        {
            if (!MP.IsInMultiplayer)
                return true;
            ComputeParticipantPreview(__0, __1, __2);
            return false;
        }

        private static bool PreNumParticipantsWithTagGetQualityFactor(
            RitualOutcomeComp_NumParticipantsWithTag __0,
            RitualRoleAssignments __1,
            ref QualityFactor __2)
        {
            if (!MP.IsInMultiplayer)
                return true;
            ComputeParticipantPreview(__0, __1, __2);
            return false;
        }

        private static bool PreNumPlayedDrumsGetQualityFactor(
            RitualOutcomeComp_NumPlayedDrums __0,
            TargetInfo __1,
            RitualRoleAssignments __2,
            ref QualityFactor __3)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (__0 == null || __2 == null || __3 == null)
                return false;

            try
            {
                EnsureSyncedSettingsApplied();
                int scaled = (int)getScaledAttendanceFor(null, __2, __0);
                int baseAtt = (int)getBaseAttendanceFor(null, __0);
                int required = Math.Max(1, Math.Min(scaled, baseAtt));
                int drums = __1.Map != null ? (int)getCurrentDrumsFor(null, __1, __0.maxDistance) : 0;
                int scheduled = Math.Min(drums, required);
                float maxQuality = (float)getBaseQualityFor(null, __0);

                object data = CreateExtendedData(required, scheduled, maxQuality, baseAtt);
                ApplyPreviewToQualityFactor(__0, data, scheduled, required, __3);
            }
            catch (Exception e)
            {
                LogRuntimeOnce("PreNumPlayedDrumsGetQualityFactor", e);
            }
            return false;
        }

        private static void ComputeParticipantPreview(RitualOutcomeComp_Quality comp, RitualRoleAssignments assignments, QualityFactor factor)
        {
            if (comp == null || assignments == null || factor == null)
                return;

            try
            {
                EnsureSyncedSettingsApplied();
                int required = (int)getScaledAttendanceFor(null, assignments, comp);
                int baseAtt = (int)getBaseAttendanceFor(null, comp);
                float maxQuality = (float)getBaseQualityFor(null, comp);
                int scheduled = (int)getCurrentAttendanceFor(null, assignments);

                object data = CreateExtendedData(required, scheduled, maxQuality, baseAtt);
                ApplyPreviewToQualityFactor(comp, data, scheduled, required, factor);
            }
            catch (Exception e)
            {
                LogRuntimeOnce("ComputeParticipantPreview", e);
            }
        }

        private static void ApplyPreviewToQualityFactor(RitualOutcomeComp_Quality comp, object data, int scheduled, int required, QualityFactor factor)
        {
            float quality = (float)evaluateQualityFor(null, data, comp);
            factor.count = $"{scheduled} / {required}";
            factor.quality = quality;
            factor.positive = quality > 0f;
            factor.qualityChange = (string)expectedOffsetDesc(null, comp, factor.positive, quality);
        }

        #endregion

        #region Deterministic simulation population

        private static void PostRitualNotifyAddedToLord(LordJob_Ritual __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __instance is LordJob_BestowingCeremony)
                return;
            EnsureRitualExtendedData(__instance);
        }

        private static void PostBestowingStartRitual(LordToil_BestowingCeremony_Wait __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            var lord = lordToilLordField?.GetValue(__instance) as Lord;
            if (lord?.LordJob is LordJob_BestowingCeremony bestowing)
                EnsureRitualExtendedData(bestowing);
        }

        // Prefix on Rachek128.RitualAttenuation.Patches.LordJob_Ritual_RitualFinished.Prefix(LordJob_Ritual __instance)
        private static bool PreRitualFinishedPatch(LordJob_Ritual __0)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (__0 != null)
                EnsureRitualExtendedData(__0);
            // Never read UI-only assignmentToDataMap in MP.
            return false;
        }

        // Prefix on *_Count.Postfix / QualityOffset.Postfix / GetDesc.Postfix: (__0 = comp, __1 = ritual)
        private static void PreCompSimCallback(RitualOutcomeComp_Quality __0, LordJob_Ritual __1)
        {
            if (!MP.IsInMultiplayer || __0 == null || __1 == null)
                return;
            EnsureRitualExtendedDataForComp(__1, __0);
        }

        private static bool IsAttenuatedComp(RitualOutcomeComp_Quality comp)
            => comp is RitualOutcomeComp_ParticipantCount
               || comp is RitualOutcomeComp_NumParticipantsWithTag
               || comp is RitualOutcomeComp_NumPlayedDrums;

        private static void EnsureRitualExtendedData(LordJob_Ritual ritual)
        {
            if (!Active || ritual == null || ritual.lord == null)
                return;

            try
            {
                EnsureSyncedSettingsApplied();
                if (ritual is LordJob_BestowingCeremony bestowing)
                {
                    var outcome = bestowingOutcomeField?.GetValue(bestowing) as RitualOutcomeEffectWorker;
                    var comps = outcome?.def?.comps;
                    if (comps == null)
                        return;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        if (comps[i] is RitualOutcomeComp_Quality q && IsAttenuatedComp(q))
                            EnsureRitualExtendedDataForComp(bestowing, q);
                    }
                    return;
                }

                var ritualComps = ritual.Ritual?.outcomeEffect?.def?.comps;
                if (ritualComps == null)
                    return;
                for (int i = 0; i < ritualComps.Count; i++)
                {
                    if (ritualComps[i] is RitualOutcomeComp_Quality q && IsAttenuatedComp(q))
                        EnsureRitualExtendedDataForComp(ritual, q);
                }
            }
            catch (Exception e)
            {
                LogRuntimeOnce("EnsureRitualExtendedData", e);
            }
        }

        private static void EnsureRitualExtendedDataForComp(LordJob_Ritual ritual, RitualOutcomeComp_Quality comp)
        {
            if (!Active || ritual == null || comp == null || ritual.lord == null || !IsAttenuatedComp(comp))
                return;

            try
            {
                bool isBestowing = ritual is LordJob_BestowingCeremony;
                if (isBestowing)
                {
                    var outcome = bestowingOutcomeField?.GetValue(ritual) as RitualOutcomeEffectWorker;
                    if (outcome?.def?.comps == null || !outcome.def.comps.Contains(comp))
                        return;
                }
                else
                {
                    var comps = ritual.Ritual?.outcomeEffect?.def?.comps;
                    if (comps == null || !comps.Contains(comp))
                        return;
                }

                // RitualOutcomeComp_NumParticipantsWithTag_Count iterates ritual.assignments.Participants without null check.
                if (comp is RitualOutcomeComp_NumParticipantsWithTag && ritual.assignments == null)
                    return;

                object mgr = managerInstanceProp.GetValue(null);
                if (mgr == null)
                    return;

                if (managerRitualDataField.GetValue(mgr) == null)
                    managerRitualDataField.SetValue(mgr, Activator.CreateInstance(managerRitualDataField.FieldType));

                EnsureSyncedSettingsApplied();

                object existing = managerGetForRitual(mgr, ritual, comp) ?? managerGetForLord(mgr, ritual.lord, comp);
                if (existing != null)
                {
                    if (dataRefDataField.GetValue(existing) == null)
                        dataRefDataField.SetValue(existing, ComputeSimExtendedData(ritual, comp));
                    return;
                }

                object data = ComputeSimExtendedData(ritual, comp);
                if (data == null)
                    return;

                object dataRef = isBestowing
                    ? dataRefLordCtor.Invoke(new object[] { ritual.lord, comp })
                    : dataRefRitualCtor.Invoke(new object[] { ritual, comp });

                if ((int)dataRefCompIndexField.GetValue(dataRef) < 0)
                    return;

                dataRefDataField.SetValue(dataRef, data);
                if (managerRitualDataField.GetValue(mgr) is IList list)
                    list.Add(dataRef);
            }
            catch (Exception e)
            {
                LogRuntimeOnce("EnsureRitualExtendedDataForComp", e);
            }
        }

        private static object ComputeSimExtendedData(LordJob_Ritual ritual, RitualOutcomeComp_Quality comp)
        {
            int baseAtt = (int)getBaseAttendanceFor(null, comp);
            float maxQuality = (float)getBaseQualityFor(null, comp);

            if (ritual.assignments != null)
            {
                int scaled = (int)getScaledAttendanceFor(null, ritual.assignments, comp);
                if (comp is RitualOutcomeComp_NumPlayedDrums drums)
                {
                    int required = Math.Max(1, Math.Min(scaled, baseAtt));
                    int curDrums = ritual.selectedTarget.Map != null
                        ? (int)getCurrentDrumsFor(null, ritual.selectedTarget, drums.maxDistance)
                        : 0;
                    int scheduled = Math.Min(curDrums, required);
                    return CreateExtendedData(required, scheduled, maxQuality, baseAtt);
                }

                int curAtt = (int)getCurrentAttendanceFor(null, ritual.assignments);
                return CreateExtendedData(scaled, curAtt, maxQuality, baseAtt);
            }

            // Bestowing ceremony (or custom LordJob_Ritual with null assignments)
            if (comp is RitualOutcomeComp_ParticipantCount pc)
            {
                int rawReq = (int)toolsGetRequiredParticipants(null, ritual, pc);
                int maxAtt = (int)getMaxAttendanceFor(null, comp);
                int required = baseAtt <= 0 ? 0 : Math.Max(0, Math.Min(rawReq, maxAtt));
                int scheduled = ritual is LordJob_BestowingCeremony b
                    ? (b.colonistParticipants?.Count ?? 0)
                    : CountEnumerable(ritual.PawnsToCountTowardsPresence);
                return CreateExtendedData(required, scheduled, maxQuality, baseAtt);
            }

            if (comp is RitualOutcomeComp_NumPlayedDrums drumsComp)
            {
                int count = CountEnumerable(ritual.PawnsToCountTowardsPresence);
                int maxAtt = (int)getMaxAttendanceFor(null, comp);
                float pct = GetCurrentRequiredPopPct();
                int scaled = baseAtt <= 0 ? 0 : Math.Max(0, Math.Min(UnityEngine.Mathf.CeilToInt(count * pct), maxAtt));
                int required = Math.Max(1, Math.Min(scaled, baseAtt));
                TargetInfo target = ritual is LordJob_BestowingCeremony b && b.Map != null
                    ? b.targetSpot.ToTargetInfo(b.Map)
                    : ritual.selectedTarget;
                int curDrums = target.Map != null
                    ? (int)getCurrentDrumsFor(null, target, drumsComp.maxDistance)
                    : 0;
                int scheduled = Math.Min(curDrums, required);
                return CreateExtendedData(required, scheduled, maxQuality, baseAtt);
            }

            return null;
        }

        private static object CreateExtendedData(int required, int scheduled, float maxQuality, int baseAtt)
        {
            object data = Activator.CreateInstance(extendedDataType);
            dataRequiredAttendanceField.SetValue(data, required);
            dataScheduledAttendanceField.SetValue(data, scheduled);
            dataMaxQualityField.SetValue(data, maxQuality);
            dataBaseAttendanceField.SetValue(data, baseAtt);
            return data;
        }

        private static int CountEnumerable(System.Collections.Generic.IEnumerable<Pawn> pawns)
        {
            if (pawns == null)
                return 0;
            int n = 0;
            foreach (var _ in pawns)
                n++;
            return n;
        }

        #endregion

        #region PopulationUtility.GetCurrentColonyPopulation deterministic guard

        private static bool PreGetCurrentColonyPopulation(ref int __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            Map home = Find.AnyPlayerHomeMap;
            if (home?.mapPawns != null)
            {
                __result = home.mapPawns.ColonistCount;
                return false;
            }

            var colonists = PawnsFinder.AllMaps_FreeColonists;
            __result = colonists?.Count ?? 0;
            return false;
        }

        #endregion

        #region Host-synced settings & restore on ClearAllMapsAndWorld

        internal static bool TryReadLocalSettings(out int uncapMode, out float reqPopPct, out float bonusExp, out float maxBonusPct)
        {
            object s = modSettingsField?.GetValue(null);
            if (s == null)
            {
                uncapMode = 0;
                reqPopPct = 0.75f;
                bonusExp = 2f;
                maxBonusPct = 0.25f;
                return false;
            }
            uncapMode = Convert.ToInt32(uncapModeField.GetValue(s));
            reqPopPct = (float)requiredPopPctField.GetValue(s);
            bonusExp = (float)bonusExponentField.GetValue(s);
            maxBonusPct = (float)maxBonusPctField.GetValue(s);
            return true;
        }

        private static float GetCurrentRequiredPopPct()
        {
            object s = modSettingsField?.GetValue(null);
            return s != null ? (float)requiredPopPctField.GetValue(s) : 0.75f;
        }

        internal static void ApplyToModSettings(int uncapMode, float reqPopPct, float bonusExp, float maxBonusPct)
        {
            object s = modSettingsField?.GetValue(null);
            if (s == null)
                return;

            if (!localBackupSaved)
            {
                localUncapMode = Convert.ToInt32(uncapModeField.GetValue(s));
                localRequiredPopPct = (float)requiredPopPctField.GetValue(s);
                localBonusExponent = (float)bonusExponentField.GetValue(s);
                localMaxBonusPct = (float)maxBonusPctField.GetValue(s);
                localBackupSaved = true;
            }

            uncapModeField.SetValue(s, Enum.ToObject(uncapModeType, uncapMode));
            requiredPopPctField.SetValue(s, reqPopPct);
            bonusExponentField.SetValue(s, bonusExp);
            maxBonusPctField.SetValue(s, maxBonusPct);
        }

        internal static void EnsureSyncedSettingsApplied()
        {
            if (!Active || !MP.IsInMultiplayer)
                return;
            var synced = RitualAttenuationSyncedSettings.Instance;
            if (synced != null && synced.captured)
                ApplyToModSettings(synced.uncapMode, synced.requiredPopulationPercentage, synced.bonusExponent, synced.maximumBonusPercentage);
        }

        private static void PreClearAllMapsAndWorld()
        {
            RitualAttenuationSyncedSettings.Instance = null;
            if (!localBackupSaved)
                return;

            try
            {
                object s = modSettingsField?.GetValue(null);
                if (s != null)
                {
                    uncapModeField.SetValue(s, Enum.ToObject(uncapModeType, localUncapMode));
                    requiredPopPctField.SetValue(s, localRequiredPopPct);
                    bonusExponentField.SetValue(s, localBonusExponent);
                    maxBonusPctField.SetValue(s, localMaxBonusPct);
                }
            }
            catch (Exception e)
            {
                LogRuntimeOnce("PreClearAllMapsAndWorld", e);
            }
            finally
            {
                localBackupSaved = false;
            }
        }

        private static void PostWriteSettings(Mod __instance)
        {
            try
            {
                if (!Active || Current.Game == null || __instance == null || __instance.GetType() != modType)
                    return;

                if (!TryReadLocalSettings(out int uncap, out float reqPop, out float bonusExp, out float maxBonus))
                    return;

                var synced = RitualAttenuationSyncedSettings.Instance;
                if (!MP.IsInMultiplayer)
                {
                    synced?.CaptureLocal();
                    return;
                }

                // Player intentionally saved new local settings in MP: update this peer's local backup too.
                localUncapMode = uncap;
                localRequiredPopPct = reqPop;
                localBonusExponent = bonusExp;
                localMaxBonusPct = maxBonus;
                localBackupSaved = true;

                if (!MP.InInterface || synced == null)
                    return;

                if (synced.captured
                    && synced.uncapMode == uncap
                    && synced.requiredPopulationPercentage == reqPop
                    && synced.bonusExponent == bonusExp
                    && synced.maximumBonusPercentage == maxBonus)
                {
                    return;
                }

                SyncedSetSettings(uncap, reqPop, bonusExp, maxBonus);
            }
            catch (Exception e)
            {
                LogRuntimeOnce("PostWriteSettings", e);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncedSetSettings(int uncapMode, float reqPopPct, float bonusExp, float maxBonusPct)
        {
            var synced = RitualAttenuationSyncedSettings.Instance;
            if (synced == null)
                return;

            synced.uncapMode = uncapMode;
            synced.requiredPopulationPercentage = reqPopPct;
            synced.bonusExponent = bonusExp;
            synced.maximumBonusPercentage = maxBonusPct;
            synced.captured = true;
            ApplyToModSettings(uncapMode, reqPopPct, bonusExp, maxBonusPct);
        }

        private static void LogRuntimeOnce(string context, Exception e)
        {
            if (runtimeErrorLogged)
                return;
            runtimeErrorLogged = true;
            Log.Error($"{LogPrefix}{context} failed: {e}");
        }

        #endregion
    }

    /// <summary>Host-synced Ritual Size Attenuation settings stored with the save (Desync #1 / 69061). Inert unless active.</summary>
    public class RitualAttenuationSyncedSettings : GameComponent
    {
        public static RitualAttenuationSyncedSettings Instance;

        public bool captured;
        public int uncapMode;
        public float requiredPopulationPercentage = 0.75f;
        public float bonusExponent = 2f;
        public float maximumBonusPercentage = 0.25f;

        public RitualAttenuationSyncedSettings(Game game) { }

        public void CaptureLocal()
        {
            if (!RitualAttenuationCompat.TryReadLocalSettings(out int u, out float r, out float b, out float m))
                return;
            uncapMode = u;
            requiredPopulationPercentage = r;
            bonusExponent = b;
            maximumBonusPercentage = m;
            captured = true;
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            Instance = this;
            if (!RitualAttenuationCompat.Active)
                return;

            if (!MP.IsInMultiplayer || (!captured && MP.IsHosting))
            {
                CaptureLocal();
            }
            else if (!captured)
            {
                captured = true;
                Log.Message("[MPCompat - Ritual Attenuation] no saved settings in this MP save, using mod defaults on every peer");
            }

            if (MP.IsInMultiplayer && captured)
                RitualAttenuationCompat.ApplyToModSettings(uncapMode, requiredPopulationPercentage, bonusExponent, maximumBonusPercentage);
        }

        public override void ExposeData()
        {
            base.ExposeData();
            if (!RitualAttenuationCompat.Active)
                return;

            Scribe_Values.Look(ref captured, "captured", false, true);
            Scribe_Values.Look(ref uncapMode, "uncapMode", 0, true);
            Scribe_Values.Look(ref requiredPopulationPercentage, "requiredPopulationPercentage", 0.75f, true);
            Scribe_Values.Look(ref bonusExponent, "bonusExponent", 2f, true);
            Scribe_Values.Look(ref maximumBonusPercentage, "maximumBonusPercentage", 0.25f, true);
        }
    }
}
