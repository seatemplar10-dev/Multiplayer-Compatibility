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
using Verse;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Psycasts² (Psycast Synergies, astryl.psycasts) multiplayer compatibility.
    /// Complements FullN2PsycastSynergies (aura toggle gizmo) and AuditPackFixes (ExposeData prune).
    ///
    /// Fixes:
    /// 1. OnGUI / InInterface state mutations (root cause of Desync 392671):
    ///    - Blocks SetLevel during MP.InInterface (Patch_DrawAbility previously wrote levels on tab open -> Host-only PS_PsychicResonance hediff).
    ///    - Blocks GetSpec(pawn, create: true) and GetMed(pawn, create: true) from inserting into shared dictionaries during MP.InInterface,
    ///      returning ephemeral instances for UI read-only display instead (mapped via ConditionalWeakTable back to Pawn for UI callbacks).
    ///    - Blocks ChargeStore.Current from mutating ChargeStore.store via GetOrInit during MP.InInterface (Patch_ChargeGizmo).
    /// 2. Deterministic backfill & iteration order:
    ///    - Deterministically initializes learned psycasts to level 1 in CompAbilities.GiveAbility postfix, FinalizeInit postfix,
    ///      and SyncPsycastHediffs prefix (sorted by pawn.thingIDNumber & defName) so both peers stay in lockstep from tick 0.
    ///    - Replaces Dictionary.Keys iteration in SyncPsycastHediffs with thingIDNumber-sorted iteration.
    /// 3. Pure-visual RNG isolation:
    ///    - Wraps HediffComp_AscensionFx.EmitFlecks in MP-gated Rand.PushState/PopState.
    /// 4. Syncs all unsynced PsycastSynergies UI actions:
    ///    - Ability investment (Patch_DrawAbility Shift-click & Dialog_ConfirmInvest): atomic SyncInvestAbility (avoids double SpentPoints + unsynced AddLevel).
    ///    - Constellation specializations (Window_Specializations.Apply & RespecAll): server-revalidated SyncSpecApply & SyncSpecRespec.
    ///    - Psycast tab respec buttons (Patch_PsycastTabRespec.SkillRespec & CardRespec).
    ///    - Default meditation focus (ModernUIBridge.SetFocus & CompSchoolFocus.OpenMenuFor) and Pilgrim style dropdown.
    ///    - Forced meditation (ForcedMeditation.Start & Stop).
    ///    - Awakening card picker (Window_Awakening Confirm/ForgoForPoints/DeferReroll/Redeal/PostClose, Alert_PendingCardPick, MainTabWindow_Psycasters.ReopenPick),
    ///      with multifaction non-owner popup filtering and redeal-epoch deduplication.
    /// 5. Static cache cleanup on FinalizeInit and MP stop.
    /// </summary>
    [MpCompatFor("astryl.psycasts")]
    public class PsycastSynergiesCompat
    {
        private const string LogPrefix = "[MPCompat - PsycastSynergies] ";

        private const int AwakenActionConfirm = 0;
        private const int AwakenActionForgo = 1;
        private const int AwakenActionDefer = 2;
        private const int AwakenActionRedeal = 3;
        private const int AwakenActionDismiss = 4;

        // Cached reflected types
        private static Type gcType;
        private static Type specDataType;
        private static Type medDataType;
        private static Type specsType;
        private static Type specType;
        private static Type perfCacheType;
        private static Type ascensionType;
        private static Type skillSystemType;
        private static Type skillFxType;
        private static Type chargeStoreType;
        private static Type castScalingType;
        private static Type meditationSystemType;
        private static Type enlightenmentTierType;
        private static Type psycastUtilityType;
        private static Type abilityDefType;
        private static Type pathDefType;
        private static Type psycastExtType;
        private static Type compAbilitiesType;
        private static Type hediffPsycastsType;
        private static Type windowSpecType;
        private static Type windowAwakeningType;
        private static Type patchRespecType;
        private static Type patchDrawAbilityType;
        private static Type dialogInvestType;
        private static Type compSchoolFocusType;
        private static Type modernUiBridgeType;
        private static Type forcedMedType;
        private static Type alertPendingType;
        private static Type rosterTabType;
        private static Type rosterCacheType;

        // GameComponent_PsycastSynergies handles
        private static PropertyInfo gcInstanceProp;
        private static FieldInfo gcCachedInstanceField;
        private static FieldInfo gcCachedGameField;
        private static FieldInfo gcLevelsField;
        private static FieldInfo gcSpecsField;
        private static FieldInfo gcMedDataField;
        private static FieldInfo gcSyncSeenField;
        private static MethodInfo gcGetSpecMethod;
        private static MethodInfo gcGetMedMethod;
        private static MethodInfo gcGetLevelMethod;
        private static MethodInfo gcSetLevelMethod;
        private static MethodInfo gcAddLevelMethod;
        private static MethodInfo gcHandleHediffsMethod;

        // SpecData & Spec handles
        private static FieldInfo specOwnedField;
        private static FieldInfo specPointsField;
        private static FieldInfo specMasteryField;
        private static FieldInfo specDisciplineField;
        private static FieldInfo specAttuneField;
        private static MethodInfo specsGetMethod;
        private static FieldInfo specCostField;
        private static FieldInfo specPrereqsField;
        private static FieldInfo specAnyPrereqField;
        private static FieldInfo specExclusiveField;
        private static MethodInfo perfCacheBumpMethod;
        private static MethodInfo ascensionSyncMethod;

        // MeditationData handles
        private static FieldInfo medDefaultFocusField;
        private static FieldInfo medPilgrimStyleField;
        private static FieldInfo medPendingPickField;
        private static FieldInfo medRerollCountField;
        private static FieldInfo medRedealsField;
        private static FieldInfo medCardPathsField;

        // VEF / VPE handles
        private static PropertyInfo compLearnedProp;
        private static FieldInfo abilityDefField;
        private static MethodInfo psycastsGetterMethod;
        private static FieldInfo hediffPointsField;
        private static MethodInfo hediffSpentPointsMethod;
        private static MethodInfo hediffUnlockPathMethod;
        private static FieldInfo hediffUnlockedPathsField;
        private static MethodInfo getModExtensionGeneric;
        private static MethodInfo getPsycastExtMethod;

        // SkillSystem / SkillFx / ChargeStore / CastScaling handles
        private static MethodInfo skillMaxLevelMethod;
        private static MethodInfo skillFxOnInvestMethod;
        private static FieldInfo chargeStoreDictField;
        private static FieldInfo chargeEntryChargesField;
        private static FieldInfo castScalingDepthField;
        private static FieldInfo castScalingSensPawnField;
        private static FieldInfo castScalingSensFactorField;

        // Window_Specializations handles
        private static FieldInfo winSpecPawnField;
        private static FieldInfo winSpecPendingField;
        private static FieldInfo winSpecPendMasteryField;
        private static FieldInfo winSpecPendDisciplineField;
        private static FieldInfo winSpecPendAttuneField;

        // Window_Awakening / MeditationSystem / EnlightenmentTier / Alert / Roster handles
        private static FieldInfo winAwakenPawnField;
        private static FieldInfo winAwakenOptionsField;
        private static FieldInfo winAwakenTierField;
        private static FieldInfo winAwakenChosenField;
        private static FieldInfo winAwakenResolvedField;
        private static FieldInfo winAwakenRedealPawnIdField;
        private static FieldInfo medSysShowingForIdField;
        private static MethodInfo medSysOpenPickMethod;
        private static MethodInfo medSysShowNextPickMethod;
        private static MethodInfo medSysNotePickClosedMethod;
        private static MethodInfo medSysResetPickQueueMethod;
        private static MethodInfo medSysRepairStrippedMethod;
        private static MethodInfo tierSetTierMethod;
        private static MethodInfo rosterInvalidateMethod;
        private static FieldInfo alertPendingListField;

        // Patch_PsycastTabRespec handles
        private static MethodInfo respecSkillMethod;
        private static MethodInfo respecCardMethod;
        private static FieldInfo pilgrimClosureStyleField;
        private static FieldInfo pilgrimClosureMedField;
        private static FieldInfo pilgrimClosureParentField;

        // ForcedMeditation.Active handle for MP stop cleanup
        private static FieldInfo forcedMedActiveField;

        // ModSettings reflection for Awakening ForgoPoints / messages
        private static FieldInfo modSettingsField;
        private static FieldInfo settingsForgoPointsField;
        private static FieldInfo settingsTier2SpecField;
        private static FieldInfo settingsTier3SpecField;

        // Weak owner map: MeditationData (real OR ephemeral) -> Pawn, so UI callbacks always know owning Pawn
        private static readonly ConditionalWeakTable<object, Pawn> medOwnerMap = new ConditionalWeakTable<object, Pawn>();

        // Awakening windows whose local close is already synced/suppressed (skip PostClose side effects)
        private static readonly HashSet<object> suppressedAwakeningCloses = new HashSet<object>();

        // Reusable sorted buffers (main thread only)
        private static readonly List<Pawn> tmpBackfillPawns = new List<Pawn>();
        private static readonly HashSet<Pawn> tmpBackfillSeen = new HashSet<Pawn>();
        private static readonly List<Def> tmpLearnedDefs = new List<Def>();
        private static readonly List<Pawn> tmpHediffPawns = new List<Pawn>();
        private static readonly HashSet<Pawn> tmpHediffSeen = new HashSet<Pawn>();

        public PsycastSynergiesCompat(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            try
            {
                if (!ResolveTypesAndMembers())
                    return;

                RegisterSyncMethods();
                ApplyPatches();
                Log.Message(LogPrefix + "Initialized full PsycastSynergies MP compat (OnGUI guards, deterministic backfill/hediffs, visual RNG isolation, UI sync).");
            }
            catch (Exception ex)
            {
                Log.Error(LogPrefix + "Initialization failed: " + ex);
            }
        }

        private static bool ResolveTypesAndMembers()
        {
            gcType = AccessTools.TypeByName("PsycastSynergies.GameComponent_PsycastSynergies");
            specDataType = AccessTools.TypeByName("PsycastSynergies.SpecData");
            medDataType = AccessTools.TypeByName("PsycastSynergies.MeditationData");
            specsType = AccessTools.TypeByName("PsycastSynergies.Specs");
            specType = AccessTools.TypeByName("PsycastSynergies.Spec");
            perfCacheType = AccessTools.TypeByName("PsycastSynergies.PerfCache");
            ascensionType = AccessTools.TypeByName("PsycastSynergies.AscensionSystem");
            skillSystemType = AccessTools.TypeByName("PsycastSynergies.SkillSystem");
            skillFxType = AccessTools.TypeByName("PsycastSynergies.SkillFx");
            chargeStoreType = AccessTools.TypeByName("PsycastSynergies.ChargeStore");
            castScalingType = AccessTools.TypeByName("PsycastSynergies.CastScaling");
            meditationSystemType = AccessTools.TypeByName("PsycastSynergies.MeditationSystem");
            enlightenmentTierType = AccessTools.TypeByName("PsycastSynergies.EnlightenmentTier");
            psycastUtilityType = AccessTools.TypeByName("VanillaPsycastsExpanded.PsycastUtility");
            abilityDefType = AccessTools.TypeByName("VEF.Abilities.AbilityDef");
            pathDefType = AccessTools.TypeByName("VanillaPsycastsExpanded.PsycasterPathDef");
            psycastExtType = AccessTools.TypeByName("VanillaPsycastsExpanded.AbilityExtension_Psycast");
            compAbilitiesType = AccessTools.TypeByName("VEF.Abilities.CompAbilities");
            hediffPsycastsType = AccessTools.TypeByName("VanillaPsycastsExpanded.Hediff_PsycastAbilities");
            windowSpecType = AccessTools.TypeByName("PsycastSynergies.Window_Specializations");
            windowAwakeningType = AccessTools.TypeByName("PsycastSynergies.Window_Awakening");
            patchRespecType = AccessTools.TypeByName("PsycastSynergies.Patch_PsycastTabRespec");
            patchDrawAbilityType = AccessTools.TypeByName("PsycastSynergies.Patch_DrawAbility");
            dialogInvestType = AccessTools.TypeByName("PsycastSynergies.Dialog_ConfirmInvest");
            compSchoolFocusType = AccessTools.TypeByName("PsycastSynergies.CompSchoolFocus");
            modernUiBridgeType = AccessTools.TypeByName("PsycastSynergies.ModernUIBridge");
            forcedMedType = AccessTools.TypeByName("PsycastSynergies.ForcedMeditation");
            alertPendingType = AccessTools.TypeByName("PsycastSynergies.Alert_PendingCardPick");
            rosterTabType = AccessTools.TypeByName("PsycastSynergies.MainTabWindow_Psycasters");
            rosterCacheType = AccessTools.TypeByName("PsycastSynergies.PsycasterRoster");

            if (gcType == null || specDataType == null || medDataType == null || abilityDefType == null || compAbilitiesType == null || hediffPsycastsType == null)
            {
                Log.Error(LogPrefix + "Core PsycastSynergies/VPE/VEF types missing; aborting init.");
                return false;
            }

            // GameComponent_PsycastSynergies
            gcInstanceProp = AccessTools.Property(gcType, "Instance");
            gcCachedInstanceField = AccessTools.Field(gcType, "cachedInstance");
            gcCachedGameField = AccessTools.Field(gcType, "cachedGame");
            gcLevelsField = AccessTools.Field(gcType, "levels");
            gcSpecsField = AccessTools.Field(gcType, "specs");
            gcMedDataField = AccessTools.Field(gcType, "medData");
            gcSyncSeenField = AccessTools.Field(gcType, "syncSeen");
            gcGetSpecMethod = AccessTools.Method(gcType, "GetSpec", new[] { typeof(Pawn), typeof(bool) });
            gcGetMedMethod = AccessTools.Method(gcType, "GetMed", new[] { typeof(Pawn), typeof(bool) });
            gcGetLevelMethod = AccessTools.Method(gcType, "GetLevel", new[] { typeof(Pawn), abilityDefType });
            gcSetLevelMethod = AccessTools.Method(gcType, "SetLevel", new[] { typeof(Pawn), abilityDefType, typeof(int) });
            gcAddLevelMethod = AccessTools.Method(gcType, "AddLevel", new[] { typeof(Pawn), abilityDefType, typeof(int) });
            gcHandleHediffsMethod = AccessTools.Method(gcType, "HandleHediffs", new[] { typeof(Pawn), typeof(HashSet<Pawn>) });

            // SpecData / Specs / PerfCache / AscensionSystem
            specOwnedField = AccessTools.Field(specDataType, "owned");
            specPointsField = AccessTools.Field(specDataType, "points");
            specMasteryField = AccessTools.Field(specDataType, "masteryDef");
            specDisciplineField = AccessTools.Field(specDataType, "disciplinePath");
            specAttuneField = AccessTools.Field(specDataType, "attuneDamage");
            if (specsType != null) specsGetMethod = AccessTools.Method(specsType, "Get", new[] { typeof(string) });
            if (specType != null)
            {
                specCostField = AccessTools.Field(specType, "cost");
                specPrereqsField = AccessTools.Field(specType, "prereqs");
                specAnyPrereqField = AccessTools.Field(specType, "anyPrereq");
                specExclusiveField = AccessTools.Field(specType, "exclusiveGroup");
            }
            if (perfCacheType != null) perfCacheBumpMethod = AccessTools.Method(perfCacheType, "Bump");
            if (ascensionType != null) ascensionSyncMethod = AccessTools.Method(ascensionType, "Sync", new[] { typeof(Pawn), specDataType });

            // MeditationData
            medDefaultFocusField = AccessTools.Field(medDataType, "defaultFocus");
            medPilgrimStyleField = AccessTools.Field(medDataType, "pilgrimStyle");
            medPendingPickField = AccessTools.Field(medDataType, "pendingPick");
            medRerollCountField = AccessTools.Field(medDataType, "rerollCount");
            medRedealsField = AccessTools.Field(medDataType, "redeals");
            medCardPathsField = AccessTools.Field(medDataType, "cardPaths");

            // VEF / VPE
            compLearnedProp = AccessTools.Property(compAbilitiesType, "LearnedAbilities");
            var abilityType = AccessTools.TypeByName("VEF.Abilities.Ability");
            if (abilityType != null) abilityDefField = AccessTools.Field(abilityType, "def");
            if (psycastUtilityType != null) psycastsGetterMethod = AccessTools.Method(psycastUtilityType, "Psycasts", new[] { typeof(Pawn) });
            hediffPointsField = AccessTools.Field(hediffPsycastsType, "points");
            hediffSpentPointsMethod = AccessTools.Method(hediffPsycastsType, "SpentPoints", new[] { typeof(int) });
            if (pathDefType != null) hediffUnlockPathMethod = AccessTools.Method(hediffPsycastsType, "UnlockPath", new[] { pathDefType });
            hediffUnlockedPathsField = AccessTools.Field(hediffPsycastsType, "unlockedPaths");
            getModExtensionGeneric = typeof(Def).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == nameof(Def.GetModExtension) && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            if (getModExtensionGeneric != null && psycastExtType != null)
                getPsycastExtMethod = getModExtensionGeneric.MakeGenericMethod(psycastExtType);

            // SkillSystem / SkillFx / ChargeStore / CastScaling
            if (skillSystemType != null) skillMaxLevelMethod = AccessTools.Method(skillSystemType, "MaxLevel", new[] { typeof(Pawn), abilityDefType });
            if (skillFxType != null) skillFxOnInvestMethod = AccessTools.Method(skillFxType, "OnSkillInvest", new[] { typeof(Pawn), abilityDefType, typeof(int) });
            if (chargeStoreType != null)
            {
                chargeStoreDictField = AccessTools.Field(chargeStoreType, "store");
                var entryType = chargeStoreType.GetNestedType("Entry", BindingFlags.NonPublic | BindingFlags.Public);
                if (entryType != null) chargeEntryChargesField = AccessTools.Field(entryType, "charges");
            }
            if (castScalingType != null)
            {
                castScalingDepthField = AccessTools.Field(castScalingType, "depth");
                castScalingSensPawnField = AccessTools.Field(castScalingType, "SensPawn");
                castScalingSensFactorField = AccessTools.Field(castScalingType, "SensFactor");
            }

            // Window_Specializations
            if (windowSpecType != null)
            {
                winSpecPawnField = AccessTools.Field(windowSpecType, "pawn");
                winSpecPendingField = AccessTools.Field(windowSpecType, "pending");
                winSpecPendMasteryField = AccessTools.Field(windowSpecType, "pendMastery");
                winSpecPendDisciplineField = AccessTools.Field(windowSpecType, "pendDiscipline");
                winSpecPendAttuneField = AccessTools.Field(windowSpecType, "pendAttune");
            }

            // Window_Awakening / MeditationSystem / EnlightenmentTier
            if (windowAwakeningType != null)
            {
                winAwakenPawnField = AccessTools.Field(windowAwakeningType, "pawn");
                winAwakenOptionsField = AccessTools.Field(windowAwakeningType, "options");
                winAwakenTierField = AccessTools.Field(windowAwakeningType, "tier");
                winAwakenChosenField = AccessTools.Field(windowAwakeningType, "chosen");
                winAwakenResolvedField = AccessTools.Field(windowAwakeningType, "resolved");
                winAwakenRedealPawnIdField = AccessTools.Field(windowAwakeningType, "redealUsedForPawnId");
            }
            if (meditationSystemType != null)
            {
                medSysShowingForIdField = AccessTools.Field(meditationSystemType, "showingForId");
                medSysOpenPickMethod = AccessTools.Method(meditationSystemType, "OpenPick", new[] { typeof(Pawn), typeof(int), typeof(bool) });
                medSysShowNextPickMethod = AccessTools.Method(meditationSystemType, "ShowNextPick");
                medSysNotePickClosedMethod = AccessTools.Method(meditationSystemType, "NotePickClosed", new[] { typeof(Pawn) });
                medSysResetPickQueueMethod = AccessTools.Method(meditationSystemType, "ResetPickQueue");
                medSysRepairStrippedMethod = AccessTools.Method(meditationSystemType, "RepairStrippedCardPaths", new[] { typeof(Pawn), medDataType, typeof(bool) });
            }
            if (enlightenmentTierType != null)
                tierSetTierMethod = AccessTools.Method(enlightenmentTierType, "SetTier", new[] { typeof(Pawn), typeof(int), typeof(bool) });
            if (rosterCacheType != null)
                rosterInvalidateMethod = AccessTools.Method(rosterCacheType, "Invalidate");
            if (alertPendingType != null)
                alertPendingListField = AccessTools.Field(alertPendingType, "pending");

            // Patch_PsycastTabRespec
            if (patchRespecType != null)
            {
                respecSkillMethod = AccessTools.Method(patchRespecType, "SkillRespec", new[] { typeof(Pawn), hediffPsycastsType });
                respecCardMethod = AccessTools.Method(patchRespecType, "CardRespec", new[] { typeof(Pawn), hediffPsycastsType });
            }

            // ForcedMeditation
            if (forcedMedType != null)
                forcedMedActiveField = AccessTools.Field(forcedMedType, "Active");

            // Mod settings
            var modType = AccessTools.TypeByName("PsycastSynergies.PsycastSynergiesMod");
            var settingsType = AccessTools.TypeByName("PsycastSynergies.PsycastSynergiesSettings");
            if (modType != null) modSettingsField = AccessTools.Field(modType, "Settings");
            if (settingsType != null)
            {
                settingsForgoPointsField = AccessTools.Field(settingsType, "transcendForgoPoints");
                settingsTier2SpecField = AccessTools.Field(settingsType, "tier2SpecPoints");
                settingsTier3SpecField = AccessTools.Field(settingsType, "tier3SpecPoints");
            }

            return true;
        }

        private static void RegisterSyncMethods()
        {
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncInvestAbility));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncSpecApply));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncSpecRespec));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncSkillRespec));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncCardRespec));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncSetDefaultFocus));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncSetPilgrimStyle));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncAwakeningAction));
            MP.RegisterSyncMethod(typeof(PsycastSynergiesCompat), nameof(SyncReopenPick));

            if (forcedMedType != null)
            {
                var startM = AccessTools.Method(forcedMedType, "Start", new[] { typeof(Pawn) });
                var stopM = AccessTools.Method(forcedMedType, "Stop", new[] { typeof(Pawn) });
                if (startM != null) MP.RegisterSyncMethod(startM);
                if (stopM != null) MP.RegisterSyncMethod(stopM);
            }
        }

        private static void ApplyPatches()
        {
            var h = MpCompat.harmony;

            // --- Pillar A: OnGUI / InInterface mutation shield ---
            if (gcSetLevelMethod != null)
                h.Patch(gcSetLevelMethod, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreSetLevel)) { priority = Priority.First });

            if (gcGetSpecMethod != null)
                h.Patch(gcGetSpecMethod, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreGetSpec)) { priority = Priority.First });

            if (gcGetMedMethod != null)
                h.Patch(gcGetMedMethod,
                    prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreGetMed)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PostGetMed)));

            if (chargeStoreType != null)
            {
                var cur3 = AccessTools.Method(chargeStoreType, "Current", new[] { typeof(Pawn), abilityDefType, typeof(int) });
                if (cur3 != null)
                    h.Patch(cur3, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreChargeStoreCurrent)) { priority = Priority.First });
            }

            // --- Pillar B: Deterministic backfill + sorted SyncPsycastHediffs ---
            var giveAbility = AccessTools.Method(compAbilitiesType, "GiveAbility", new[] { abilityDefType });
            if (giveAbility != null)
                h.Patch(giveAbility, postfix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PostGiveAbility)));

            var finalizeInit = AccessTools.Method(gcType, "FinalizeInit");
            if (finalizeInit != null)
                h.Patch(finalizeInit, postfix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PostFinalizeInit)));

            var syncHediffs = AccessTools.Method(gcType, "SyncPsycastHediffs");
            if (syncHediffs != null)
                h.Patch(syncHediffs, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreSyncPsycastHediffs)) { priority = Priority.First });

            // --- Pillar C: Pure-visual RNG isolation ---
            var ascensionFxType = AccessTools.TypeByName("PsycastSynergies.HediffComp_AscensionFx");
            var emitFlecks = ascensionFxType != null ? AccessTools.Method(ascensionFxType, "EmitFlecks") : null;
            if (emitFlecks != null)
                h.Patch(emitFlecks,
                    prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PushRandMpPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PopRandMpFinalizer)) { priority = Priority.Last });

            // --- Pillar D: Atomic ability invest sync ---
            var investTranspiler = new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(TranspileInvestCalls));
            if (patchDrawAbilityType != null)
            {
                var drawPost = AccessTools.Method(patchDrawAbilityType, "Postfix");
                if (drawPost != null) h.Patch(drawPost, transpiler: investTranspiler);
            }
            if (dialogInvestType != null)
            {
                var doWin = AccessTools.Method(dialogInvestType, "DoWindowContents");
                if (doWin != null) h.Patch(doWin, transpiler: investTranspiler);
            }
            if (skillFxOnInvestMethod != null)
                h.Patch(skillFxOnInvestMethod, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreSkillFxOnInvest)) { priority = Priority.First });

            // --- Pillar E: Window_Specializations Apply & RespecAll ---
            if (windowSpecType != null)
            {
                var applyM = AccessTools.Method(windowSpecType, "Apply", new[] { specDataType });
                if (applyM != null)
                    h.Patch(applyM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreSpecApply)) { priority = Priority.First });

                var respecM = AccessTools.Method(windowSpecType, "RespecAll", new[] { specDataType });
                if (respecM != null)
                    h.Patch(respecM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreSpecRespec)) { priority = Priority.First });
            }

            // --- Pillar F: Psycast tab SkillRespec & CardRespec ---
            if (respecSkillMethod != null)
                h.Patch(respecSkillMethod, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreSkillRespec)) { priority = Priority.First });
            if (respecCardMethod != null)
                h.Patch(respecCardMethod, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreCardRespec)) { priority = Priority.First });

            // --- Pillar G: Default Focus & Pilgrim Style ---
            if (modernUiBridgeType != null)
            {
                var setFocus = AccessTools.Method(modernUiBridgeType, "SetFocus", new[] { typeof(Pawn), typeof(MeditationFocusDef) });
                if (setFocus != null)
                    h.Patch(setFocus, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreModernSetFocus)) { priority = Priority.First });
            }
            if (compSchoolFocusType != null)
            {
                var openMenu = AccessTools.Method(compSchoolFocusType, "OpenMenuFor", new[] { typeof(Action<MeditationFocusDef>), typeof(string) });
                if (openMenu != null)
                    h.Patch(openMenu, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreOpenFocusMenu)) { priority = Priority.First });
            }
            PatchPilgrimStyleLambda(h);

            // --- Pillar I: Window_Awakening & pending pick reopen ---
            if (medSysShowNextPickMethod != null)
                h.Patch(medSysShowNextPickMethod, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreShowNextPick)) { priority = Priority.First });

            if (windowAwakeningType != null)
            {
                var confirmM = AccessTools.Method(windowAwakeningType, "Confirm");
                var forgoM = AccessTools.Method(windowAwakeningType, "ForgoForPoints");
                var deferM = AccessTools.Method(windowAwakeningType, "DeferReroll");
                var redealM = AccessTools.Method(windowAwakeningType, "Redeal");
                var postCloseM = AccessTools.Method(windowAwakeningType, "PostClose");

                if (confirmM != null) h.Patch(confirmM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreAwakenConfirm)) { priority = Priority.First });
                if (forgoM != null) h.Patch(forgoM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreAwakenForgo)) { priority = Priority.First });
                if (deferM != null) h.Patch(deferM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreAwakenDefer)) { priority = Priority.First });
                if (redealM != null) h.Patch(redealM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreAwakenRedeal)) { priority = Priority.First });
                if (postCloseM != null) h.Patch(postCloseM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreAwakenPostClose)) { priority = Priority.First });

                var wsAdd = AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
                if (wsAdd != null)
                    h.Patch(wsAdd, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreWindowStackAddAwakening)) { priority = Priority.First });
            }
            if (alertPendingType != null)
            {
                var onClick = AccessTools.Method(alertPendingType, "OnClick");
                if (onClick != null)
                    h.Patch(onClick, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreAlertPendingOnClick)) { priority = Priority.First });
            }
            if (rosterTabType != null)
            {
                var reopenM = AccessTools.Method(rosterTabType, "ReopenPick", new[] { typeof(Pawn) });
                if (reopenM != null)
                    h.Patch(reopenM, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PreRosterReopenPick)) { priority = Priority.First });
            }

            // --- Pillar J: Lifecycle cleanup on MP stop & /joinpoint map/world reload (FIELD1w MEDIUM-1) ---
            var stopMp = AccessTools.Method("Multiplayer.Client.Multiplayer:StopMultiplayer");
            if (stopMp != null)
                h.Patch(stopMp, finalizer: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(StopMultiplayerFinalizer)));
            Track2SMF.RegisterReset(StopMultiplayerFinalizer);
        }

        private static void PatchPilgrimStyleLambda(Harmony h)
        {
            if (patchRespecType == null || medDataType == null) return;
            foreach (var nt in patchRespecType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
            {
                var fields = nt.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo styleF = null;
                FieldInfo directMedF = null;
                FieldInfo parentClosureF = null;
                FieldInfo parentMedF = null;

                foreach (var f in fields)
                {
                    if (f.FieldType == typeof(int) && f.Name == "style")
                        styleF = f;
                    else if (f.FieldType == medDataType)
                        directMedF = f;
                    else if (f.FieldType.DeclaringType == patchRespecType)
                    {
                        var innerMed = f.FieldType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                            .FirstOrDefault(pf => pf.FieldType == medDataType);
                        if (innerMed != null)
                        {
                            parentClosureF = f;
                            parentMedF = innerMed;
                        }
                    }
                }

                if (styleF == null || (directMedF == null && parentMedF == null))
                    continue;

                var lambda = nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(m => m.ReturnType == typeof(void) && m.GetParameters().Length == 0 && !m.IsSpecialName);
                if (lambda == null)
                    continue;

                pilgrimClosureStyleField = styleF;
                pilgrimClosureMedField = directMedF ?? parentMedF;
                pilgrimClosureParentField = directMedF != null ? null : parentClosureF;
                h.Patch(lambda, prefix: new HarmonyMethod(typeof(PsycastSynergiesCompat), nameof(PrePilgrimStyleLambda)) { priority = Priority.First });
                return;
            }
            Log.Warning(LogPrefix + "Pilgrim style FloatMenu lambda not found in Patch_PsycastTabRespec.");
        }

        // =========================================================================
        // Pillar A: OnGUI / InInterface mutation shields
        // =========================================================================

        private static bool PreSetLevel()
        {
            if (MP.IsInMultiplayer && MP.InInterface && Scribe.mode == LoadSaveMode.Inactive)
                return false;
            return true;
        }

        private static bool PreGetSpec(object __instance, Pawn pawn, bool create, ref object __result)
        {
            if (!create || pawn == null || !MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (gcSpecsField?.GetValue(__instance) is IDictionary dict && dict.Contains(pawn))
            {
                __result = dict[pawn];
                return false;
            }

            // Ephemeral copy for read-only UI rendering; never inserted into shared specs dictionary
            __result = Activator.CreateInstance(specDataType);
            return false;
        }

        private static bool PreGetMed(object __instance, Pawn pawn, bool create, ref object __result)
        {
            if (!create || pawn == null || !MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (gcMedDataField?.GetValue(__instance) is IDictionary dict && dict.Contains(pawn))
            {
                __result = dict[pawn];
                TrackMedOwner(__result, pawn);
                return false;
            }

            var ephemeral = Activator.CreateInstance(medDataType);
            TrackMedOwner(ephemeral, pawn);
            __result = ephemeral;
            return false;
        }

        private static void PostGetMed(Pawn pawn, object __result)
        {
            if (__result != null && pawn != null)
                TrackMedOwner(__result, pawn);
        }

        private static void TrackMedOwner(object medObj, Pawn pawn)
        {
            if (medObj == null || pawn == null) return;
            medOwnerMap.Remove(medObj);
            medOwnerMap.Add(medObj, pawn);
        }

        private static bool PreChargeStoreCurrent(Pawn pawn, Def def, int max, ref int __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (max <= 0)
            {
                __result = 0;
                return false;
            }

            if (pawn != null && def != null && chargeStoreDictField?.GetValue(null) is IDictionary outer && outer.Contains(pawn))
            {
                if (outer[pawn] is IDictionary inner && inner.Contains(def))
                {
                    var entry = inner[def];
                    if (entry != null && chargeEntryChargesField != null)
                    {
                        int cur = (int)chargeEntryChargesField.GetValue(entry);
                        __result = cur < max ? cur : max;
                        return false;
                    }
                }
            }

            // Uninitialized charges display as full (max) without mutating ChargeStore.store during OnGUI
            __result = max;
            return false;
        }

        // =========================================================================
        // Pillar B: Deterministic backfill & sorted SyncPsycastHediffs
        // =========================================================================

        private static void PostGiveAbility(ThingComp __instance, Def abilityDef)
        {
            if (!MP.IsInMultiplayer || MP.InInterface) return;
            if (Current.ProgramState != ProgramState.Playing || Scribe.mode != LoadSaveMode.Inactive) return;
            if (__instance == null || abilityDef == null) return;

            var pawn = __instance.parent as Pawn;
            if (pawn == null || pawn.Dead) return;
            if (pawn.Faction == null || !pawn.Faction.IsPlayer || FullCust3.IsSpectator(pawn.Faction)) return;
            if (!IsPsycastAbility(abilityDef)) return;

            var gc = GetGc();
            if (gc == null || gcGetLevelMethod == null || gcSetLevelMethod == null) return;

            int cur = (int)gcGetLevelMethod.Invoke(gc, new object[] { pawn, abilityDef });
            if (cur <= 0)
                gcSetLevelMethod.Invoke(gc, new object[] { pawn, abilityDef, 1 });
        }

        private static void PostFinalizeInit(object __instance)
        {
            try
            {
                ClearTransientStatics();
                if (MP.IsInMultiplayer)
                    BackfillLearnedLevelsDeterministic(__instance);
            }
            catch (Exception ex)
            {
                Log.Warning(LogPrefix + "PostFinalizeInit error: " + ex);
            }
        }

        private static bool PreSyncPsycastHediffs(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (gcHandleHediffsMethod == null || gcSyncSeenField == null)
                return true;

            // 1. Deterministically backfill learned psycast levels to 1 on both peers
            BackfillLearnedLevelsDeterministic(__instance);

            // 2. Gather union of specs.Keys and levels.Keys and sort by thingIDNumber
            var syncSeen = gcSyncSeenField.GetValue(__instance) as HashSet<Pawn>;
            if (syncSeen == null)
                return true;

            syncSeen.Clear();
            tmpHediffPawns.Clear();
            tmpHediffSeen.Clear();

            AddDictKeys(gcSpecsField?.GetValue(__instance) as IDictionary, tmpHediffSeen, tmpHediffPawns);
            AddDictKeys(gcLevelsField?.GetValue(__instance) as IDictionary, tmpHediffSeen, tmpHediffPawns);

            tmpHediffPawns.Sort(ComparePawnId);

            for (int i = 0; i < tmpHediffPawns.Count; i++)
                gcHandleHediffsMethod.Invoke(__instance, new object[] { tmpHediffPawns[i], syncSeen });

            tmpHediffPawns.Clear();
            tmpHediffSeen.Clear();
            return false;
        }

        private static void BackfillLearnedLevelsDeterministic(object gc)
        {
            if (gc == null || gcGetLevelMethod == null || gcSetLevelMethod == null || compLearnedProp == null || abilityDefField == null)
                return;

            tmpBackfillPawns.Clear();
            tmpBackfillSeen.Clear();

            // All alive player pawns across ALL maps & caravans (faction-context-independent in Multifaction; never use Faction.OfPlayer-filtered PawnsFinder!)
            var maps = Find.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    var spawned = maps[m]?.mapPawns?.AllPawnsSpawned;
                    if (spawned == null) continue;
                    for (int i = 0; i < spawned.Count; i++)
                    {
                        var p = spawned[i];
                        if (p != null && !p.Dead && p.Faction != null && p.Faction.IsPlayer && !FullCust3.IsSpectator(p.Faction) && tmpBackfillSeen.Add(p))
                            tmpBackfillPawns.Add(p);
                    }
                }
            }
            var caravans = Find.WorldObjects?.Caravans;
            if (caravans != null)
            {
                for (int c = 0; c < caravans.Count; c++)
                {
                    var cp = caravans[c]?.PawnsListForReading;
                    if (cp == null) continue;
                    for (int i = 0; i < cp.Count; i++)
                    {
                        var p = cp[i];
                        if (p != null && !p.Dead && p.Faction != null && p.Faction.IsPlayer && !FullCust3.IsSpectator(p.Faction) && tmpBackfillSeen.Add(p))
                            tmpBackfillPawns.Add(p);
                    }
                }
            }
            AddDictKeys(gcSpecsField?.GetValue(gc) as IDictionary, tmpBackfillSeen, tmpBackfillPawns);
            AddDictKeys(gcLevelsField?.GetValue(gc) as IDictionary, tmpBackfillSeen, tmpBackfillPawns);
            AddDictKeys(gcMedDataField?.GetValue(gc) as IDictionary, tmpBackfillSeen, tmpBackfillPawns);

            tmpBackfillPawns.Sort(ComparePawnId);

            for (int i = 0; i < tmpBackfillPawns.Count; i++)
            {
                var pawn = tmpBackfillPawns[i];
                if (pawn == null || pawn.Dead || pawn.Destroyed || pawn.AllComps == null)
                    continue;

                ThingComp comp = null;
                var comps = pawn.AllComps;
                for (int c = 0; c < comps.Count; c++)
                {
                    if (compAbilitiesType.IsInstanceOfType(comps[c]))
                    {
                        comp = comps[c];
                        break;
                    }
                }
                if (comp == null) continue;

                var learned = compLearnedProp.GetValue(comp) as IEnumerable;
                if (learned == null) continue;

                tmpLearnedDefs.Clear();
                foreach (var ab in learned)
                {
                    if (ab == null) continue;
                    var def = abilityDefField.GetValue(ab) as Def;
                    if (def != null && IsPsycastAbility(def))
                        tmpLearnedDefs.Add(def);
                }
                if (tmpLearnedDefs.Count == 0) continue;

                tmpLearnedDefs.Sort(CompareDefName);
                for (int j = 0; j < tmpLearnedDefs.Count; j++)
                {
                    var def = tmpLearnedDefs[j];
                    int cur = (int)gcGetLevelMethod.Invoke(gc, new object[] { pawn, def });
                    if (cur <= 0)
                        gcSetLevelMethod.Invoke(gc, new object[] { pawn, def, 1 });
                }
            }

            tmpLearnedDefs.Clear();
            tmpBackfillPawns.Clear();
            tmpBackfillSeen.Clear();
        }

        private static void AddDictKeys(IDictionary dict, HashSet<Pawn> seen, List<Pawn> dest)
        {
            if (dict == null) return;
            foreach (var key in dict.Keys)
            {
                if (key is Pawn p && p != null && seen.Add(p))
                    dest.Add(p);
            }
        }

        private static bool IsPsycastAbility(Def def)
        {
            if (def == null || getPsycastExtMethod == null) return false;
            return getPsycastExtMethod.Invoke(def, null) != null;
        }

        // =========================================================================
        // Pillar C: Pure-visual RNG isolation (HediffComp_AscensionFx.EmitFlecks)
        // =========================================================================

        private static void PushRandMpPrefix(out bool __state)
        {
            __state = MP.IsInMultiplayer;
            if (__state) Rand.PushState();
        }

        private static void PopRandMpFinalizer(bool __state)
        {
            if (__state) Rand.PopState();
        }

        // =========================================================================
        // Pillar D: Atomic Ability Investment sync
        // =========================================================================

        private static IEnumerable<CodeInstruction> TranspileInvestCalls(IEnumerable<CodeInstruction> instructions)
        {
            var hookSpent = AccessTools.Method(typeof(PsycastSynergiesCompat), nameof(HookInvestSpentPoints));
            var hookAdd = AccessTools.Method(typeof(PsycastSynergiesCompat), nameof(HookInvestAddLevel));

            foreach (var ci in instructions)
            {
                if (hediffSpentPointsMethod != null && ci.operand is MethodInfo mi && mi == hediffSpentPointsMethod)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = hookSpent;
                }
                else if (gcAddLevelMethod != null && ci.operand is MethodInfo mi2 && mi2 == gcAddLevelMethod)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = hookAdd;
                }
                yield return ci;
            }
        }

        private static bool PreSkillFxOnInvest()
        {
            // Suppress duplicate local OnGUI FX; SyncInvestAbility fires OnSkillInvest once on execution.
            if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
                return false;
            return true;
        }

        private static void HookInvestSpentPoints(object hediff, int amount)
        {
            // In MP, defer SpentPoints into atomic SyncInvestAbility called by HookInvestAddLevel
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
                return;
            hediffSpentPointsMethod?.Invoke(hediff, new object[] { amount });
        }

        private static int HookInvestAddLevel(object gc, Pawn pawn, Def abilityDef, int amount)
        {
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                if (pawn != null && abilityDef != null && amount > 0)
                    SyncInvestAbility(pawn, abilityDef.defName, amount);
                int cur = (gc != null && pawn != null && abilityDef != null && gcGetLevelMethod != null)
                    ? (int)gcGetLevelMethod.Invoke(gc, new object[] { pawn, abilityDef })
                    : 0;
                return cur + amount;
            }

            if (gc == null || gcAddLevelMethod == null) return 0;
            return (int)gcAddLevelMethod.Invoke(gc, new object[] { pawn, abilityDef, amount });
        }

        private static void SyncInvestAbility(Pawn pawn, string abilityDefName, int amount)
        {
            if (pawn == null || pawn.Dead || string.IsNullOrEmpty(abilityDefName) || amount <= 0)
                return;

            var gc = GetGc();
            var abilityDef = LookupDef(abilityDefType, abilityDefName);
            if (gc == null || abilityDef == null || psycastsGetterMethod == null || hediffPointsField == null)
                return;

            var hediff = psycastsGetterMethod.Invoke(null, new object[] { pawn });
            if (hediff == null) return;

            int pts = (int)hediffPointsField.GetValue(hediff);
            if (pts < amount) return;

            int curLvl = gcGetLevelMethod != null ? (int)gcGetLevelMethod.Invoke(gc, new object[] { pawn, abilityDef }) : 0;
            if (skillMaxLevelMethod != null)
            {
                int maxLvl = (int)skillMaxLevelMethod.Invoke(null, new object[] { pawn, abilityDef });
                if (curLvl >= maxLvl) return;
                if (curLvl + amount > maxLvl) amount = maxLvl - curLvl;
                if (amount <= 0) return;
            }

            // Runs inside MP.IsExecutingSyncCommand == true, so VPE's synced SpentPoints executes directly
            hediffSpentPointsMethod?.Invoke(hediff, new object[] { amount });
            int newLvl = gcAddLevelMethod != null
                ? (int)gcAddLevelMethod.Invoke(gc, new object[] { pawn, abilityDef, amount })
                : curLvl + amount;
            skillFxOnInvestMethod?.Invoke(null, new object[] { pawn, abilityDef, newLvl });
        }

        // =========================================================================
        // Pillar E: Window_Specializations Apply & RespecAll
        // =========================================================================

        private static bool PreSpecApply(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var pawn = winSpecPawnField?.GetValue(__instance) as Pawn;
            var pending = winSpecPendingField?.GetValue(__instance) as HashSet<string>;
            if (pawn == null || pending == null || pending.Count == 0)
                return false;

            var ids = pending.OrderBy(s => s, StringComparer.Ordinal).ToArray();
            string masteryName = (winSpecPendMasteryField?.GetValue(__instance) as Def)?.defName ?? "";
            string disciplineName = (winSpecPendDisciplineField?.GetValue(__instance) as Def)?.defName ?? "";
            string attuneName = (winSpecPendAttuneField?.GetValue(__instance) as Def)?.defName ?? "";

            SyncSpecApply(pawn, ids, masteryName, disciplineName, attuneName);

            // Clear local staged UI immediately
            pending.Clear();
            winSpecPendMasteryField?.SetValue(__instance, null);
            winSpecPendDisciplineField?.SetValue(__instance, null);
            winSpecPendAttuneField?.SetValue(__instance, null);
            SoundDefOf.Quest_Accepted.PlayOneShotOnCamera();
            return false;
        }

        private static void SyncSpecApply(Pawn pawn, string[] ids, string masteryDefName, string disciplinePathName, string attuneDamageName)
        {
            if (pawn == null || pawn.Dead || ids == null || ids.Length == 0)
                return;

            var gc = GetGc();
            if (gc == null || gcGetSpecMethod == null || specsGetMethod == null)
                return;

            var d = gcGetSpecMethod.Invoke(gc, new object[] { pawn, true });
            if (d == null) return;

            var owned = specOwnedField?.GetValue(d) as HashSet<string>;
            if (owned == null || specPointsField == null) return;

            // Re-validate against live SpecData (prevents double-click or 2-player overspend / exclusive violation)
            int points = (int)specPointsField.GetValue(d);
            var toAdd = new List<string>(ids.Length);
            var combined = new HashSet<string>(owned);
            int totalCost = 0;

            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i];
                if (string.IsNullOrEmpty(id) || combined.Contains(id)) continue;
                var sp = specsGetMethod.Invoke(null, new object[] { id });
                if (sp == null) continue;
                totalCost += (int)specCostField.GetValue(sp);
                toAdd.Add(id);
                combined.Add(id);
            }

            if (toAdd.Count == 0 || totalCost > points)
                return;

            // Validate exclusive groups & prereqs across combined set
            var seenGroups = new HashSet<string>();
            foreach (var id in combined)
            {
                var sp = specsGetMethod.Invoke(null, new object[] { id });
                if (sp == null) continue;
                var grp = specExclusiveField?.GetValue(sp) as string;
                if (!string.IsNullOrEmpty(grp) && !seenGroups.Add(grp))
                    return;
            }
            for (int i = 0; i < toAdd.Count; i++)
            {
                var sp = specsGetMethod.Invoke(null, new object[] { toAdd[i] });
                if (sp == null) continue;
                var prereqs = specPrereqsField?.GetValue(sp) as string[];
                if (prereqs != null)
                {
                    for (int p = 0; p < prereqs.Length; p++)
                    {
                        if (!combined.Contains(prereqs[p])) return;
                    }
                }
                var anyPrereq = specAnyPrereqField?.GetValue(sp) as string[];
                if (anyPrereq != null && anyPrereq.Length > 0)
                {
                    bool anyMet = false;
                    for (int p = 0; p < anyPrereq.Length; p++)
                    {
                        if (combined.Contains(anyPrereq[p])) { anyMet = true; break; }
                    }
                    if (!anyMet) return;
                }
            }

            specPointsField.SetValue(d, points - totalCost);
            for (int i = 0; i < toAdd.Count; i++)
                owned.Add(toAdd[i]);

            if (!string.IsNullOrEmpty(masteryDefName))
            {
                var mDef = LookupDef(abilityDefType, masteryDefName);
                if (mDef != null) specMasteryField?.SetValue(d, mDef);
            }
            if (!string.IsNullOrEmpty(disciplinePathName))
            {
                var pDef = LookupDef(pathDefType, disciplinePathName);
                if (pDef != null) specDisciplineField?.SetValue(d, pDef);
            }
            if (!string.IsNullOrEmpty(attuneDamageName))
            {
                var dmgDef = DefDatabase<DamageDef>.GetNamedSilentFail(attuneDamageName);
                if (dmgDef != null) specAttuneField?.SetValue(d, dmgDef);
            }

            perfCacheBumpMethod?.Invoke(null, null);
        }

        private static bool PreSpecRespec(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var pawn = winSpecPawnField?.GetValue(__instance) as Pawn;
            if (pawn != null)
                SyncSpecRespec(pawn);

            (winSpecPendingField?.GetValue(__instance) as HashSet<string>)?.Clear();
            winSpecPendMasteryField?.SetValue(__instance, null);
            winSpecPendDisciplineField?.SetValue(__instance, null);
            winSpecPendAttuneField?.SetValue(__instance, null);
            SoundDefOf.Quest_Accepted.PlayOneShotOnCamera();
            return false;
        }

        private static void SyncSpecRespec(Pawn pawn)
        {
            if (pawn == null || pawn.Dead) return;
            var gc = GetGc();
            if (gc == null || gcGetSpecMethod == null) return;

            var d = gcGetSpecMethod.Invoke(gc, new object[] { pawn, false });
            if (d == null) return;

            var owned = specOwnedField?.GetValue(d) as HashSet<string>;
            if (owned == null || owned.Count == 0 || specPointsField == null) return;

            int refund = 0;
            if (specsGetMethod != null && specCostField != null)
            {
                foreach (var id in owned)
                {
                    var sp = specsGetMethod.Invoke(null, new object[] { id });
                    if (sp != null) refund += (int)specCostField.GetValue(sp);
                }
            }

            int pts = (int)specPointsField.GetValue(d);
            specPointsField.SetValue(d, pts + refund);
            owned.Clear();
            specMasteryField?.SetValue(d, null);
            specDisciplineField?.SetValue(d, null);
            specAttuneField?.SetValue(d, null);
            perfCacheBumpMethod?.Invoke(null, null);
            ascensionSyncMethod?.Invoke(null, new object[] { pawn, d });
        }

        // =========================================================================
        // Pillar F: Psycast tab SkillRespec & CardRespec
        // =========================================================================

        private static bool PreSkillRespec(Pawn pawn)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn != null) SyncSkillRespec(pawn);
            return false;
        }

        private static void SyncSkillRespec(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || respecSkillMethod == null || psycastsGetterMethod == null)
                return;
            var psy = psycastsGetterMethod.Invoke(null, new object[] { pawn });
            if (psy == null) return;
            respecSkillMethod.Invoke(null, new object[] { pawn, psy });
        }

        private static bool PreCardRespec(Pawn pawn)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn != null) SyncCardRespec(pawn);
            return false;
        }

        private static void SyncCardRespec(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || respecCardMethod == null || psycastsGetterMethod == null)
                return;
            var psy = psycastsGetterMethod.Invoke(null, new object[] { pawn });
            if (psy == null) return;
            respecCardMethod.Invoke(null, new object[] { pawn, psy });
        }

        // =========================================================================
        // Pillar G: Default Meditation Focus & Pilgrim Style
        // =========================================================================

        private static bool PreModernSetFocus(Pawn p, MeditationFocusDef f)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (p != null)
                SyncSetDefaultFocus(p, f?.defName ?? "");
            return false;
        }

        private static void PreOpenFocusMenu(ref Action<MeditationFocusDef> setter)
        {
            if (!MP.IsInMultiplayer || setter?.Target == null || medDataType == null)
                return;

            Pawn owner = FindMedOwnerInClosure(setter.Target);
            if (owner != null)
                setter = f => SyncSetDefaultFocus(owner, f?.defName ?? "");
        }

        private static Pawn FindMedOwnerInClosure(object target)
        {
            if (target == null) return null;
            var fields = target.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < fields.Length; i++)
            {
                var f = fields[i];
                if (f.FieldType == medDataType)
                {
                    var medObj = f.GetValue(target);
                    if (medObj != null && medOwnerMap.TryGetValue(medObj, out var p))
                        return p;
                }
            }
            return null;
        }

        private static void SyncSetDefaultFocus(Pawn pawn, string focusDefName)
        {
            if (pawn == null || pawn.Dead || medDefaultFocusField == null) return;
            var gc = GetGc();
            if (gc == null || gcGetMedMethod == null) return;
            var med = gcGetMedMethod.Invoke(gc, new object[] { pawn, true });
            if (med == null) return;
            medDefaultFocusField.SetValue(med, string.IsNullOrEmpty(focusDefName) ? null : focusDefName);
        }

        private static bool PrePilgrimStyleLambda(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (__instance == null || pilgrimClosureStyleField == null || pilgrimClosureMedField == null)
                return true;

            object container = pilgrimClosureParentField != null ? pilgrimClosureParentField.GetValue(__instance) : __instance;
            var medObj = container != null ? pilgrimClosureMedField.GetValue(container) : null;
            if (medObj != null && medOwnerMap.TryGetValue(medObj, out var ownerPawn))
            {
                int style = (int)pilgrimClosureStyleField.GetValue(__instance);
                SyncSetPilgrimStyle(ownerPawn, style);
                return false;
            }
            return true;
        }

        private static void SyncSetPilgrimStyle(Pawn pawn, int style)
        {
            if (pawn == null || pawn.Dead || medPilgrimStyleField == null) return;
            if (style < 0 || style > 2) return;
            var gc = GetGc();
            if (gc == null || gcGetMedMethod == null) return;
            var med = gcGetMedMethod.Invoke(gc, new object[] { pawn, true });
            if (med == null) return;
            medPilgrimStyleField.SetValue(med, style);
        }

        // =========================================================================
        // Pillar I: Window_Awakening & Pending Pick Reopen
        // =========================================================================

        private static bool PreShowNextPick()
        {
            // Gate deterministically on showingForId >= 0 rather than per-PC WindowStack.IsOpen(Window_Awakening),
            // which differs between peers during local-close latency ticks and in multifaction non-owner filtering.
            if (!MP.IsInMultiplayer || medSysShowingForIdField == null)
                return true;

            int showing = (int)medSysShowingForIdField.GetValue(null);
            if (showing >= 0)
                return false;

            // If no pick is logically active (showingForId < 0), clear any stale local Window_Awakening so
            // MeditationSystem.ShowNextPick()'s WindowStack.IsOpen check can never diverge peers.
            CloseAllOpenAwakeningWindows();
            return true;
        }

        private static void CloseAllOpenAwakeningWindows()
        {
            if (Find.WindowStack == null || windowAwakeningType == null) return;
            var windows = Find.WindowStack.Windows;
            if (windows == null) return;
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                var w = windows[i];
                if (w != null && w.GetType() == windowAwakeningType)
                {
                    winAwakenResolvedField?.SetValue(w, true);
                    suppressedAwakeningCloses.Add(w);
                    w.Close(false);
                }
            }
        }

        private static bool PreWindowStackAddAwakening(Window window)
        {
            if (!MP.IsInMultiplayer || window == null || window.GetType() != windowAwakeningType)
                return true;

            var pawn = winAwakenPawnField?.GetValue(window) as Pawn;
            var localFaction = MP.RealPlayerFaction;
            if (pawn?.Faction != null && localFaction != null && pawn.Faction != localFaction)
            {
                // In multifaction, do not pop another faction's awakening card UI onto this player's screen.
                // MeditationSystem.showingForId & pickQueue remain in lockstep until the owner's synced choice arrives.
                return false;
            }
            return true;
        }

        private static bool PreAwakenConfirm(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            var pawn = winAwakenPawnField?.GetValue(__instance) as Pawn;
            int tier = (int)winAwakenTierField.GetValue(__instance);
            int chosen = (int)winAwakenChosenField.GetValue(__instance);
            var options = winAwakenOptionsField?.GetValue(__instance) as IList;
            if (pawn == null || options == null || chosen < 0 || chosen >= options.Count)
                return false;
            string pathName = (options[chosen] as Def)?.defName ?? "";
            DispatchAwakenFromWindow(__instance, pawn, tier, AwakenActionConfirm, pathName);
            return false;
        }

        private static bool PreAwakenForgo(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            var pawn = winAwakenPawnField?.GetValue(__instance) as Pawn;
            int tier = (int)winAwakenTierField.GetValue(__instance);
            if (pawn == null) return false;
            DispatchAwakenFromWindow(__instance, pawn, tier, AwakenActionForgo, "");
            return false;
        }

        private static bool PreAwakenDefer(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            var pawn = winAwakenPawnField?.GetValue(__instance) as Pawn;
            int tier = (int)winAwakenTierField.GetValue(__instance);
            if (pawn == null) return false;
            DispatchAwakenFromWindow(__instance, pawn, tier, AwakenActionDefer, "");
            return false;
        }

        private static bool PreAwakenRedeal(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            var pawn = winAwakenPawnField?.GetValue(__instance) as Pawn;
            int tier = (int)winAwakenTierField.GetValue(__instance);
            if (pawn == null) return false;
            DispatchAwakenFromWindow(__instance, pawn, tier, AwakenActionRedeal, "");
            return false;
        }

        private static void DispatchAwakenFromWindow(object winObj, Pawn pawn, int tier, int actionKind, string pathDefName)
        {
            int expectedRedeals = ReadRedeals(pawn);
            winAwakenResolvedField?.SetValue(winObj, true);
            suppressedAwakeningCloses.Add(winObj);
            SyncAwakeningAction(pawn, tier, actionKind, pathDefName ?? "", expectedRedeals);
            if (winObj is Window w)
                w.Close(true);
        }

        private static bool PreAwakenPostClose(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (suppressedAwakeningCloses.Remove(__instance))
                return false;

            bool resolved = winAwakenResolvedField != null && (bool)winAwakenResolvedField.GetValue(__instance);
            if (!resolved && MP.InInterface)
            {
                var pawn = winAwakenPawnField?.GetValue(__instance) as Pawn;
                int tier = winAwakenTierField != null ? (int)winAwakenTierField.GetValue(__instance) : 1;
                if (pawn != null)
                {
                    winAwakenResolvedField?.SetValue(__instance, true);
                    SyncAwakeningAction(pawn, tier, AwakenActionDismiss, "", ReadRedeals(pawn));
                }
            }
            return false;
        }

        private static int ReadRedeals(Pawn pawn)
        {
            var gc = GetGc();
            if (gc == null || pawn == null || gcGetMedMethod == null || medRedealsField == null)
                return 0;
            var med = gcGetMedMethod.Invoke(gc, new object[] { pawn, false });
            return med != null ? (int)medRedealsField.GetValue(med) : 0;
        }

        private static void CloseOpenAwakeningWindowsFor(Pawn pawn)
        {
            if (pawn == null || Find.WindowStack == null || windowAwakeningType == null)
                return;

            var windows = Find.WindowStack.Windows;
            if (windows == null) return;
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                var w = windows[i];
                if (w != null && w.GetType() == windowAwakeningType && winAwakenPawnField?.GetValue(w) as Pawn == pawn)
                {
                    winAwakenResolvedField?.SetValue(w, true);
                    suppressedAwakeningCloses.Add(w);
                    w.Close(false);
                }
            }
        }

        private static void SyncAwakeningAction(Pawn pawn, int tier, int actionKind, string chosenPathDefName, int expectedRedeals)
        {
            if (pawn == null || pawn.Dead) return;
            var gc = GetGc();
            if (gc == null || gcGetMedMethod == null) return;

            // Deduplicate simultaneous clicks by two players on the same pick or stale deal
            if (medSysShowingForIdField != null)
            {
                int showing = (int)medSysShowingForIdField.GetValue(null);
                if (showing != pawn.thingIDNumber)
                    return;
            }

            var med = gcGetMedMethod.Invoke(gc, new object[] { pawn, true });
            if (med == null) return;
            if (medRedealsField != null && (int)medRedealsField.GetValue(med) != expectedRedeals)
                return;

            CloseOpenAwakeningWindowsFor(pawn);

            switch (actionKind)
            {
                case AwakenActionConfirm:
                {
                    if (winAwakenRedealPawnIdField != null && (int)winAwakenRedealPawnIdField.GetValue(null) == pawn.thingIDNumber)
                        winAwakenRedealPawnIdField.SetValue(null, -1);

                    var pathDef = LookupDef(pathDefType, chosenPathDefName);
                    var psy = psycastsGetterMethod?.Invoke(null, new object[] { pawn });
                    if (psy != null && pathDef != null && hediffUnlockPathMethod != null)
                    {
                        var unlocked = hediffUnlockedPathsField?.GetValue(psy) as IList;
                        if (unlocked == null || !unlocked.Contains(pathDef))
                            hediffUnlockPathMethod.Invoke(psy, new object[] { pathDef });
                    }

                    tierSetTierMethod?.Invoke(null, new object[] { pawn, tier, true });
                    medRerollCountField?.SetValue(med, 0);
                    medPendingPickField?.SetValue(med, 0);

                    if (pathDef != null && medCardPathsField != null)
                    {
                        var cardPaths = medCardPathsField.GetValue(med) as IList;
                        if (cardPaths == null)
                        {
                            cardPaths = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(pathDefType));
                            medCardPathsField.SetValue(med, cardPaths);
                        }
                        cardPaths.Add(pathDef);
                    }

                    // Close logical pick BEFORE RepairStrippedCardPaths so any refunded OpenPick sets showingForId cleanly
                    medSysNotePickClosedMethod?.Invoke(null, new object[] { pawn });

                    bool repaired = medSysRepairStrippedMethod != null
                        && (bool)medSysRepairStrippedMethod.Invoke(null, new object[] { pawn, med, true });

                    if (PawnUtility.ShouldSendNotificationAbout(pawn))
                    {
                        SoundDefOf.Quest_Accepted.PlayOneShotOnCamera();
                        if (!repaired && pathDef != null)
                        {
                            int bonus = GetTierSpecPoints(tier);
                            string msg = "PS_MsgEmbraced".Translate(pawn.LabelShortCap, pathDef.label.CapitalizeFirst());
                            if (bonus > 0)
                                msg += "PS_MsgEmbracedBonus".Translate(bonus);
                            Messages.Message(msg, pawn, MessageTypeDefOf.PositiveEvent, false);
                        }
                    }

                    if (!repaired)
                        medSysShowNextPickMethod?.Invoke(null, null);
                    break;
                }
                case AwakenActionForgo:
                {
                    int pts = GetForgoPoints();
                    var spec = gcGetSpecMethod?.Invoke(gc, new object[] { pawn, true });
                    if (spec != null && specPointsField != null)
                        specPointsField.SetValue(spec, (int)specPointsField.GetValue(spec) + pts);

                    medRerollCountField?.SetValue(med, 0);
                    medPendingPickField?.SetValue(med, 0);

                    if (PawnUtility.ShouldSendNotificationAbout(pawn))
                    {
                        SoundDefOf.Quest_Accepted.PlayOneShotOnCamera();
                        Messages.Message("PS_MsgForgo".Translate(pawn.LabelShortCap, pts), pawn, MessageTypeDefOf.PositiveEvent, false);
                    }

                    medSysNotePickClosedMethod?.Invoke(null, new object[] { pawn });
                    medSysShowNextPickMethod?.Invoke(null, null);
                    break;
                }
                case AwakenActionDefer:
                {
                    medPendingPickField?.SetValue(med, tier);
                    if (medRerollCountField != null)
                        medRerollCountField.SetValue(med, (int)medRerollCountField.GetValue(med) + 1);

                    if (PawnUtility.ShouldSendNotificationAbout(pawn))
                        Messages.Message("PS_MsgDeferReroll".Translate(pawn.LabelShortCap), pawn, MessageTypeDefOf.NeutralEvent, false);

                    medSysNotePickClosedMethod?.Invoke(null, new object[] { pawn });
                    medSysShowNextPickMethod?.Invoke(null, null);
                    break;
                }
                case AwakenActionRedeal:
                {
                    winAwakenRedealPawnIdField?.SetValue(null, pawn.thingIDNumber);
                    if (medRedealsField != null)
                        medRedealsField.SetValue(med, (int)medRedealsField.GetValue(med) + 1);

                    // Clear showingForId first via NotePickClosed, then open the redealt pick cleanly on both peers
                    medSysNotePickClosedMethod?.Invoke(null, new object[] { pawn });
                    medSysOpenPickMethod?.Invoke(null, new object[] { pawn, tier, true });
                    break;
                }
                case AwakenActionDismiss:
                {
                    if (medPendingPickField != null && (int)medPendingPickField.GetValue(med) < tier)
                        medPendingPickField.SetValue(med, tier);

                    if (PawnUtility.ShouldSendNotificationAbout(pawn))
                        Messages.Message("PS_MsgCardsAside".Translate(pawn.LabelShortCap), pawn, MessageTypeDefOf.CautionInput, false);

                    medSysNotePickClosedMethod?.Invoke(null, new object[] { pawn });
                    medSysShowNextPickMethod?.Invoke(null, null);
                    break;
                }
            }
        }

        private static bool PreAlertPendingOnClick(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            if (Find.WindowStack != null && windowAwakeningType != null && !Find.WindowStack.IsOpen(windowAwakeningType))
            {
                var gc = GetGc();
                var list = alertPendingListField?.GetValue(__instance) as List<Pawn>;
                if (gc != null && list != null && gcGetMedMethod != null && medPendingPickField != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var p = list[i];
                        var med = gcGetMedMethod.Invoke(gc, new object[] { p, false });
                        if (med != null && (int)medPendingPickField.GetValue(med) > 0)
                        {
                            SyncReopenPick(p);
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        private static bool PreRosterReopenPick(Pawn p)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (p != null) SyncReopenPick(p);
            return false;
        }

        private static void SyncReopenPick(Pawn pawn)
        {
            if (pawn == null || pawn.Dead) return;
            var gc = GetGc();
            if (gc == null || gcGetMedMethod == null || medPendingPickField == null) return;

            var med = gcGetMedMethod.Invoke(gc, new object[] { pawn, false });
            if (med == null) return;

            int pendingTier = (int)medPendingPickField.GetValue(med);
            if (pendingTier <= 0) return;

            medPendingPickField.SetValue(med, 0);
            medSysOpenPickMethod?.Invoke(null, new object[] { pawn, pendingTier, false });
            rosterInvalidateMethod?.Invoke(null, null);
        }

        // =========================================================================
        // Pillar J: Helpers & Lifecycle Cleanup
        // =========================================================================

        private static void StopMultiplayerFinalizer()
        {
            try
            {
                ClearTransientStatics();
                gcCachedInstanceField?.SetValue(null, null);
                gcCachedGameField?.SetValue(null, null);
                medSysResetPickQueueMethod?.Invoke(null, null);
                (forcedMedActiveField?.GetValue(null) as HashSet<Pawn>)?.Clear();
            }
            catch (Exception ex)
            {
                Log.Warning(LogPrefix + "StopMultiplayer cleanup error: " + ex);
            }
        }

        private static void ClearTransientStatics()
        {
            suppressedAwakeningCloses.Clear();
            winAwakenRedealPawnIdField?.SetValue(null, -1);
            castScalingDepthField?.SetValue(null, 0);
            castScalingSensPawnField?.SetValue(null, null);
            castScalingSensFactorField?.SetValue(null, 1f);
            perfCacheBumpMethod?.Invoke(null, null);
        }

        private static object GetGc() => gcInstanceProp?.GetValue(null);

        private static Def LookupDef(Type defType, string defName)
        {
            if (defType == null || string.IsNullOrEmpty(defName)) return null;
            return GenDefDatabase.GetDefSilentFail(defType, defName, false);
        }

        private static int GetForgoPoints()
        {
            var s = modSettingsField?.GetValue(null);
            return (s != null && settingsForgoPointsField != null) ? (int)settingsForgoPointsField.GetValue(s) : 4;
        }

        private static int GetTierSpecPoints(int tier)
        {
            var s = modSettingsField?.GetValue(null);
            if (tier == 2) return (s != null && settingsTier2SpecField != null) ? (int)settingsTier2SpecField.GetValue(s) : 0;
            if (tier == 3) return (s != null && settingsTier3SpecField != null) ? (int)settingsTier3SpecField.GetValue(s) : 0;
            return tier >= 4 ? 3 : 0;
        }

        private static int ComparePawnId(Pawn a, Pawn b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            return a.thingIDNumber.CompareTo(b.thingIDNumber);
        }

        private static int CompareDefName(Def a, Def b)
        {
            return string.CompareOrdinal(a?.defName, b?.defName);
        }
    }
}
