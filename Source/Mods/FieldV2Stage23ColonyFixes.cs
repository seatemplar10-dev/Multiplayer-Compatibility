using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Phase 3 Fix Wave 2B — Stage 2-3 Uncovered & New Colony Mods (2026-12-27)
    //
    //  1. blackphoenix.whereabouts
    //  2. tlupatac.driveby
    //  3. dimonsever000.anomalyjanusmask
    //  4. dimonsever000.ideologybiomes
    //  5. ferny.worldbuilder
    //  6. segaswolf.pawneditor.fork
    //  7. mumei.signs
    //  8. keshash.layeredwalldestruction
    //  9. vanillaexpanded.viesas
    // 10. eagleowl.mercenaryoutpostsexpanded
    // 11. shunter.bettertradersguild
    // 12. cyanobot.toddlers
    // 13. ferny.themingformodpack
    // 14. shunter.medicwarcasket
    // 15. gilith.newritualreward
    // 16. s4.imtryingtosaveyou
    // 17. alma.tossem
    // 18. lucius.tilefilters
    // 19. paddy.rimblings
    // 20. wailor.jettisoncorpses
    // 21. lebek.workhistory
    // 22. mrbeverage.shiftchange
    // 23. onofre150.me.vaccines
    // 24. dprtf.darkpsychicrituals.sentinel
    // =========================================================================

    // -------------------------------------------------------------------------
    // 1. blackphoenix.whereabouts (3840582908)
    // -------------------------------------------------------------------------
    [MpCompatFor("blackphoenix.whereabouts")]
    internal class FieldV2Whereabouts
    {
        private const string Tag = "[MPCompat - Whereabouts] ";

        private static Type tDialog;
        private static Type tSearchPlan;
        private static Type tSearchMethod;
        private static Type tQuestPart;
        private static Type tArrivalVisit;

        private static FieldInfo fPlanPawn;
        private static FieldInfo fPlanMethod;
        private static FieldInfo fDialogLastResult;
        private static FieldInfo fDialogLastResultPawn;
        private static FieldInfo fArrivalSettlement;

        private static MethodInfo mSearchPlanFor;
        private static MethodInfo mUtilityExecute;
        private static MethodInfo mHasActiveSearch;
        private static MethodInfo mHasActiveWatch;
        private static MethodInfo mDialogRebuild;
        private static PropertyInfo pPartCanCancel;
        private static MethodInfo mPartCancel;

        public FieldV2Whereabouts(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                tDialog = AccessTools.TypeByName("Whereabouts.Dialog_Whereabouts");
                tSearchPlan = AccessTools.TypeByName("Whereabouts.SearchPlan");
                tSearchMethod = AccessTools.TypeByName("Whereabouts.SearchMethod");
                tQuestPart = AccessTools.TypeByName("Whereabouts.QuestPart_Whereabouts");
                tArrivalVisit = AccessTools.TypeByName("Whereabouts.CaravanArrivalAction_WhereaboutsVisit");
                var tUtility = AccessTools.TypeByName("Whereabouts.WhereaboutsUtility");

                if (tSearchPlan != null && tSearchMethod != null && tUtility != null)
                {
                    fPlanPawn = AccessTools.Field(tSearchPlan, "pawn");
                    fPlanMethod = AccessTools.Field(tSearchPlan, "method");
                    mSearchPlanFor = AccessTools.DeclaredMethod(tSearchPlan, "For", new[] { typeof(Pawn), tSearchMethod });
                    mUtilityExecute = AccessTools.DeclaredMethod(tUtility, "Execute", new[] { tSearchPlan, typeof(Map) });
                    mHasActiveSearch = AccessTools.DeclaredMethod(tUtility, "HasActiveSearch", new[] { typeof(Pawn) });
                    mHasActiveWatch = AccessTools.DeclaredMethod(tUtility, "HasActiveWatch", new[] { typeof(Pawn) });

                    if (tDialog != null)
                    {
                        fDialogLastResult = AccessTools.Field(tDialog, "lastResult");
                        fDialogLastResultPawn = AccessTools.Field(tDialog, "lastResultPawn");
                        mDialogRebuild = AccessTools.DeclaredMethod(tDialog, "Rebuild");
                    }

                    if (mUtilityExecute != null && mSearchPlanFor != null && fPlanPawn != null && fPlanMethod != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Whereabouts), nameof(SyncExecuteWhereabouts));
                        h.Patch(mUtilityExecute, prefix: new HarmonyMethod(typeof(FieldV2Whereabouts), nameof(PreUtilityExecute)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "Failed to resolve WhereaboutsUtility.Execute sync handles.");
                    }
                }

                if (tQuestPart != null)
                {
                    pPartCanCancel = AccessTools.Property(tQuestPart, "CanCancel");
                    mPartCancel = AccessTools.DeclaredMethod(tQuestPart, "Cancel");
                    if (mPartCancel != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Whereabouts), nameof(SyncCancelWhereabouts));
                        h.Patch(mPartCancel, prefix: new HarmonyMethod(typeof(FieldV2Whereabouts), nameof(PrePartCancel)));
                        patched++;
                    }
                }

                if (tArrivalVisit != null)
                {
                    fArrivalSettlement = AccessTools.Field(tArrivalVisit, "settlement");
                    if (fArrivalSettlement != null)
                    {
                        MP.RegisterSyncWorker<CaravanArrivalAction>(SyncCaravanArrivalWhereaboutsVisit, tArrivalVisit, shouldConstruct: true);
                        patched++;
                    }
                }

                var mStranded = tUtility != null ? AccessTools.DeclaredMethod(tUtility, "TryMakeStrandedThreat") : null;
                if (mStranded != null)
                {
                    h.Patch(mStranded, transpiler: new HarmonyMethod(typeof(FieldV2Whereabouts), nameof(TranspileTryMakeStrandedThreat)));
                    patched++;
                }

                Log.Message(Tag + $"Patched {patched} Whereabouts targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreUtilityExecute(object plan, Map payMap, ref string __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (plan == null)
                return false;

            var pawn = fPlanPawn?.GetValue(plan) as Pawn;
            var methodObj = fPlanMethod?.GetValue(plan);
            if (pawn != null && methodObj != null)
                SyncExecuteWhereabouts(pawn.thingIDNumber, Convert.ToInt32(methodObj), payMap);

            __result = null;
            return false;
        }

        private static void SyncExecuteWhereabouts(int pawnThingId, int methodValue, Map payMap)
        {
            if (pawnThingId < 0 || tSearchMethod == null || mSearchPlanFor == null || mUtilityExecute == null)
                return;
            if (payMap != null && (Find.Maps == null || !Find.Maps.Contains(payMap)))
                return;

            Pawn pawn = null;
            var worldPawns = Find.WorldPawns?.AllPawnsAliveOrDead;
            if (worldPawns != null)
            {
                for (int i = 0; i < worldPawns.Count; i++)
                {
                    var p = worldPawns[i];
                    if (p != null && p.thingIDNumber == pawnThingId)
                    {
                        pawn = p;
                        break;
                    }
                }
            }
            if (pawn == null)
            {
                var allPawns = PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead;
                if (allPawns != null)
                {
                    for (int i = 0; i < allPawns.Count; i++)
                    {
                        var p = allPawns[i];
                        if (p != null && p.thingIDNumber == pawnThingId)
                        {
                            pawn = p;
                            break;
                        }
                    }
                }
            }
            if (pawn == null)
                return;

            var methodEnum = Enum.ToObject(tSearchMethod, methodValue);
            bool isWatch = string.Equals(methodEnum?.ToString(), "Watch", StringComparison.Ordinal);
            if (isWatch && mHasActiveWatch != null && (bool)mHasActiveWatch.Invoke(null, new object[] { pawn }))
                return;
            if (!isWatch && mHasActiveSearch != null && (bool)mHasActiveSearch.Invoke(null, new object[] { pawn }))
                return;

            var plan = mSearchPlanFor.Invoke(null, new[] { (object)pawn, methodEnum });
            if (plan == null)
                return;

            var res = mUtilityExecute.Invoke(null, new[] { plan, (object)payMap }) as string;
            if (res != null && MP.IsExecutingSyncCommandIssuedBySelf)
                RefreshOpenWhereaboutsDialogs(res, pawn);
        }

        private static bool PrePartCancel(QuestPart __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            int questId = __instance?.quest?.id ?? -1;
            if (questId >= 0)
                SyncCancelWhereabouts(questId);
            return false;
        }

        private static void SyncCancelWhereabouts(int questId)
        {
            if (questId < 0 || tQuestPart == null || mPartCancel == null || Find.QuestManager == null)
                return;

            var quests = Find.QuestManager.QuestsListForReading;
            if (quests == null)
                return;

            for (int i = 0; i < quests.Count; i++)
            {
                var q = quests[i];
                if (q == null || q.id != questId)
                    continue;

                var parts = q.PartsListForReading;
                if (parts == null)
                    break;

                for (int j = 0; j < parts.Count; j++)
                {
                    var part = parts[j];
                    if (part == null || !tQuestPart.IsInstanceOfType(part))
                        continue;

                    if (pPartCanCancel != null && !(bool)pPartCanCancel.GetValue(part))
                        return;

                    mPartCancel.Invoke(part, null);
                    RefreshOpenWhereaboutsDialogs(null, null);
                    return;
                }
                break;
            }
        }

        private static void RefreshOpenWhereaboutsDialogs(string lastResult, Pawn lastResultPawn)
        {
            if (tDialog == null || Find.WindowStack == null)
                return;

            var windows = Find.WindowStack.Windows;
            for (int i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                if (w != null && tDialog.IsInstanceOfType(w))
                {
                    if (lastResult != null && fDialogLastResult != null && fDialogLastResultPawn != null)
                    {
                        fDialogLastResult.SetValue(w, lastResult);
                        fDialogLastResultPawn.SetValue(w, lastResultPawn);
                    }
                    mDialogRebuild?.Invoke(w, null);
                }
            }
        }

        private static void SyncCaravanArrivalWhereaboutsVisit(SyncWorker sync, ref CaravanArrivalAction action)
        {
            if (action == null || fArrivalSettlement == null)
                return;

            var settlement = fArrivalSettlement.GetValue(action) as Settlement;
            sync.Bind(ref settlement);
            if (!sync.isWriting)
                fArrivalSettlement.SetValue(action, settlement);
        }

        private static IEnumerable<CodeInstruction> TranspileTryMakeStrandedThreat(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(FieldV2Whereabouts), nameof(DeterministicRandomOrderSiteParts));
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                    && ins.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(GenCollection)
                    && mi.Name == nameof(GenCollection.InRandomOrder)
                    && mi.IsGenericMethod
                    && mi.GetGenericArguments().Length == 1
                    && mi.GetGenericArguments()[0] == typeof(SitePartDef)
                    && mi.GetParameters().Length == 2)
                {
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                    replaced++;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced == 0)
                Log.Error(Tag + "TranspileTryMakeStrandedThreat did not match GenCollection.InRandomOrder<SitePartDef>.");
        }

        private static IEnumerable<SitePartDef> DeterministicRandomOrderSiteParts(IEnumerable<SitePartDef> source, IList<SitePartDef> workingList)
        {
            if (MP.IsInMultiplayer && source != null)
            {
                var sorted = source.OrderBy(d => d?.defName ?? string.Empty, StringComparer.Ordinal).ToList();
                return sorted.InRandomOrder(workingList);
            }
            return source.InRandomOrder(workingList);
        }
    }

    // -------------------------------------------------------------------------
    // 2. tlupatac.driveby (3857557025)
    // -------------------------------------------------------------------------
    [MpCompatFor("tlupatac.driveby")]
    internal class FieldV2Driveby
    {
        private const string Tag = "[MPCompat - Driveby] ";

        private static FieldInfo fSupportedByDef;
        private static FieldInfo fPendingGizmoRecache;
        private static FieldInfo fDefsByVehicle;
        private static FieldInfo fUseLocalIdsOverride;
        private static FieldInfo fNextThingId;

        private static FieldInfo fStashTurrets;
        private static FieldInfo fTurretKey;
        private static FieldInfo fTurretLastDefBuildTick;
        private static FieldInfo fCeStates;
        private static FieldInfo fCeReloadDoneTick;
        private static MethodInfo mCeStatesTryGetValue;
        private static MethodInfo mCeStatesGetOrCreateValue;
        private static FieldInfo fTurretVehicle;
        private static MethodInfo mCompVehicleTurretsGetter;

        private sealed class PendingDrivebyState
        {
            public readonly Dictionary<string, int> BuildTicks = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> CeReloadTicks = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private static readonly ConditionalWeakTable<object, PendingDrivebyState> PendingByComp =
            new ConditionalWeakTable<object, PendingDrivebyState>();

        private struct SupportedWeaponProbeState
        {
            public bool Guarded;
            public bool UsedOverride;
            public bool PrevUseLocalIdsOverride;
            public int SavedNextThingId;
        }

        public FieldV2Driveby(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                var tApi = AccessTools.TypeByName("Driveby.DrivebyAPI");
                var tUtil = AccessTools.TypeByName("Driveby.DrivebyUtility");
                var tSaveState = AccessTools.TypeByName("Driveby.DrivebySaveState");
                var tTurret = AccessTools.TypeByName("Driveby.DrivebyTurret");
                var tCeHandler = AccessTools.TypeByName("Driveby.CE.CEWeaponHandler");

                fUseLocalIdsOverride = AccessTools.Field("Multiplayer.Client.Patches.UniqueIdsPatch:useLocalIdsOverride");
                fNextThingId = AccessTools.Field(typeof(UniqueIDsManager), "nextThingID");

                if (tApi != null)
                {
                    fSupportedByDef = AccessTools.Field(tApi, "supportedByDef");
                    var mIsSupported = AccessTools.DeclaredMethod(tApi, "IsSupportedWeaponDef", new[] { typeof(ThingDef) });
                    if (mIsSupported != null && fSupportedByDef != null && (fUseLocalIdsOverride != null || fNextThingId != null))
                    {
                        h.Patch(mIsSupported,
                            prefix: new HarmonyMethod(typeof(FieldV2Driveby), nameof(PreIsSupportedWeaponDef)),
                            finalizer: new HarmonyMethod(typeof(FieldV2Driveby), nameof(FinIsSupportedWeaponDef)));
                        patched++;
                    }
                }

                if (tUtil != null)
                {
                    fPendingGizmoRecache = AccessTools.Field(tUtil, "pendingGizmoRecache");
                    fDefsByVehicle = AccessTools.Field(tUtil, "defsByVehicle");
                }

                if (tCeHandler != null)
                {
                    fCeStates = AccessTools.Field(tCeHandler, "states");
                    var tReloadState = AccessTools.Inner(tCeHandler, "ReloadState");
                    if (tReloadState != null)
                        fCeReloadDoneTick = AccessTools.Field(tReloadState, "reloadDoneTick");
                    if (fCeStates != null)
                    {
                        mCeStatesTryGetValue = AccessTools.Method(fCeStates.FieldType, "TryGetValue");
                        mCeStatesGetOrCreateValue = AccessTools.Method(fCeStates.FieldType, "GetOrCreateValue");
                    }
                }

                if (tSaveState != null && tTurret != null)
                {
                    var tStash = AccessTools.Inner(tSaveState, "Stash");
                    fStashTurrets = tStash != null ? AccessTools.Field(tStash, "turrets") : null;
                    fTurretKey = AccessTools.Field(tTurret, "key");
                    fTurretLastDefBuildTick = AccessTools.Field(tTurret, "lastDefBuildTick");
                    fTurretVehicle = AccessTools.Field(tTurret, "vehicle");
                    if (fTurretVehicle != null)
                        mCompVehicleTurretsGetter = AccessTools.PropertyGetter(fTurretVehicle.FieldType, "CompVehicleTurrets");

                    var mExpose = AccessTools.DeclaredMethod(tSaveState, "ExposeAutoTargetOff");
                    if (mExpose != null && fStashTurrets != null && fTurretKey != null && fTurretLastDefBuildTick != null)
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(typeof(FieldV2Driveby), nameof(PostExposeAutoTargetOff)));
                        patched++;
                    }

                    var mRefresh = AccessTools.DeclaredMethod(tTurret, "Refresh", new[] { typeof(bool) });
                    if (mRefresh != null && fTurretKey != null && fTurretLastDefBuildTick != null)
                    {
                        h.Patch(mRefresh,
                            prefix: new HarmonyMethod(typeof(FieldV2Driveby), nameof(PreDrivebyTurretRefresh)),
                            postfix: new HarmonyMethod(typeof(FieldV2Driveby), nameof(PostDrivebyTurretRefresh)));
                        patched++;
                    }
                }

                Track2SMF.RegisterReset(ResetStatics);
                MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                patched++;

                Log.Message(Tag + $"Patched {patched} Driveby targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static void PreIsSupportedWeaponDef(ThingDef weaponDef, out SupportedWeaponProbeState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || weaponDef == null || !weaponDef.IsRangedWeapon)
                return;

            var cache = fSupportedByDef?.GetValue(null) as IDictionary;
            if (cache != null && cache.Contains(weaponDef))
                return;

            if (fUseLocalIdsOverride != null)
            {
                __state.Guarded = true;
                __state.UsedOverride = true;
                __state.PrevUseLocalIdsOverride = (bool)fUseLocalIdsOverride.GetValue(null);
                fUseLocalIdsOverride.SetValue(null, true);
                Rand.PushState(Gen.HashCombineInt(weaponDef.shortHash, 0x4D42));
                return;
            }

            var uids = Find.UniqueIDsManager;
            if (uids == null || fNextThingId == null)
                return;

            __state.Guarded = true;
            __state.SavedNextThingId = (int)fNextThingId.GetValue(uids);
            Rand.PushState(Gen.HashCombineInt(weaponDef.shortHash, 0x4D42));
        }

        private static Exception FinIsSupportedWeaponDef(Exception __exception, SupportedWeaponProbeState __state)
        {
            if (__state.Guarded)
            {
                if (__state.UsedOverride && fUseLocalIdsOverride != null)
                {
                    fUseLocalIdsOverride.SetValue(null, __state.PrevUseLocalIdsOverride);
                }
                else
                {
                    var uids = Find.UniqueIDsManager;
                    if (uids != null && fNextThingId != null)
                        fNextThingId.SetValue(uids, __state.SavedNextThingId);
                }
                Rand.PopState();
            }
            return __exception;
        }

        private static void PostExposeAutoTargetOff(object comp, object stash)
        {
            if (comp == null || !MP.IsInMultiplayer)
                return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                List<string> keys = null;
                List<int> buildTicks = null;
                List<int> ceReloadTicks = null;

                if (stash != null && fStashTurrets?.GetValue(stash) is IList turrets && turrets.Count > 0)
                {
                    keys = new List<string>(turrets.Count);
                    buildTicks = new List<int>(turrets.Count);
                    ceReloadTicks = new List<int>(turrets.Count);

                    object ceTable = fCeStates?.GetValue(null);
                    for (int i = 0; i < turrets.Count; i++)
                    {
                        var t = turrets[i];
                        if (t == null) continue;
                        var key = fTurretKey.GetValue(t) as string;
                        if (string.IsNullOrEmpty(key)) continue;

                        int bTick = (int)fTurretLastDefBuildTick.GetValue(t);
                        int rTick = -1;
                        if (ceTable != null && mCeStatesTryGetValue != null && fCeReloadDoneTick != null)
                        {
                            var args = new object[] { t, null };
                            if ((bool)mCeStatesTryGetValue.Invoke(ceTable, args) && args[1] != null)
                                rTick = (int)fCeReloadDoneTick.GetValue(args[1]);
                        }

                        keys.Add(key);
                        buildTicks.Add(bTick);
                        ceReloadTicks.Add(rTick);
                    }
                }

                Scribe_Collections.Look(ref keys, "mpDrivebyKeys", LookMode.Value);
                Scribe_Collections.Look(ref buildTicks, "mpDrivebyBuildTicks", LookMode.Value);
                Scribe_Collections.Look(ref ceReloadTicks, "mpDrivebyCeReloadTicks", LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                List<string> keys = null;
                List<int> buildTicks = null;
                List<int> ceReloadTicks = null;

                Scribe_Collections.Look(ref keys, "mpDrivebyKeys", LookMode.Value);
                Scribe_Collections.Look(ref buildTicks, "mpDrivebyBuildTicks", LookMode.Value);
                Scribe_Collections.Look(ref ceReloadTicks, "mpDrivebyCeReloadTicks", LookMode.Value);

                PendingByComp.Remove(comp);
                if (keys != null && buildTicks != null && keys.Count > 0)
                {
                    var state = new PendingDrivebyState();
                    int n = Math.Min(keys.Count, buildTicks.Count);
                    for (int i = 0; i < n; i++)
                    {
                        var k = keys[i];
                        if (string.IsNullOrEmpty(k)) continue;
                        state.BuildTicks[k] = buildTicks[i];
                        if (ceReloadTicks != null && i < ceReloadTicks.Count && ceReloadTicks[i] >= 0)
                            state.CeReloadTicks[k] = ceReloadTicks[i];
                    }
                    PendingByComp.Add(comp, state);
                }
            }
        }

        private static void PreDrivebyTurretRefresh(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fTurretVehicle == null || mCompVehicleTurretsGetter == null)
                return;

            var vehicle = fTurretVehicle.GetValue(__instance);
            if (vehicle == null)
                return;

            var comp = mCompVehicleTurretsGetter.Invoke(vehicle, null);
            if (comp == null || !PendingByComp.TryGetValue(comp, out var state))
                return;

            var key = fTurretKey?.GetValue(__instance) as string;
            if (string.IsNullOrEmpty(key))
                return;

            if (state.CeReloadTicks.TryGetValue(key, out int savedReloadTick))
            {
                var ceTable = fCeStates?.GetValue(null);
                if (ceTable != null && mCeStatesGetOrCreateValue != null && fCeReloadDoneTick != null)
                {
                    var rs = mCeStatesGetOrCreateValue.Invoke(ceTable, new[] { __instance });
                    if (rs != null)
                        fCeReloadDoneTick.SetValue(rs, savedReloadTick);
                }
                state.CeReloadTicks.Remove(key);
            }
        }

        private static void PostDrivebyTurretRefresh(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fTurretVehicle == null || mCompVehicleTurretsGetter == null)
                return;

            var vehicle = fTurretVehicle.GetValue(__instance);
            if (vehicle == null)
                return;

            var comp = mCompVehicleTurretsGetter.Invoke(vehicle, null);
            if (comp == null || !PendingByComp.TryGetValue(comp, out var state))
                return;

            var key = fTurretKey?.GetValue(__instance) as string;
            if (string.IsNullOrEmpty(key))
                return;

            if (state.BuildTicks.TryGetValue(key, out int savedBuildTick))
            {
                fTurretLastDefBuildTick?.SetValue(__instance, savedBuildTick);
                state.BuildTicks.Remove(key);
            }

            if (state.BuildTicks.Count == 0 && state.CeReloadTicks.Count == 0)
                PendingByComp.Remove(comp);
        }

        private static void ResetStatics()
        {
            try
            {
                if (fSupportedByDef?.GetValue(null) is IDictionary d1) d1.Clear();
                if (fDefsByVehicle?.GetValue(null) is IDictionary d2) d2.Clear();
                var pending = fPendingGizmoRecache?.GetValue(null);
                if (pending != null)
                    AccessTools.Method(pending.GetType(), "Clear")?.Invoke(pending, null);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + $"ResetStatics warning: {ex.Message}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 3. dimonsever000.anomalyjanusmask (3852312543)
    // -------------------------------------------------------------------------
    [MpCompatFor("dimonsever000.anomalyjanusmask")]
    internal class FieldV2AnomalyJanusMask
    {
        private const string Tag = "[MPCompat - AnomalyJanusMask] ";

        private static Type tCompDeactivate;
        private static PropertyInfo pDeactivatable;
        private static FieldInfo fDispPawn;
        private static FieldInfo fDispThis;

        public FieldV2AnomalyJanusMask(ModContentPack mod)
        {
            try
            {
                tCompDeactivate = AccessTools.TypeByName("JanusMask.CompDeactivateJanusMask");
                if (tCompDeactivate == null) return;

                pDeactivatable = AccessTools.Property(tCompDeactivate, "Deactivatable");
                var dispT = AccessTools.Inner(tCompDeactivate, "<>c__DisplayClass12_0");
                var mLambda = dispT != null ? AccessTools.DeclaredMethod(dispT, "<OrderDeactivation>b__0") : null;
                fDispPawn = dispT != null ? AccessTools.Field(dispT, "pawn") : null;
                fDispThis = dispT != null ? AccessTools.Field(dispT, "<>4__this") : null;

                if (mLambda != null && fDispPawn != null && fDispThis != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2AnomalyJanusMask), nameof(SyncOrderDeactivation));
                    MpCompat.harmony.Patch(mLambda, prefix: new HarmonyMethod(typeof(FieldV2AnomalyJanusMask), nameof(PreOrderDeactivationConfirm)));
                    Log.Message(Tag + "Patched CompDeactivateJanusMask.OrderDeactivation confirmation lambda.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve CompDeactivateJanusMask.<>c__DisplayClass12_0.<OrderDeactivation>b__0.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreOrderDeactivationConfirm(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var pawn = fDispPawn?.GetValue(__instance) as Pawn;
            var comp = fDispThis?.GetValue(__instance) as ThingComp;
            if (pawn != null && comp?.parent != null)
                SyncOrderDeactivation(comp.parent, pawn);
            return false;
        }

        private static void SyncOrderDeactivation(Thing parent, Pawn pawn)
        {
            if (parent == null || !parent.Spawned || parent.Destroyed)
                return;
            if (pawn == null || !pawn.Spawned || pawn.Dead || pawn.Destroyed || pawn.jobs == null)
                return;
            if (parent is not ThingWithComps twc || tCompDeactivate == null)
                return;

            ThingComp comp = null;
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (tCompDeactivate.IsInstanceOfType(comps[i]))
                {
                    comp = comps[i];
                    break;
                }
            }
            if (comp == null)
                return;
            if (pDeactivatable != null && !(bool)pDeactivatable.GetValue(comp))
                return;

            if (pawn.TryFindReserveAndReachableOfDef(ThingDefOf.Shard, out var shard))
            {
                var job = JobMaker.MakeJob(JobDefOf.InteractThing, parent, shard);
                job.count = 1;
                job.playerForced = true;
                pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 4. dimonsever000.ideologybiomes (3852869737)
    // -------------------------------------------------------------------------
    [MpCompatFor("dimonsever000.ideologybiomes")]
    internal class FieldV2IdeologyBiomes
    {
        private const string Tag = "[MPCompat - IdeologyBiomes] ";

        public FieldV2IdeologyBiomes(ModContentPack mod)
        {
            try
            {
                var tPatch = AccessTools.TypeByName("IdeologyBiomes.Patches.IdeoFoundation_AddRitualsForMemes_IdeologyBiomesPatch");
                var mAddBiomes = tPatch != null ? AccessTools.DeclaredMethod(tPatch, "<Postfix>g__AddBiomes|2_5") : null;
                if (mAddBiomes != null)
                {
                    MpCompat.harmony.Patch(mAddBiomes, transpiler: new HarmonyMethod(typeof(FieldV2IdeologyBiomes), nameof(TranspileAddBiomes)));
                    Log.Message(Tag + "Patched IdeoFoundation_AddRitualsForMemes_IdeologyBiomesPatch.<Postfix>g__AddBiomes|2_5.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve IdeoFoundation_AddRitualsForMemes_IdeologyBiomesPatch.<Postfix>g__AddBiomes|2_5.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static IEnumerable<CodeInstruction> TranspileAddBiomes(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(FieldV2IdeologyBiomes), nameof(DeterministicBiomeList));
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                    && ins.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(Enumerable)
                    && mi.Name == nameof(Enumerable.ToList)
                    && mi.IsGenericMethod
                    && mi.GetGenericArguments().Length == 1
                    && mi.GetGenericArguments()[0] == typeof(BiomeDef))
                {
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                    replaced++;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced == 0)
                Log.Error(Tag + "TranspileAddBiomes did not match Enumerable.ToList<BiomeDef>.");
        }

        private static List<BiomeDef> DeterministicBiomeList(IEnumerable<BiomeDef> source)
        {
            if (MP.IsInMultiplayer && source != null)
                return source.OrderBy(b => b?.defName ?? string.Empty, StringComparer.Ordinal).ToList();
            return source.ToList();
        }
    }

    // -------------------------------------------------------------------------
    // 5. ferny.worldbuilder (3522102833)
    // -------------------------------------------------------------------------
    [MpCompatFor("ferny.worldbuilder")]
    internal class FieldV2Worldbuilder
    {
        private const string Tag = "[MPCompat - Worldbuilder] ";
        private static int lastRejectFrame = -1000;

        public FieldV2Worldbuilder(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;
                var blockVoid = new HarmonyMethod(typeof(FieldV2Worldbuilder), nameof(BlockInMpPlayingVoid));
                var blockBool = new HarmonyMethod(typeof(FieldV2Worldbuilder), nameof(BlockInMpPlayingBool));

                void PatchVoid(string typeName, string methodName, Type[] args = null)
                {
                    var t = AccessTools.TypeByName(typeName);
                    var m = t != null ? (args != null ? AccessTools.DeclaredMethod(t, methodName, args) : AccessTools.DeclaredMethod(t, methodName)) : null;
                    if (m != null)
                    {
                        h.Patch(m, prefix: blockVoid);
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + $"Missing target {typeName}:{methodName}");
                    }
                }

                void PatchBool(string typeName, string methodName, Type[] args = null)
                {
                    var t = AccessTools.TypeByName(typeName);
                    var m = t != null ? (args != null ? AccessTools.DeclaredMethod(t, methodName, args) : AccessTools.DeclaredMethod(t, methodName)) : null;
                    if (m != null)
                    {
                        h.Patch(m, prefix: blockBool);
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + $"Missing target {typeName}:{methodName}");
                    }
                }

                // Block live in-game world/map/faction/population/tile-brush/customization commits in MP
                PatchVoid("Worldbuilder.Window_AddFaction", "Spawn");
                PatchVoid("Worldbuilder.Window_ManageFactions", "DeleteSettlement", new[] { typeof(Settlement) });
                PatchVoid("Worldbuilder.Window_ManageFactions", "RemoveFaction", new[] { typeof(Faction) });
                PatchBool("Worldbuilder.Window_ManageFactions", "CreateSettlementAction", new[] { typeof(GlobalTargetInfo) });
                PatchVoid("Worldbuilder.Window_PopulationEditor", "Save");
                PatchVoid("Worldbuilder.Window_MapEditor", "PaintTile", new[] { typeof(PlanetTile) });
                PatchVoid("Worldbuilder.TileBrushSessionManager", "OpenEditor", new[] { typeof(Map) });
                PatchVoid("Worldbuilder.TileBrushController", "BeginStroke", new[] { typeof(IntVec3) });
                PatchVoid("Worldbuilder.TileBrushController", "ApplyCell", new[] { typeof(IntVec3) });
                PatchBool("Worldbuilder.TileBrushController", "Undo");
                PatchBool("Worldbuilder.TileBrushController", "Redo");
                PatchVoid("Worldbuilder.Window_StoryEditor", "Save");
                PatchVoid("Worldbuilder.Window_MapTextEditor", "AddFeature");
                PatchVoid("Worldbuilder.Window_MapTextEditor", "RemoveFeature");
                PatchVoid("Worldbuilder.Window_MapTextEditor", "SaveChanges", new[] { typeof(PlanetTile) });
                PatchVoid("Worldbuilder.Window_PawnCustomization", "SaveIndividualChanges");
                PatchVoid("Worldbuilder.Window_ThingCustomization", "SaveIndividualChanges");
                // Vlad List 2 Row 87: live preview, Reset, SaveFactionDefault, SaveMapAll, SaveToPreset all mutate saved StyleDef/collections
                PatchVoid("Worldbuilder.Window_ThingCustomization", "ApplyVisualChanges");
                PatchVoid("Worldbuilder.Window_ThingCustomization", "RestoreOriginalState");
                tWinThingCust = AccessTools.TypeByName("Worldbuilder.Window_ThingCustomization");
                if (tWinThingCust != null)
                {
                    var mWinAdd = AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
                    if (mWinAdd != null)
                    {
                        h.Patch(mWinAdd, prefix: new HarmonyMethod(typeof(FieldV2Worldbuilder), nameof(PreBlockThingCustAdd)) { priority = Priority.First });
                        patched++;
                    }
                }
                var tThingGiz = AccessTools.TypeByName("Worldbuilder.Thing_GetGizmos_Patch");
                var mMakeCustGiz = tThingGiz != null ? AccessTools.DeclaredMethod(tThingGiz, "MakeCustomizeThingGizmo") : null;
                if (mMakeCustGiz != null)
                {
                    h.Patch(mMakeCustGiz, postfix: new HarmonyMethod(typeof(FieldV2Worldbuilder), nameof(PostCustomizeThingGizmo)));
                    patched++;
                }
                PatchVoid("Worldbuilder.Window_SettlementCustomization", "SaveIndividualChanges");
                PatchVoid("Worldbuilder.Window_SettlementCustomization", "SaveToFaction");
                PatchVoid("Worldbuilder.Window_FactionCustomization", "SaveIndividualChanges");
                PatchVoid("Worldbuilder.Window_MapMarkerCustomization", "SaveIndividualChanges");
                PatchVoid("Worldbuilder.Window_SettlementCustomization", "DeleteSettlement");
                PatchVoid("Worldbuilder.WorldGizmoUtility_WorldUIOnGUI_Patch", "AddMarkerAction", new[] { typeof(PlanetTile) });
                PatchVoid("Worldbuilder.SettlementActionUtility", "BeginRelocate", new[] { typeof(Settlement) });
                var mMarkerGizmos = AccessTools.DeclaredMethod(AccessTools.TypeByName("Worldbuilder.WorldObject_MapMarker"), "GetGizmos");
                if (mMarkerGizmos != null)
                {
                    h.Patch(mMarkerGizmos, postfix: new HarmonyMethod(typeof(FieldV2Worldbuilder), nameof(PostMapMarkerGizmos)));
                    patched++;
                }

                // Multifaction Faction.OfPlayer guards
                var tCust = AccessTools.TypeByName("Worldbuilder.CustomizationDataCollections");
                var mTryAssign = tCust != null ? AccessTools.DeclaredMethod(tCust, "TryAssignPlayerDefault", new[] { typeof(Pawn), typeof(Thing) }) : null;
                if (mTryAssign != null)
                {
                    h.Patch(mTryAssign, transpiler: new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks)));
                    patched++;
                }

                var tSetGiz = AccessTools.TypeByName("Worldbuilder.Settlement_GetGizmos_Patch");
                var tSetGizIter = tSetGiz != null ? AccessTools.Inner(tSetGiz, "<Postfix>d__0") : null;
                var mSetGizMove = tSetGizIter != null ? AccessTools.DeclaredMethod(tSetGizIter, "MoveNext") : null;
                if (mSetGizMove != null)
                {
                    h.Patch(mSetGizMove, transpiler: new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks)));
                    patched++;
                }

                Log.Message(Tag + $"Patched {patched} Worldbuilder targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool ShouldBlockLiveEditor()
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return false;

            int frame = Time.frameCount;
            if (frame - lastRejectFrame > 30)
            {
                lastRejectFrame = frame;
                Messages.Message("Worldbuilder live world/map editing is disabled during multiplayer sessions.", MessageTypeDefOf.RejectInput, historical: false);
            }
            return true;
        }

        private static bool BlockInMpPlayingVoid() => !ShouldBlockLiveEditor();

        private static IEnumerable<Gizmo> PostMapMarkerGizmos(IEnumerable<Gizmo> __result)
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing || __result == null)
                return __result;
            var eraseLabel = "WB_GizmoEraseMarkerLabel".Translate();
            var list = __result as List<Gizmo> ?? __result.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.defaultLabel == eraseLabel)
                    cmd.action = () => ShouldBlockLiveEditor();
            }
            return list;
        }

        private static bool BlockInMpPlayingBool(ref bool __result)
        {
            if (!ShouldBlockLiveEditor())
                return true;
            __result = false;
            return false;
        }

        private static Type tWinThingCust;

        private static bool PreBlockThingCustAdd(Window window)
        {
            if (window != null && tWinThingCust != null && tWinThingCust.IsInstanceOfType(window) && ShouldBlockLiveEditor())
                return false;
            return true;
        }

        private static void PostCustomizeThingGizmo(Command_Action __result)
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing || __result == null)
                return;
            __result.action = () => ShouldBlockLiveEditor();
        }
    }

    // -------------------------------------------------------------------------
    // 6. segaswolf.pawneditor.fork (3667931113)
    // -------------------------------------------------------------------------
    [MpCompatFor("segaswolf.pawneditor.fork")]
    internal class FieldV2PawnEditor
    {
        private const string Tag = "[MPCompat - PawnEditor] ";
        private static FieldInfo fRepairedPawnIds;
        private static FieldInfo fCompatSeedByThingId;
        private static FieldInfo fGeneratorHediffs;
        private static AccessTools.FieldRef<bool> fSaveLoadCurrentlyWorking;
        private static PropertyInfo pPawnEditorHarm;
        private static MethodInfo mPostLoadRegister;
        private static MethodInfo mSaveLoadNotifyDeepSaved;
        [ThreadStatic] private static int inMpAddPawnDepth;
        private static int lastRejectFrame = -1000;

        public FieldV2PawnEditor(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(FieldV2PawnEditor);
                int patched = 0;

                var tDialogInGame = AccessTools.TypeByName("PawnEditor.Dialog_PawnEditor_InGame");
                var mPreOpen = tDialogInGame != null ? AccessTools.DeclaredMethod(tDialogInGame, "PreOpen") : null;
                if (mPreOpen != null)
                {
                    h.Patch(mPreOpen, prefix: new HarmonyMethod(me, nameof(PreDialogInGameOpen)));
                    patched++;
                }

                var tEditor = AccessTools.TypeByName("PawnEditor.PawnEditor");
                if (tEditor != null)
                {
                    var mApplyPoints = AccessTools.DeclaredMethod(tEditor, "ApplyPoints");
                    if (mApplyPoints != null)
                    {
                        h.Patch(mApplyPoints, prefix: new HarmonyMethod(me, nameof(BlockInMpPlaying)));
                        patched++;
                    }
                    var mTeleport = AccessTools.DeclaredMethod(tEditor, "TeleportSelectedPawnToMouseCell");
                    if (mTeleport != null)
                    {
                        h.Patch(mTeleport, prefix: new HarmonyMethod(me, nameof(BlockInMpPlaying)));
                        patched++;
                    }

                    // Prevent AddPawnOfKind / AddBackerPawn from mutating live world pawns with relations on MP Settle.
                    var mAddKind = AccessTools.DeclaredMethod(tEditor, "AddPawnOfKind");
                    var mAddBacker = AccessTools.DeclaredMethod(tEditor, "AddBackerPawn");
                    var mGenPawn = AccessTools.DeclaredMethod(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn), new[] { typeof(PawnGenerationRequest) });
                    if (mGenPawn != null && (mAddKind != null || mAddBacker != null))
                    {
                        if (mAddKind != null)
                        {
                            h.Patch(mAddKind, prefix: new HarmonyMethod(me, nameof(PreMpAddPawn)), finalizer: new HarmonyMethod(me, nameof(FinMpAddPawn)));
                            patched++;
                        }
                        if (mAddBacker != null)
                        {
                            h.Patch(mAddBacker, prefix: new HarmonyMethod(me, nameof(PreMpAddPawn)), finalizer: new HarmonyMethod(me, nameof(FinMpAddPawn)));
                            patched++;
                        }
                        h.Patch(mGenPawn, prefix: new HarmonyMethod(me, nameof(PreGeneratePawnStripRelationsInMpAdd)));
                        patched++;
                    }
                }

                // A & B: Fix broken Thing.thingIDNumber reassignment (SP + MP), startingPossessions hash rebuild,
                // leaked PostLoadIniter unpatch, and compatibilitySeedByThingId isolation in MP.
                var tSaveLoad = AccessTools.TypeByName("PawnEditor.SaveLoadUtility");
                var tMod = AccessTools.TypeByName("PawnEditor.PawnEditorMod");
                if (tSaveLoad != null)
                {
                    var fWorking = AccessTools.DeclaredField(tSaveLoad, "currentlyWorking");
                    if (fWorking != null)
                    {
                        fSaveLoadCurrentlyWorking = AccessTools.StaticFieldRefAccess<bool>(fWorking);
                        var mThingExpose = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.ExposeData), Type.EmptyTypes);
                        if (mThingExpose != null)
                        {
                            h.Patch(mThingExpose, postfix: new HarmonyMethod(me, nameof(PostThingExposeData)));
                            patched++;
                        }
                    }

                    pPawnEditorHarm = tMod != null ? AccessTools.Property(tMod, "Harm") : null;
                    mPostLoadRegister = AccessTools.Method(typeof(PostLoadIniter), "RegisterForPostLoadInit");
                    mSaveLoadNotifyDeepSaved = AccessTools.DeclaredMethod(tSaveLoad, "Notify_DeepSaved", new[] { typeof(object) });

                    var mUnApply = AccessTools.DeclaredMethod(tSaveLoad, "UnApplyPatches", Type.EmptyTypes);
                    if (mUnApply != null)
                    {
                        h.Patch(mUnApply, postfix: new HarmonyMethod(me, nameof(PostSaveLoadUnApplyPatches)));
                        patched++;
                    }

                    fCompatSeedByThingId = AccessTools.DeclaredField(tSaveLoad, "compatibilitySeedByThingId");

                    var mRegCompat = AccessTools.DeclaredMethod(tSaveLoad, "RegisterCompatibilitySeed", new[] { typeof(int), typeof(int) });
                    if (mRegCompat != null)
                    {
                        h.Patch(mRegCompat, prefix: new HarmonyMethod(me, nameof(SkipInMp)));
                        patched++;
                    }

                    var mGetCompat = AccessTools.DeclaredMethod(tSaveLoad, "GetCompatibilitySeedThingId", new[] { typeof(Thing) });
                    if (mGetCompat != null)
                    {
                        h.Patch(mGetCompat, prefix: new HarmonyMethod(me, nameof(PreGetCompatibilitySeedThingId)));
                        patched++;
                    }
                }

                // C: Stop StartingThingsManager from mutating live Find.Scenario.parts on MP Settle.
                var tStartingThings = AccessTools.TypeByName("PawnEditor.StartingThingsManager");
                if (tStartingThings != null)
                {
                    var mEnsureScen = AccessTools.DeclaredMethod(tStartingThings, "EnsureScenarioProcessed", Type.EmptyTypes);
                    if (mEnsureScen != null)
                    {
                        h.Patch(mEnsureScen, prefix: new HarmonyMethod(me, nameof(SkipInMp)));
                        patched++;
                    }
                    var mProcScen = AccessTools.DeclaredMethod(tStartingThings, "ProcessScenario", Type.EmptyTypes);
                    if (mProcScen != null)
                    {
                        h.Patch(mProcScen, prefix: new HarmonyMethod(me, nameof(SkipInMp)));
                        patched++;
                    }
                }

                // D: Stop PawnBlueprintSaveLoad from adding Ideos to live Find.IdeoManager or mutating live world/map pawns on MP Settle.
                var tBlueprint = AccessTools.TypeByName("PawnEditor.PawnBlueprintSaveLoad");
                if (tBlueprint != null)
                {
                    fGeneratorHediffs = AccessTools.DeclaredField(tBlueprint, "GeneratorHediffs");

                    var mLoadIdeo = AccessTools.DeclaredMethod(tBlueprint, "LoadIdeoFromFile", new[] { typeof(string) });
                    if (mLoadIdeo != null)
                    {
                        h.Patch(mLoadIdeo, prefix: new HarmonyMethod(me, nameof(PreLoadIdeoFromFile)));
                        patched++;
                    }
                    foreach (var methodName in new[] { "LoadRelations", "LoadMaster", "LoadMechControl" })
                    {
                        var m = AccessTools.DeclaredMethod(tBlueprint, methodName);
                        if (m != null)
                        {
                            h.Patch(m, prefix: new HarmonyMethod(me, nameof(SkipInMp)));
                            patched++;
                        }
                    }
                }

                var tProf = AccessTools.TypeByName("PawnEditor.ListingMenu_Proficiencies");
                fRepairedPawnIds = tProf != null ? AccessTools.Field(tProf, "repairedPawnIds") : null;

                Track2SMF.RegisterReset(ResetStatics);
                MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                patched++;

                Log.Message(Tag + $"Patched {patched} PawnEditor targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static void PostThingExposeData(Thing __instance)
        {
            if (fSaveLoadCurrentlyWorking == null || !fSaveLoadCurrentlyWorking())
                return;
            if (Scribe.mode != LoadSaveMode.PostLoadInit)
                return;
            if (__instance?.def == null || !__instance.def.HasThingIDNumber)
                return;
            var uids = Find.UniqueIDsManager;
            if (uids == null)
                return;
            if (!MP.IsInMultiplayer)
                uids.wasLoaded = true;
            __instance.thingIDNumber = uids.GetNextThingID();
            RefreshThingVerbLoadIds(__instance);
        }

        private static readonly FieldInfo fVerbTrackerVerbs = AccessTools.Field(typeof(VerbTracker), "verbs");

        private static void RefreshVerbTrackerLoadIds(VerbTracker vt)
        {
            if (vt == null || vt.directOwner == null || fVerbTrackerVerbs == null) return;
            var verbs = fVerbTrackerVerbs.GetValue(vt) as List<Verb>;
            if (verbs == null) return;
            var verbProps = vt.directOwner.VerbProperties;
            int propCursor = 0;
            for (int j = 0; j < verbs.Count; j++)
            {
                var verb = verbs[j];
                if (verb == null) continue;
                if (verb.tool != null || verb.maneuver != null)
                {
                    verb.loadID = Verb.CalculateUniqueLoadID(vt.directOwner, verb.tool, verb.maneuver);
                }
                else if (verbProps != null && verbProps.Count > 0)
                {
                    int idx = (propCursor < verbProps.Count && ReferenceEquals(verb.verbProps, verbProps[propCursor]))
                        ? propCursor++
                        : verbProps.IndexOf(verb.verbProps);
                    if (idx >= 0)
                    {
                        propCursor = idx + 1;
                        verb.loadID = Verb.CalculateUniqueLoadID(vt.directOwner, idx);
                    }
                }
            }
        }

        private static void RefreshThingVerbLoadIds(Thing t)
        {
            if (t == null) return;
            if (t is Pawn pawn)
            {
                RefreshVerbTrackerLoadIds(pawn.verbTracker);
                RefreshVerbTrackerLoadIds(pawn.meleeVerbs?.terrainVerbs?.VerbTracker);
                if (pawn.abilities?.abilities is { } abilities)
                    for (int i = 0; i < abilities.Count; i++)
                        RefreshVerbTrackerLoadIds(abilities[i]?.verbTracker);
                if (pawn.health?.hediffSet?.hediffs is { } hediffs)
                    for (int i = 0; i < hediffs.Count; i++)
                        if (hediffs[i] is HediffWithComps hwc && hwc.comps != null)
                            for (int c = 0; c < hwc.comps.Count; c++)
                                if (hwc.comps[c] is IVerbOwner vo)
                                    RefreshVerbTrackerLoadIds(vo.VerbTracker);
            }
            if (t is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                    if (twc.AllComps[i] is IVerbOwner vo)
                        RefreshVerbTrackerLoadIds(vo.VerbTracker);
            }
        }

        private static void PostSaveLoadUnApplyPatches()
        {
            try
            {
                if (mPostLoadRegister != null && mSaveLoadNotifyDeepSaved != null && pPawnEditorHarm != null)
                {
                    var harm = pPawnEditorHarm.GetValue(null) as Harmony;
                    harm?.Unpatch(mPostLoadRegister, mSaveLoadNotifyDeepSaved);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "Failed to unpatch PostLoadIniter.RegisterForPostLoadInit: " + ex.Message);
            }

            try
            {
                var oldDict = Find.GameInitData?.startingPossessions;
                if (oldDict != null && oldDict.Count > 0)
                {
                    var rebuilt = new Dictionary<Pawn, List<ThingDefCount>>(oldDict.Count);
                    foreach (var kv in oldDict)
                    {
                        if (kv.Key != null)
                            rebuilt[kv.Key] = kv.Value;
                    }
                    Find.GameInitData.startingPossessions = rebuilt;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "Failed to rebuild startingPossessions: " + ex.Message);
            }
        }

        private static bool PreGetCompatibilitySeedThingId(Thing thing, ref int __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = thing?.thingIDNumber ?? -1;
            return false;
        }

        private static bool PreLoadIdeoFromFile(ref Ideo __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = null;
            return false;
        }

        private static void PreMpAddPawn(out bool __state)
        {
            __state = MP.IsInMultiplayer;
            if (__state)
                inMpAddPawnDepth++;
        }

        private static Exception FinMpAddPawn(bool __state, Exception __exception)
        {
            if (__state && inMpAddPawnDepth > 0)
                inMpAddPawnDepth--;
            return __exception;
        }

        private static void PreGeneratePawnStripRelationsInMpAdd(ref PawnGenerationRequest request)
        {
            if (inMpAddPawnDepth > 0 && MP.IsInMultiplayer)
                request.CanGeneratePawnRelations = false;
        }

        private static bool PreDialogInGameOpen(Window __instance)
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return true;

            RejectMessage();
            Find.WindowStack?.TryRemove(__instance, doCloseSound: false);
            return false;
        }

        private static bool BlockInMpPlaying()
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return true;

            RejectMessage();
            return false;
        }

        private static void RejectMessage()
        {
            int frame = Time.frameCount;
            if (frame - lastRejectFrame > 30)
            {
                lastRejectFrame = frame;
                Messages.Message("In-game Pawn Editor is disabled during multiplayer sessions.", MessageTypeDefOf.RejectInput, historical: false);
            }
        }

        private static void ResetStatics()
        {
            try
            {
                var set = fRepairedPawnIds?.GetValue(null);
                if (set != null)
                    AccessTools.Method(set.GetType(), "Clear")?.Invoke(set, null);
                if (fCompatSeedByThingId?.GetValue(null) is IDictionary compatDict)
                    compatDict.Clear();
                if (fGeneratorHediffs?.GetValue(null) is IList genHediffs)
                    genHediffs.Clear();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + $"ResetStatics warning: {ex.Message}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 7. mumei.signs (3801844648)
    // -------------------------------------------------------------------------
    [MpCompatFor("mumei.signs")]
    internal class FieldV2MumeiSigns
    {
        private const string Tag = "[MPCompat - Signs] ";

        private static Type tCompSign;
        private static PropertyInfo pSignContent;
        private static PropertyInfo pFontSize;
        private static PropertyInfo pLabelColor;
        private static FieldInfo fHideLabelOverride;
        private static MethodInfo mDirtyWorldLabel;

        private static FieldInfo fRenameSignComp;
        private static FieldInfo fRenameCurColor;
        private static MethodInfo mSanitizeInput;

        private static FieldInfo fClipString;
        private static FieldInfo fClipHide;
        private static FieldInfo fClipFont;
        private static FieldInfo fClipColor;

        public FieldV2MumeiSigns(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                tCompSign = AccessTools.TypeByName("Dark.Signs.Comp_Sign");
                var tRename = AccessTools.TypeByName("Dark.Signs.Dialog_RenameSign");
                var tClip = AccessTools.TypeByName("Dark.Signs.CommentContentClipboard");

                if (tCompSign != null)
                {
                    pSignContent = AccessTools.Property(tCompSign, "signContent");
                    pFontSize = AccessTools.Property(tCompSign, "fontSize");
                    pLabelColor = AccessTools.Property(tCompSign, "labelColor");
                    fHideLabelOverride = AccessTools.Field(tCompSign, "hideLabelOverride");
                    mDirtyWorldLabel = AccessTools.DeclaredMethod(tCompSign, "DirtyWorldLabel");

                    // 1) Gizmo toggle hideLabelOverride: Comp_Sign.<BuildGizmos>b__83_1
                    var mShowToggle = AccessTools.DeclaredMethod(tCompSign, "<BuildGizmos>b__83_1");
                    if (mShowToggle != null)
                    {
                        MP.RegisterSyncMethod(mShowToggle);
                        patched++;
                    }

                    // 2) Gizmo ChangeSize
                    var mChangeSize = AccessTools.DeclaredMethod(tCompSign, "ChangeSize");
                    if (mChangeSize != null)
                    {
                        MP.RegisterSyncMethod(mChangeSize);
                        patched++;
                    }

                    // 3) Gizmo color callback: Comp_Sign.<BuildGizmos>b__83_4(Color)
                    var mGizmoColor = AccessTools.DeclaredMethod(tCompSign, "<BuildGizmos>b__83_4", new[] { typeof(Color) });
                    if (mGizmoColor != null)
                    {
                        MP.RegisterSyncMethod(mGizmoColor);
                        patched++;
                    }

                    // 4) PostSpawnSetup auto-open Dialog_RenameSign guard (issuer only in MP)
                    var mPostSpawn = AccessTools.DeclaredMethod(tCompSign, "PostSpawnSetup", new[] { typeof(bool) });
                    if (mPostSpawn != null)
                    {
                        h.Patch(mPostSpawn, transpiler: new HarmonyMethod(typeof(FieldV2MumeiSigns), nameof(TranspilePostSpawnSetup)));
                        patched++;
                    }
                }

                MP.RegisterSyncMethod(typeof(FieldV2MumeiSigns), nameof(SyncRenameSign));
                MP.RegisterSyncMethod(typeof(FieldV2MumeiSigns), nameof(SyncSetSignColor));
                MP.RegisterSyncMethod(typeof(FieldV2MumeiSigns), nameof(SyncPasteSign));

                if (tRename != null)
                {
                    fRenameSignComp = AccessTools.Field(tRename, "signComp");
                    fRenameCurColor = AccessTools.Field(tRename, "curColor");
                    mSanitizeInput = AccessTools.DeclaredMethod(tRename, "SanitizeInput", new[] { typeof(string) });

                    var mOnRenamed = AccessTools.DeclaredMethod(tRename, "OnRenamed", new[] { typeof(string) });
                    if (mOnRenamed != null)
                    {
                        h.Patch(mOnRenamed, prefix: new HarmonyMethod(typeof(FieldV2MumeiSigns), nameof(PreOnRenamed)));
                        patched++;
                    }

                    var mDialogColor = AccessTools.DeclaredMethod(tRename, "<DoWindowContents>b__23_0", new[] { typeof(Color) });
                    if (mDialogColor != null)
                    {
                        h.Patch(mDialogColor, prefix: new HarmonyMethod(typeof(FieldV2MumeiSigns), nameof(PreDialogRenameColor)));
                        patched++;
                    }
                }

                if (tClip != null && tCompSign != null)
                {
                    fClipString = AccessTools.Field(tClip, "copiedString");
                    fClipHide = AccessTools.Field(tClip, "copiedHide");
                    fClipFont = AccessTools.Field(tClip, "copiedFont");
                    fClipColor = AccessTools.Field(tClip, "copiedColor");

                    var mPaste = AccessTools.DeclaredMethod(tClip, "PasteInto", new[] { tCompSign });
                    if (mPaste != null)
                    {
                        h.Patch(mPaste, prefix: new HarmonyMethod(typeof(FieldV2MumeiSigns), nameof(PrePasteInto)));
                        patched++;
                    }
                }

                Log.Message(Tag + $"Patched {patched} mumei.signs targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static ThingComp FindSignComp(Thing parent)
        {
            if (parent is not ThingWithComps twc || tCompSign == null)
                return null;
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (tCompSign.IsInstanceOfType(comps[i]))
                    return comps[i];
            }
            return null;
        }

        private static bool PreOnRenamed(object __instance, string name)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var comp = fRenameSignComp?.GetValue(__instance) as ThingComp;
            if (comp?.parent != null && fRenameCurColor != null)
            {
                var curColor = (Color)fRenameCurColor.GetValue(__instance);
                SyncRenameSign(comp.parent, name ?? string.Empty, curColor);
            }
            return false;
        }

        private static void SyncRenameSign(Thing parent, string rawName, Color color)
        {
            var comp = FindSignComp(parent);
            if (comp == null || parent.Destroyed)
                return;

            string sanitized = mSanitizeInput != null
                ? (mSanitizeInput.Invoke(null, new object[] { rawName ?? string.Empty }) as string ?? string.Empty)
                : (rawName ?? string.Empty);

            pSignContent?.SetValue(comp, sanitized.Trim());
            pLabelColor?.SetValue(comp, color);

            if (MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message("Signs_SetSign".Translate(), MessageTypeDefOf.TaskCompletion, historical: false);
        }

        private static bool PreDialogRenameColor(object __instance, Color selectedColor)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            fRenameCurColor?.SetValue(__instance, selectedColor);
            var comp = fRenameSignComp?.GetValue(__instance) as ThingComp;
            if (comp?.parent != null)
                SyncSetSignColor(comp.parent, selectedColor);
            return false;
        }

        private static void SyncSetSignColor(Thing parent, Color selectedColor)
        {
            var comp = FindSignComp(parent);
            if (comp == null || parent.Destroyed)
                return;
            pLabelColor?.SetValue(comp, selectedColor);
        }

        private static bool PrePasteInto(ThingComp sign)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (sign?.parent != null && fClipFont != null && fClipHide != null && fClipColor != null)
            {
                string copiedStr = fClipString?.GetValue(null) as string;
                int copiedFont = Convert.ToInt32(fClipFont.GetValue(null));
                bool copiedHide = (bool)fClipHide.GetValue(null);
                Color copiedColor = (Color)fClipColor.GetValue(null);
                SyncPasteSign(sign.parent, copiedStr, copiedFont, copiedHide, copiedColor);
            }
            return false;
        }

        private static void SyncPasteSign(Thing parent, string content, int fontSizeInt, bool hideLabel, Color color)
        {
            var comp = FindSignComp(parent);
            if (comp == null || parent.Destroyed)
                return;

            pSignContent?.SetValue(comp, content == null ? null : new string(content.ToCharArray()));
            pFontSize?.SetValue(comp, (GameFont)fontSizeInt);
            fHideLabelOverride?.SetValue(comp, hideLabel);
            pLabelColor?.SetValue(comp, color);
            mDirtyWorldLabel?.Invoke(comp, null);
        }

        private static IEnumerable<CodeInstruction> TranspilePostSpawnSetup(IEnumerable<CodeInstruction> instructions)
        {
            var mWindowAdd = AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
            var helper = AccessTools.Method(typeof(FieldV2MumeiSigns), nameof(AddRenameWindowMpSafe));
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if (ins.Calls(mWindowAdd))
                {
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                    replaced++;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced == 0)
                Log.Error(Tag + "TranspilePostSpawnSetup did not match WindowStack.Add.");
        }

        private static void AddRenameWindowMpSafe(WindowStack stack, Window window)
        {
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommandIssuedBySelf)
                return;
            stack?.Add(window);
        }
    }

    // -------------------------------------------------------------------------
    // 8. keshash.layeredwalldestruction (3024527775)
    // -------------------------------------------------------------------------
    [MpCompatFor("keshash.layeredwalldestruction")]
    internal class FieldV2LayeredWallDestruction
    {
        private const string Tag = "[MPCompat - LayeredWallDestruction] ";

        private struct OwnerPushState
        {
            public bool Pushed;
            public Map Map;
        }

        public FieldV2LayeredWallDestruction(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                var tDestructible = AccessTools.TypeByName("LayeredDestruction.DestructibleBuilding");
                var mNotifyKilled = tDestructible != null ? AccessTools.DeclaredMethod(tDestructible, "Notify_Killed", new[] { typeof(Map), typeof(DamageInfo?) }) : null;
                if (mNotifyKilled != null)
                {
                    h.Patch(mNotifyKilled,
                        prefix: new HarmonyMethod(typeof(FieldV2LayeredWallDestruction), nameof(PreNotifyKilled)),
                        finalizer: new HarmonyMethod(typeof(FieldV2LayeredWallDestruction), nameof(FinPopOwner)));
                    patched++;
                }

                var tRestoreUtil = AccessTools.TypeByName("LayeredDestruction.RestoreWallUtility");
                var mRestoreWall = tRestoreUtil != null ? AccessTools.DeclaredMethod(tRestoreUtil, "RestoreWall", new[] { typeof(Thing), typeof(Pawn) }) : null;
                if (mRestoreWall != null)
                {
                    h.Patch(mRestoreWall,
                        prefix: new HarmonyMethod(typeof(FieldV2LayeredWallDestruction), nameof(PreRestoreWall)),
                        finalizer: new HarmonyMethod(typeof(FieldV2LayeredWallDestruction), nameof(FinPopOwner)));
                    patched++;
                }

                var tWorkGiver = AccessTools.TypeByName("LayeredDestruction.WorkGiver_ConstructRestoreWall");
                var mHasJob = tWorkGiver != null ? AccessTools.DeclaredMethod(tWorkGiver, "HasJobOnCell", new[] { typeof(Pawn), typeof(IntVec3), typeof(bool) }) : null;
                if (mHasJob != null)
                {
                    h.Patch(mHasJob, transpiler: new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks)));
                    patched++;
                }

                Log.Message(Tag + $"Patched {patched} LayeredWallDestruction targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static void PreNotifyKilled(ThingComp __instance, Map prevMap, out OwnerPushState __state)
        {
            __state = default;
            var owner = __instance?.parent?.Faction;
            if (owner != null)
                __state.Pushed = FieldV2NewModsUtil.TryPushOwner(owner, prevMap, out __state.Map);
        }

        private static void PreRestoreWall(Thing target, Pawn smoother, out OwnerPushState __state)
        {
            __state = default;
            var owner = smoother?.Faction ?? target?.Faction ?? target?.Map?.ParentFaction;
            if (owner != null)
                __state.Pushed = FieldV2NewModsUtil.TryPushOwner(owner, target?.Map, out __state.Map);
        }

        private static Exception FinPopOwner(Exception __exception, OwnerPushState __state)
        {
            FieldV2NewModsUtil.SafePop(__state.Pushed, __state.Map);
            return __exception;
        }
    }

    // -------------------------------------------------------------------------
    // 9. vanillaexpanded.viesas (2573138902)
    // -------------------------------------------------------------------------
    [MpCompatFor("vanillaexpanded.viesas")]
    internal class FieldV2Viesas
    {
        private const string Tag = "[MPCompat - VIESAS] ";

        private static Type tTracker;
        private static Type tWindowConfig;
        private static FieldInfo fWinNewIdeo;
        private static FieldInfo fWinColonists;
        private static FieldInfo fWinChanges;
        private static FieldInfo fTrackerInstance;
        private static FieldInfo fOriginIdeo;
        private static FieldInfo fSplittedIdeo;
        private static FieldInfo fNextConversionTick;
        private static MethodInfo mGetNextConversionTick;

        private struct OwnerPushState
        {
            public bool Pushed;
            public Map Map;
        }

        public FieldV2Viesas(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                tTracker = AccessTools.TypeByName("VIESAS.IdeologyTracker");
                tWindowConfig = AccessTools.TypeByName("VIESAS.Window_ConfigureIdeo");

                if (tTracker != null && tWindowConfig != null)
                {
                    fWinNewIdeo = AccessTools.Field(tWindowConfig, "newIdeo");
                    fWinColonists = AccessTools.Field(tWindowConfig, "colonistsToConvert");
                    fWinChanges = AccessTools.Field(tWindowConfig, "ideoChanges");
                    fTrackerInstance = AccessTools.Field(tTracker, "Instance");
                    fOriginIdeo = AccessTools.Field(tTracker, "originIdeo");
                    fSplittedIdeo = AccessTools.Field(tTracker, "splittedIdeo");
                    fNextConversionTick = AccessTools.Field(tTracker, "nextConversionTickCheck");
                    mGetNextConversionTick = AccessTools.DeclaredMethod(tTracker, "GetNextConversionTickCheck");

                    var mTrySplit = AccessTools.DeclaredMethod(tTracker, "TrySplitIdeo");
                    if (mTrySplit != null)
                    {
                        h.Patch(mTrySplit, transpiler: new HarmonyMethod(typeof(FieldV2Viesas), nameof(TranspileTrySplitIdeo)));
                        patched++;
                    }

                    var mTick = AccessTools.DeclaredMethod(tTracker, "GameComponentTick");
                    if (mTick != null)
                    {
                        h.Patch(mTick,
                            prefix: new HarmonyMethod(typeof(FieldV2Viesas), nameof(PreGameComponentTick)),
                            finalizer: new HarmonyMethod(typeof(FieldV2Viesas), nameof(FinGameComponentTick)));
                        patched++;
                    }
                }

                Log.Message(Tag + $"Patched {patched} VIESAS targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreGameComponentTick(out OwnerPushState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer)
                return true;

            // Ensure Faction.OfPlayer points to a real player faction with a PrimaryIdeo (guards spectator/multifaction world tick).
            var cur = Faction.OfPlayerSilentFail;
            if (cur == null || !FieldV2NewModsUtil.IsRealPlayer(cur) || cur.ideos?.PrimaryIdeo == null)
            {
                Faction candidate = null;
                var all = Find.FactionManager?.AllFactionsListForReading;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        var f = all[i];
                        if (FieldV2NewModsUtil.IsRealPlayer(f) && f.ideos?.PrimaryIdeo != null)
                        {
                            candidate = f;
                            break;
                        }
                    }
                }
                if (candidate == null)
                    return false;
                __state.Pushed = FieldV2NewModsUtil.TryPushOwner(candidate, null, out __state.Map);
            }
            return true;
        }

        private static Exception FinGameComponentTick(Exception __exception, OwnerPushState __state)
        {
            FieldV2NewModsUtil.SafePop(__state.Pushed, __state.Map);
            return __exception;
        }

        private static IEnumerable<CodeInstruction> TranspileTrySplitIdeo(IEnumerable<CodeInstruction> instructions)
        {
            var mWindowAdd = AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
            var helper = AccessTools.Method(typeof(FieldV2Viesas), nameof(HandleConfigureIdeoWindow));
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if (ins.Calls(mWindowAdd))
                {
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                    replaced++;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced == 0)
                Log.Error(Tag + "TranspileTrySplitIdeo did not match WindowStack.Add.");
        }

        private static void HandleConfigureIdeoWindow(WindowStack stack, Window window)
        {
            if (!MP.IsInMultiplayer || window == null || tWindowConfig == null || !tWindowConfig.IsInstanceOfType(window))
            {
                stack?.Add(window);
                return;
            }

            // Deterministic auto-split in MP (never open unsynced Window_ConfigureIdeo on clients).
            var newIdeo = fWinNewIdeo?.GetValue(window) as Ideo;
            var colonists = fWinColonists?.GetValue(window) as List<Pawn>;
            var changes = fWinChanges?.GetValue(window) as StringBuilder;
            var tracker = fTrackerInstance?.GetValue(null);
            var playerFaction = Faction.OfPlayerSilentFail;

            if (newIdeo == null || colonists == null || tracker == null || playerFaction?.ideos == null)
                return;

            var sbNames = new StringBuilder();
            for (int i = 0; i < colonists.Count; i++)
            {
                var p = colonists[i];
                if (p == null || p.Dead || p.Destroyed || p.ideo == null)
                    continue;
                p.ideo.SetIdeo(newIdeo);
                p.ideo.certaintyInt = Rand.Range(0.75f, 1f);
                sbNames.AppendLine("  - " + p.LabelShort);
            }

            fOriginIdeo?.SetValue(tracker, playerFaction.ideos.PrimaryIdeo);
            fSplittedIdeo?.SetValue(tracker, newIdeo);
            if (mGetNextConversionTick != null && fNextConversionTick != null)
                fNextConversionTick.SetValue(tracker, mGetNextConversionTick.Invoke(tracker, null));

            Find.IdeoManager?.Add(newIdeo);
            playerFaction.ideos.Notify_ColonistChangedIdeo();

            Find.LetterStack?.ReceiveLetter(
                "VIESAS.IdeoSplit".Translate(newIdeo.name),
                "VIESAS.IdeoSplitDesc".Translate(newIdeo.name, (changes?.ToString() ?? string.Empty).TrimEndNewlines(), sbNames.ToString().TrimEndNewlines()),
                LetterDefOf.NeutralEvent,
                colonists);
        }
    }

    // -------------------------------------------------------------------------
    // 10. eagleowl.mercenaryoutpostsexpanded (3651517872)
    // -------------------------------------------------------------------------
    [MpCompatFor("eagleowl.mercenaryoutpostsexpanded")]
    internal class FieldV2MercenaryOutpostsExpanded
    {
        private const string Tag = "[MPCompat - MercenaryOutpostsExpanded] ";

        private static Type tLeaderMgr;
        private static FieldInfo fOutpostLeaders;
        private static PropertyInfo pOutpostAllPawns;
        private static MethodInfo mSetLeader;

        public FieldV2MercenaryOutpostsExpanded(ModContentPack mod)
        {
            var h = MpCompat.harmony;
            int patched = 0;

            // 1) Skip Patch_FinalSolution corpse-shipping side effects in MP UI
            try
            {
                var tFinalSol = AccessTools.TypeByName("Owl.MercenaryOutpostsExpanded.Patch_FinalSolution");
                var mFinalPost = tFinalSol != null ? AccessTools.DeclaredMethod(tFinalSol, "Postfix") : null;
                if (mFinalPost != null)
                {
                    h.Patch(mFinalPost, prefix: new HarmonyMethod(typeof(FieldV2MercenaryOutpostsExpanded), nameof(PreFinalSolutionPostfix)));
                    patched++;
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Patch_FinalSolution patch failed: {ex}");
            }

            // 2) Keep MercenaryLeaderManager.GetLeader read-only in MP UI + sync SetLeader + skip Saving prune
            tLeaderMgr = AccessTools.TypeByName("Owl.MercenaryOutpostsExpanded.MercenaryLeaderManager");
            var tOutpost = AccessTools.TypeByName("Outposts.Outpost");
            if (tLeaderMgr != null && tOutpost != null)
            {
                fOutpostLeaders = AccessTools.Field(tLeaderMgr, "outpostLeaders");
                pOutpostAllPawns = AccessTools.Property(tOutpost, "AllPawns");

                try
                {
                    var mGetLeader = AccessTools.DeclaredMethod(tLeaderMgr, "GetLeader", new[] { tOutpost });
                    if (mGetLeader != null && fOutpostLeaders != null && pOutpostAllPawns != null)
                    {
                        h.Patch(mGetLeader, prefix: new HarmonyMethod(typeof(FieldV2MercenaryOutpostsExpanded), nameof(PreGetLeader)));
                        patched++;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(Tag + $"GetLeader patch failed: {ex}");
                }

                try
                {
                    mSetLeader = AccessTools.DeclaredMethod(tLeaderMgr, "SetLeader", new[] { tOutpost, typeof(Pawn) });
                    if (mSetLeader != null && pOutpostAllPawns != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2MercenaryOutpostsExpanded), nameof(SyncSetOutpostLeader));
                        h.Patch(mSetLeader, prefix: new HarmonyMethod(typeof(FieldV2MercenaryOutpostsExpanded), nameof(PreSetLeader)));
                        patched++;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(Tag + $"SetLeader patch failed: {ex}");
                }

                try
                {
                    var mExpose = AccessTools.DeclaredMethod(tLeaderMgr, "ExposeData");
                    if (mExpose != null)
                    {
                        FieldV2SavePruneUtil.PatchSkipSavingPrune(mExpose, "MercenaryLeaderManager.ExposeData");
                        patched++;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(Tag + $"ExposeData patch failed: {ex}");
                }
            }

            Log.Message(Tag + $"Patched {patched} MercenaryOutpostsExpanded targets.");
        }

        // Target Patch_FinalSolution.Postfix(Outpost __instance, ref IEnumerable<Pawn> __result) returns void!
        private static bool PreFinalSolutionPostfix(ref IEnumerable<Pawn> __1)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (__1 != null)
                __1 = __1.Where(p => p != null && !p.Dead);
            return false;
        }

        private static bool PreGetLeader(object __instance, WorldObject outpost, ref Pawn __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            __result = null;
            if (outpost == null || fOutpostLeaders?.GetValue(__instance) is not Dictionary<int, Pawn> dict)
                return false;

            if (dict.TryGetValue(outpost.ID, out var leader) && leader != null && !leader.Dead)
            {
                var pawns = pOutpostAllPawns?.GetValue(outpost) as IEnumerable<Pawn>;
                if (pawns != null && pawns.Contains(leader))
                    __result = leader;
            }
            return false;
        }

        private static bool PreSetLeader(WorldObject outpost, Pawn newLeader)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (outpost != null && newLeader != null)
                SyncSetOutpostLeader(outpost, newLeader.thingIDNumber);
            return false;
        }

        // Outpost is not an IThingHolder, so resolve newLeader by thingIDNumber inside outpost.AllPawns.
        private static void SyncSetOutpostLeader(WorldObject outpost, int newLeaderThingId)
        {
            if (outpost == null || outpost.Destroyed || newLeaderThingId < 0 || tLeaderMgr == null || mSetLeader == null || pOutpostAllPawns == null)
                return;

            var mgr = Find.World?.GetComponent(tLeaderMgr);
            if (mgr == null)
                return;

            Pawn resolved = null;
            if (pOutpostAllPawns.GetValue(outpost) is IEnumerable<Pawn> pawns)
            {
                foreach (var p in pawns)
                {
                    if (p != null && p.thingIDNumber == newLeaderThingId)
                    {
                        resolved = p;
                        break;
                    }
                }
            }
            if (resolved == null)
                return;

            mSetLeader.Invoke(mgr, new object[] { outpost, resolved });
        }
    }

    // -------------------------------------------------------------------------
    // 11. shunter.bettertradersguild (3684587591)
    // -------------------------------------------------------------------------
    [MpCompatFor("shunter.bettertradersguild")]
    internal class FieldV2BetterTradersGuild
    {
        private const string Tag = "[MPCompat - BetterTradersGuild] ";

        private static FieldInfo fTradeCaravan;
        private static FieldInfo fTradeSettlement;

        private static Type tEmpireFix;
        private static FieldInfo fEmpireFixed;
        private static FieldInfo fDispEmpire;

        public FieldV2BetterTradersGuild(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                // 1) CompForceClaimable gizmo lambda: CompForceClaimable.<CompGetGizmosExtra>b__2_0
                var tForceClaim = AccessTools.TypeByName("BetterTradersGuild.Comps.CompForceClaimable");
                var mClaim = tForceClaim != null ? AccessTools.DeclaredMethod(tForceClaim, "<CompGetGizmosExtra>b__2_0") : null;
                if (mClaim != null)
                {
                    MP.RegisterSyncMethod(mClaim);
                    patched++;
                }

                // 2) SettlementGetCaravanGizmos.<>c__DisplayClass0_0.<Postfix>b__1 -> SyncStartTradePath
                var tCaravanGiz = AccessTools.TypeByName("BetterTradersGuild.Patches.SettlementPatches.SettlementGetCaravanGizmos");
                var tCaravanDisp = tCaravanGiz != null ? AccessTools.Inner(tCaravanGiz, "<>c__DisplayClass0_0") : null;
                var mStartTrade = tCaravanDisp != null ? AccessTools.DeclaredMethod(tCaravanDisp, "<Postfix>b__1") : null;
                fTradeCaravan = tCaravanDisp != null ? AccessTools.Field(tCaravanDisp, "caravan") : null;
                fTradeSettlement = tCaravanDisp != null ? AccessTools.Field(tCaravanDisp, "__instance") : null;
                if (mStartTrade != null && fTradeCaravan != null && fTradeSettlement != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2BetterTradersGuild), nameof(SyncStartTradePath));
                    h.Patch(mStartTrade, prefix: new HarmonyMethod(typeof(FieldV2BetterTradersGuild), nameof(PreStartTradePath)));
                    patched++;
                }

                // 3) GameComponent_EmpireRelationFix.<>c__DisplayClass4_0.<ShowFixDialog>b__0 / b__1
                tEmpireFix = AccessTools.TypeByName("BetterTradersGuild.GameComponents.GameComponent_EmpireRelationFix");
                var tEmpireDisp = tEmpireFix != null ? AccessTools.Inner(tEmpireFix, "<>c__DisplayClass4_0") : null;
                fEmpireFixed = tEmpireFix != null ? AccessTools.Field(tEmpireFix, "empireRelationFixed") : null;
                fDispEmpire = tEmpireDisp != null ? AccessTools.Field(tEmpireDisp, "empire") : null;
                var mOptNeutral = tEmpireDisp != null ? AccessTools.DeclaredMethod(tEmpireDisp, "<ShowFixDialog>b__0") : null;
                var mOptLeave = tEmpireDisp != null ? AccessTools.DeclaredMethod(tEmpireDisp, "<ShowFixDialog>b__1") : null;

                if (fEmpireFixed != null && fDispEmpire != null && mOptNeutral != null && mOptLeave != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2BetterTradersGuild), nameof(SyncEmpireRelationFix));
                    h.Patch(mOptNeutral, prefix: new HarmonyMethod(typeof(FieldV2BetterTradersGuild), nameof(PreEmpireSetNeutral)));
                    h.Patch(mOptLeave, prefix: new HarmonyMethod(typeof(FieldV2BetterTradersGuild), nameof(PreEmpireLeaveHostile)));
                    patched += 2;
                }

                Log.Message(Tag + $"Patched {patched} BetterTradersGuild targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreStartTradePath(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var caravan = fTradeCaravan?.GetValue(__instance) as Caravan;
            var settlement = fTradeSettlement?.GetValue(__instance) as Settlement;
            if (caravan != null && settlement != null)
                SyncStartTradePath(caravan, settlement);
            return false;
        }

        private static void SyncStartTradePath(Caravan caravan, Settlement settlement)
        {
            if (caravan == null || caravan.Destroyed || settlement == null || settlement.Destroyed || caravan.pather == null)
                return;

            var arrivalAction = new CaravanArrivalAction_Trade(settlement);
            caravan.pather.StartPath(settlement.Tile, arrivalAction, repathImmediately: true);
        }

        private static bool PreEmpireSetNeutral(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            var empire = fDispEmpire?.GetValue(__instance) as Faction;
            SyncEmpireRelationFix(empire, true);
            return false;
        }

        private static bool PreEmpireLeaveHostile(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            var empire = fDispEmpire?.GetValue(__instance) as Faction;
            SyncEmpireRelationFix(empire, false);
            return false;
        }

        private static void SyncEmpireRelationFix(Faction empire, bool setNeutral)
        {
            if (tEmpireFix == null || fEmpireFixed == null || Current.Game == null)
                return;

            var gc = Current.Game.GetComponent(tEmpireFix);
            if (gc == null)
                return;

            if (!(bool)fEmpireFixed.GetValue(gc))
            {
                if (setNeutral && empire != null)
                {
                    int goodwill = empire.PlayerGoodwill;
                    empire.TryAffectGoodwillWith(Faction.OfPlayer, -goodwill, canSendMessage: false, canSendHostilityLetter: false);
                }
                fEmpireFixed.SetValue(gc, true);
            }

            // Close any open Empire Relation Fix dialog on all peers
            if (Find.WindowStack != null)
            {
                var neutralLabel = "BTG_EmpireRelationFix_Neutral".Translate().Resolve();
                var toClose = new List<Window>();
                var windows = Find.WindowStack.Windows;
                for (int i = 0; i < windows.Count; i++)
                {
                    if (windows[i] is Dialog_MessageBox mb && mb.buttonAText == neutralLabel)
                        toClose.Add(mb);
                }
                for (int i = 0; i < toClose.Count; i++)
                    Find.WindowStack.TryRemove(toClose[i], doCloseSound: false);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 12. cyanobot.toddlers (2903359152)
    // -------------------------------------------------------------------------
    [MpCompatFor("cyanobot.toddlers")]
    internal class FieldV2ToddlersWashBaby
    {
        private const string Tag = "[MPCompat - Toddlers WashBaby] ";

        public FieldV2ToddlersWashBaby(ModContentPack mod)
        {
            try
            {
                var tWash = AccessTools.TypeByName("Toddlers.FloatMenuOptionProvider_WashBaby");
                var tDisp = tWash != null ? AccessTools.Inner(tWash, "<>c__DisplayClass13_0") : null;
                var mLambda = tDisp != null ? AccessTools.DeclaredMethod(tDisp, "<GetSingleOptionFor>b__0") : null;
                if (mLambda != null)
                {
                    MpCompat.harmony.Patch(mLambda, transpiler: new HarmonyMethod(typeof(FieldV2ToddlersWashBaby), nameof(TranspileWashBabyAction)));
                    Log.Message(Tag + "Patched FloatMenuOptionProvider_WashBaby.<>c__DisplayClass13_0.<GetSingleOptionFor>b__0.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve FloatMenuOptionProvider_WashBaby.<>c__DisplayClass13_0.<GetSingleOptionFor>b__0.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static IEnumerable<CodeInstruction> TranspileWashBabyAction(IEnumerable<CodeInstruction> instructions)
        {
            var mReserve = AccessTools.Method(typeof(ReservationUtility), nameof(ReservationUtility.Reserve),
                new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(Job), typeof(int), typeof(int), typeof(ReservationLayerDef), typeof(bool), typeof(bool) });
            var helper = AccessTools.Method(typeof(FieldV2ToddlersWashBaby), nameof(ReserveIfNotMpUi));
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if (mReserve != null && ins.Calls(mReserve))
                {
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                    replaced++;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced == 0)
                Log.Error(Tag + "TranspileWashBabyAction did not match ReservationUtility.Reserve.");
        }

        private static bool ReserveIfNotMpUi(Pawn p, LocalTargetInfo target, Job job, int maxPawns, int stackCount, ReservationLayerDef layer, bool errorOnFailed, bool ignoreOtherReservations)
        {
            if (MP.IsInMultiplayer && MP.InInterface)
                return true;
            return p.Reserve(target, job, maxPawns, stackCount, layer, errorOnFailed, ignoreOtherReservations);
        }
    }

    // -------------------------------------------------------------------------
    // 13. ferny.themingformodpack (3493025708)
    // -------------------------------------------------------------------------
    [MpCompatFor("ferny.themingformodpack")]
    internal class FieldV2ThemingForModpack
    {
        private const string Tag = "[MPCompat - ThemingForModpack] ";

        private static Type tPagePrefs;
        private static Type tGcPrefs;
        private static Type tPrefs;
        private static Type tOverrides;
        private static Type tPopupMgr;

        private static FieldInfo fPageInGame;
        private static FieldInfo fPagePrefs;
        private static FieldInfo fGcPrefs;
        private static MethodInfo mPrefsCopy;
        private static MethodInfo mOverridesApply;
        private static MethodInfo mOverridesRefreshNeeds;

        private static FieldInfo fResearchSpeed, fWorkSpeed, fSkillRate;
        private static readonly string[] BoolFieldNames =
        {
            "haulDeadAnimals", "hygiene", "thirst", "waste",
            "seedBundles", "proficiencies", "weaponProficiency", "vehicleProficiency",
            "speechProficiency", "trauma", "integrity", "copyrightedMusic",
            "factionClustering", "playerAmmo", "nonPlayerAmmo", "researchPapers"
        };
        private static FieldInfo[] fBoolFields;

        private static FieldInfo fPopupInstance;
        private static MethodInfo mMarkViewed;
        private static readonly HashSet<string> LocalViewedTipKeys = new HashSet<string>(StringComparer.Ordinal);

        private static FieldInfo fPendingTicks;
        private static FieldInfo fPerfNoticePendingTicks;

        public FieldV2ThemingForModpack(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                tPagePrefs = AccessTools.TypeByName("ProgressionTheming.Page_ModpackPreferences");
                tGcPrefs = AccessTools.TypeByName("ProgressionTheming.GameComponent_ModpackPreferences");
                tPrefs = AccessTools.TypeByName("ProgressionTheming.ModpackPreferences");
                tOverrides = AccessTools.TypeByName("ProgressionTheming.PreferenceOverrides");

                if (tPagePrefs != null && tGcPrefs != null && tPrefs != null && tOverrides != null)
                {
                    fPageInGame = AccessTools.Field(tPagePrefs, "inGame");
                    fPagePrefs = AccessTools.Field(tPagePrefs, "preferences");
                    fGcPrefs = AccessTools.Field(tGcPrefs, "preferences");
                    mPrefsCopy = AccessTools.DeclaredMethod(tPrefs, "Copy");
                    mOverridesApply = AccessTools.DeclaredMethod(tOverrides, "Apply", new[] { tPrefs });
                    mOverridesRefreshNeeds = AccessTools.DeclaredMethod(tOverrides, "RefreshNeeds");

                    fResearchSpeed = AccessTools.Field(tPrefs, "researchSpeed");
                    fWorkSpeed = AccessTools.Field(tPrefs, "workSpeed");
                    fSkillRate = AccessTools.Field(tPrefs, "skillRate");
                    fBoolFields = new FieldInfo[BoolFieldNames.Length];
                    bool allFound = fResearchSpeed != null && fWorkSpeed != null && fSkillRate != null;
                    for (int i = 0; i < BoolFieldNames.Length; i++)
                    {
                        fBoolFields[i] = AccessTools.Field(tPrefs, BoolFieldNames[i]);
                        if (fBoolFields[i] == null) allFound = false;
                    }

                    var mDoNext = AccessTools.DeclaredMethod(tPagePrefs, "DoNext");
                    if (mDoNext != null && allFound && fPageInGame != null && fPagePrefs != null && fGcPrefs != null && mPrefsCopy != null && mOverridesApply != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2ThemingForModpack), nameof(SyncApplyModpackPreferences));
                        h.Patch(mDoNext, prefix: new HarmonyMethod(typeof(FieldV2ThemingForModpack), nameof(PrePageModpackDoNext)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "Failed to resolve Page_ModpackPreferences fields/methods.");
                    }
                }

                // Selector_Select_Tips_Patch: sync WorldComponent_PopupManager.MarkViewed in MP UI
                var tSelectorTips = AccessTools.TypeByName("ProgressionTheming.Selector_Select_Tips_Patch");
                tPopupMgr = AccessTools.TypeByName("PopupFramework.WorldComponent_PopupManager");
                if (tSelectorTips != null && tPopupMgr != null)
                {
                    fPopupInstance = AccessTools.Field(tPopupMgr, "Instance");
                    mMarkViewed = AccessTools.DeclaredMethod(tPopupMgr, "MarkViewed", new[] { typeof(string) });
                    var mTipsPost = AccessTools.DeclaredMethod(tSelectorTips, "Postfix");
                    if (mTipsPost != null && mMarkViewed != null && fPopupInstance != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2ThemingForModpack), nameof(SyncMarkPopupViewed));
                        h.Patch(mTipsPost, transpiler: new HarmonyMethod(typeof(FieldV2ThemingForModpack), nameof(TranspileSelectorTips)));
                        patched++;
                    }
                }

                // MapGenerator_GenerateMap_Patch static tick resets
                var tMapGen = AccessTools.TypeByName("ProgressionTheming.MapGenerator_GenerateMap_Patch");
                if (tMapGen != null)
                {
                    fPendingTicks = AccessTools.Field(tMapGen, "pendingTicks");
                    fPerfNoticePendingTicks = AccessTools.Field(tMapGen, "perfNoticePendingTicks");
                }
                Track2SMF.RegisterReset(ResetStatics);
                MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                patched++;

                Log.Message(Tag + $"Patched {patched} ThemingForModpack targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PrePageModpackDoNext(Window __instance)
        {
            if (!MP.IsInMultiplayer || fPageInGame == null || !(bool)fPageInGame.GetValue(__instance))
                return true;

            var prefs = fPagePrefs?.GetValue(__instance);
            if (prefs == null)
                return false;

            float research = (float)fResearchSpeed.GetValue(prefs);
            float work = (float)fWorkSpeed.GetValue(prefs);
            float skill = (float)fSkillRate.GetValue(prefs);
            int mask = 0;
            for (int i = 0; i < fBoolFields.Length; i++)
            {
                if ((bool)fBoolFields[i].GetValue(prefs))
                    mask |= (1 << i);
            }

            SyncApplyModpackPreferences(research, work, skill, mask);
            __instance.Close();
            return false;
        }

        private static void SyncApplyModpackPreferences(float researchSpeed, float workSpeed, float skillRate, int boolMask)
        {
            if (tPrefs == null || tGcPrefs == null || Current.Game == null)
                return;

            var prefs = Activator.CreateInstance(tPrefs);
            fResearchSpeed.SetValue(prefs, researchSpeed);
            fWorkSpeed.SetValue(prefs, workSpeed);
            fSkillRate.SetValue(prefs, skillRate);
            for (int i = 0; i < fBoolFields.Length; i++)
                fBoolFields[i].SetValue(prefs, (boolMask & (1 << i)) != 0);

            var gc = Current.Game.GetComponent(tGcPrefs);
            if (gc != null)
                fGcPrefs.SetValue(gc, mPrefsCopy.Invoke(prefs, null));

            mOverridesApply?.Invoke(null, new[] { mPrefsCopy.Invoke(prefs, null) });
            mOverridesRefreshNeeds?.Invoke(null, null);
        }

        private static IEnumerable<CodeInstruction> TranspileSelectorTips(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(FieldV2ThemingForModpack), nameof(MarkViewedMpSafe));
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if (mMarkViewed != null && ins.Calls(mMarkViewed))
                {
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                    replaced++;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced == 0)
                Log.Error(Tag + "TranspileSelectorTips did not match WorldComponent_PopupManager.MarkViewed.");
        }

        private static void MarkViewedMpSafe(object popupManager, string key)
        {
            if (string.IsNullOrEmpty(key))
                return;

            if (MP.IsInMultiplayer && MP.InInterface)
            {
                if (LocalViewedTipKeys.Add(key))
                    SyncMarkPopupViewed(key);
                return;
            }

            mMarkViewed?.Invoke(popupManager, new object[] { key });
        }

        private static void SyncMarkPopupViewed(string key)
        {
            if (string.IsNullOrEmpty(key) || fPopupInstance == null || mMarkViewed == null)
                return;

            var inst = fPopupInstance.GetValue(null);
            if (inst != null)
                mMarkViewed.Invoke(inst, new object[] { key });
        }

        private static void ResetStatics()
        {
            LocalViewedTipKeys.Clear();
            fPendingTicks?.SetValue(null, -1);
            fPerfNoticePendingTicks?.SetValue(null, -1);
        }
    }

    // -------------------------------------------------------------------------
    // 14. shunter.medicwarcasket (3835096426)
    // -------------------------------------------------------------------------
    [MpCompatFor("shunter.medicwarcasket")]
    internal class FieldV2MedicWarcasket
    {
        private const string Tag = "[MPCompat - MedicWarcasket] ";

        private static Type tAdrenaline;
        private static FieldInfo fAutoCastFlipped;
        private static PropertyInfo pCanAutoCast;
        private static FieldInfo fAbilityPawn;
        private static MethodInfo mWornBy;

        private static Type tCompSuite;
        private static FieldInfo fGizmoSuite;
        private static PropertyInfo pSuiteMaxCharges;
        private static PropertyInfo pSuiteTargetKits;

        public FieldV2MedicWarcasket(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                tAdrenaline = AccessTools.TypeByName("MedicWarcasket.Ability_AdrenalineShot");
                if (tAdrenaline != null)
                {
                    fAutoCastFlipped = AccessTools.Field(tAdrenaline, "autoCastFlipped");
                    pCanAutoCast = AccessTools.Property(tAdrenaline, "CanAutoCast");
                    fAbilityPawn = AccessTools.Field(tAdrenaline, "pawn");
                    mWornBy = AccessTools.DeclaredMethod(tAdrenaline, "WornBy", new[] { typeof(Pawn) });
                    var mDoAction = AccessTools.DeclaredMethod(tAdrenaline, "DoAction");

                    if (mDoAction != null && fAutoCastFlipped != null && pCanAutoCast != null && fAbilityPawn != null && mWornBy != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2MedicWarcasket), nameof(SyncToggleAdrenalineAutoCast));
                        h.Patch(mDoAction, prefix: new HarmonyMethod(typeof(FieldV2MedicWarcasket), nameof(PreAdrenalineDoAction)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "Failed to resolve Ability_AdrenalineShot sync handles.");
                    }
                }

                var tGizmo = AccessTools.TypeByName("MedicWarcasket.Gizmo_DressingSuite");
                tCompSuite = AccessTools.TypeByName("MedicWarcasket.CompDressingSuite");
                if (tGizmo != null && tCompSuite != null)
                {
                    fGizmoSuite = AccessTools.Field(tGizmo, "suite");
                    pSuiteMaxCharges = AccessTools.Property(tCompSuite, "MaxCharges");
                    pSuiteTargetKits = AccessTools.Property(tCompSuite, "TargetKits");
                    var mSetTarget = AccessTools.PropertySetter(tGizmo, "Target");

                    if (mSetTarget != null && fGizmoSuite != null && pSuiteMaxCharges != null && pSuiteTargetKits != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2MedicWarcasket), nameof(SyncSetTargetKits));
                        h.Patch(mSetTarget, prefix: new HarmonyMethod(typeof(FieldV2MedicWarcasket), nameof(PreGizmoSetTarget)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "Failed to resolve Gizmo_DressingSuite sync handles.");
                    }
                }

                Log.Message(Tag + $"Patched {patched} MedicWarcasket targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreAdrenalineDoAction(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (Event.current == null || Event.current.button != 1)
                return true;

            if ((bool)pCanAutoCast.GetValue(__instance))
            {
                SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                var pawn = fAbilityPawn.GetValue(__instance) as Pawn;
                if (pawn != null)
                    SyncToggleAdrenalineAutoCast(pawn);
            }
            return false;
        }

        private static void SyncToggleAdrenalineAutoCast(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || pawn.Destroyed || mWornBy == null || fAutoCastFlipped == null)
                return;

            var ability = mWornBy.Invoke(null, new object[] { pawn });
            if (ability == null)
                return;

            bool cur = (bool)fAutoCastFlipped.GetValue(ability);
            fAutoCastFlipped.SetValue(ability, !cur);
        }

        private static bool PreGizmoSetTarget(object __instance, float value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var suite = fGizmoSuite?.GetValue(__instance) as ThingComp;
            if (suite?.parent == null)
                return false;

            int maxCharges = (int)pSuiteMaxCharges.GetValue(suite);
            int next = Mathf.RoundToInt(value * (float)maxCharges);
            int cur = (int)pSuiteTargetKits.GetValue(suite);
            if (next != cur)
                SyncSetTargetKits(suite.parent, next);
            return false;
        }

        private static void SyncSetTargetKits(Thing apparel, int targetKits)
        {
            if (apparel == null || apparel.Destroyed || apparel is not ThingWithComps twc || tCompSuite == null || pSuiteTargetKits == null)
                return;

            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (tCompSuite.IsInstanceOfType(comps[i]))
                {
                    pSuiteTargetKits.SetValue(comps[i], targetKits);
                    return;
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 15. gilith.newritualreward (3680590908)
    // -------------------------------------------------------------------------
    [MpCompatFor("gilith.newritualreward")]
    internal class FieldV2NewRitualReward
    {
        private const string Tag = "[MPCompat - NewRitualReward] ";

        private static Type tDivineLetter;
        private static FieldInfo fDivineMap;
        private static FieldInfo fDivineMarketValue;
        private static MethodInfo mDivineUtilDeliver;
        private static readonly HashSet<int> HandledLetterIds = new HashSet<int>();

        public FieldV2NewRitualReward(ModContentPack mod)
        {
            try
            {
                tDivineLetter = AccessTools.TypeByName("DiscoverWorksite.ChoiceLetter_NRR_DivineGift");
                var tUtil = AccessTools.TypeByName("DiscoverWorksite.DivineGiftUtility");
                if (tDivineLetter == null || tUtil == null) return;

                fDivineMap = AccessTools.Field(tDivineLetter, "map");
                fDivineMarketValue = AccessTools.Field(tDivineLetter, "marketValue");
                mDivineUtilDeliver = AccessTools.DeclaredMethod(tUtil, "Deliver", new[] { typeof(ThingDef), typeof(int), typeof(Map) });
                var mLetterDeliver = AccessTools.DeclaredMethod(tDivineLetter, "Deliver", new[] { typeof(ThingDef) });

                if (mLetterDeliver != null && mDivineUtilDeliver != null && fDivineMap != null && fDivineMarketValue != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2NewRitualReward), nameof(SyncDeliverDivineGift));
                    MpCompat.harmony.Patch(mLetterDeliver, prefix: new HarmonyMethod(typeof(FieldV2NewRitualReward), nameof(PreLetterDeliver)));
                    Track2SMF.RegisterReset(ResetStatics);
                    MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                    Log.Message(Tag + "Patched ChoiceLetter_NRR_DivineGift.Deliver.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve ChoiceLetter_NRR_DivineGift / DivineGiftUtility handles.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreLetterDeliver(Letter __instance, ThingDef gift)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var map = fDivineMap?.GetValue(__instance) as Map;
            if (gift != null && map != null && Find.Maps != null && Find.Maps.Contains(map))
            {
                int marketValue = (int)fDivineMarketValue.GetValue(__instance);
                SyncDeliverDivineGift(__instance.ID, gift, marketValue, map);
            }
            return false;
        }

        // NO null-letter early return: executes deterministically on all peers even if letter == null.
        private static void SyncDeliverDivineGift(int letterId, ThingDef gift, int marketValue, Map map)
        {
            if (gift == null || map == null || Find.Maps == null || !Find.Maps.Contains(map) || mDivineUtilDeliver == null)
                return;
            if (!HandledLetterIds.Add(letterId))
                return;

            var dropCell = (IntVec3)mDivineUtilDeliver.Invoke(null, new object[] { gift, marketValue, map });
            if (MP.IsExecutingSyncCommandIssuedBySelf)
                CameraJumper.TryJump(dropCell, map);

            var letter = FieldV2SavePruneUtil.FindChoiceLetterById(letterId, tDivineLetter);
            if (letter != null)
                Find.LetterStack?.RemoveLetter(letter);
        }

        private static void ResetStatics()
        {
            HandledLetterIds.Clear();
        }
    }

    // -------------------------------------------------------------------------
    // 16. s4.imtryingtosaveyou (3534863993)
    // -------------------------------------------------------------------------
    [MpCompatFor("s4.imtryingtosaveyou")]
    internal class FieldV2ImTryingToSaveYou
    {
        private const string Tag = "[MPCompat - ImTryingToSaveYou] ";
        private static MethodInfo mRecordsClear;

        public FieldV2ImTryingToSaveYou(ModContentPack mod)
        {
            try
            {
                var tTracker = AccessTools.TypeByName("ImTryingToSaveYou.OriginalApparelTracker");
                mRecordsClear = tTracker != null ? AccessTools.DeclaredMethod(tTracker, "RecordsClear") : null;
                if (mRecordsClear != null)
                {
                    Track2SMF.RegisterReset(ResetStatics);
                    MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                    MpCompat.harmony.Patch(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)),
                        prefix: new HarmonyMethod(typeof(FieldV2ImTryingToSaveYou), nameof(ResetStatics)));
                    Log.Message(Tag + "Registered OriginalApparelTracker.RecordsClear lifecycle reset.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve OriginalApparelTracker.RecordsClear.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static void ResetStatics()
        {
            try
            {
                mRecordsClear?.Invoke(null, null);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + $"ResetStatics warning: {ex.Message}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 17. alma.tossem (3779630220)
    // -------------------------------------------------------------------------
    [MpCompatFor("alma.tossem")]
    internal class FieldV2TossEm
    {
        private const string Tag = "[MPCompat - TossEm] ";

        private static FieldInfo fDispTossee;
        private static FieldInfo fDispContext;
        private static FieldInfo fTossPawnJobDef;

        public FieldV2TossEm(ModContentPack mod)
        {
            try
            {
                var tProvider = AccessTools.TypeByName("TossEm.FloatMenuOptionProvider_PawnStartToss");
                var tDisp = tProvider != null ? AccessTools.Inner(tProvider, "<>c__DisplayClass10_0") : null;
                var mTargetCb = tDisp != null ? AccessTools.DeclaredMethod(tDisp, "<GetOptionsFor>b__1", new[] { typeof(LocalTargetInfo) }) : null;
                var tJobDefOf = AccessTools.TypeByName("TossEm.JobDefOf");

                fDispTossee = tDisp != null ? AccessTools.Field(tDisp, "tossee") : null;
                fDispContext = tDisp != null ? AccessTools.Field(tDisp, "context") : null;
                fTossPawnJobDef = tJobDefOf != null ? AccessTools.Field(tJobDefOf, "TossPawn") : null;

                if (mTargetCb != null && fDispTossee != null && fDispContext != null && fTossPawnJobDef != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2TossEm), nameof(SyncStartTossJob));
                    MpCompat.harmony.Patch(mTargetCb, prefix: new HarmonyMethod(typeof(FieldV2TossEm), nameof(PreTossTargetSelected)));
                    Log.Message(Tag + "Patched FloatMenuOptionProvider_PawnStartToss.<>c__DisplayClass10_0.<GetOptionsFor>b__1.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve TossEm target callback or JobDefOf.TossPawn.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreTossTargetSelected(object __instance, LocalTargetInfo t)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var tossee = fDispTossee?.GetValue(__instance) as Pawn;
            var ctx = fDispContext?.GetValue(__instance) as FloatMenuContext;
            var carrier = ctx?.FirstSelectedPawn;
            if (carrier != null && tossee != null && t.IsValid)
                SyncStartTossJob(carrier, tossee, t.Cell);
            return false;
        }

        private static void SyncStartTossJob(Pawn carrier, Pawn tossee, IntVec3 targetCell)
        {
            if (carrier == null || !carrier.Spawned || carrier.Dead || carrier.Destroyed || carrier.jobs == null || carrier.Map == null)
                return;
            if (tossee == null || tossee.Destroyed || !targetCell.IsValid || !targetCell.InBounds(carrier.Map))
                return;
            if (carrier.carryTracker?.CarriedThing != tossee)
                return;

            var tossDef = fTossPawnJobDef?.GetValue(null) as JobDef;
            if (tossDef == null)
                return;

            var job = JobMaker.MakeJob(tossDef, tossee, targetCell);
            job.count = 1;
            job.playerForced = true;
            carrier.jobs.StartJob(
                job,
                JobCondition.InterruptForced,
                null,
                resumeCurJobAfterwards: false,
                cancelBusyStances: true,
                null,
                null,
                fromQueue: false,
                canReturnCurJobToPool: false,
                keepCarryingThingOverride: true);
        }
    }

    // -------------------------------------------------------------------------
    // 18. lucius.tilefilters (3745223377)
    // -------------------------------------------------------------------------
    [MpCompatFor("lucius.tilefilters")]
    internal class FieldV2TileFilter
    {
        private const string Tag = "[MPCompat - TileFilter] ";

        private static Type tWorldComp;
        private static MethodInfo mTogglePinned;
        private static MethodInfo mIsPinned;
        private static MethodInfo mIsSurfaceTile;

        public FieldV2TileFilter(ModContentPack mod)
        {
            try
            {
                tWorldComp = AccessTools.TypeByName("Lucius.TileFilter.TileFilterWorldComponent");
                if (tWorldComp == null) return;

                mTogglePinned = AccessTools.DeclaredMethod(tWorldComp, "TogglePinned", new[] { typeof(PlanetTile) });
                mIsPinned = AccessTools.DeclaredMethod(tWorldComp, "IsPinned", new[] { typeof(PlanetTile) });
                mIsSurfaceTile = AccessTools.DeclaredMethod(tWorldComp, "IsSurfaceTile", new[] { typeof(PlanetTile) });

                if (mTogglePinned != null && mIsPinned != null && mIsSurfaceTile != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2TileFilter), nameof(SyncTogglePinnedTile));
                    MpCompat.harmony.Patch(mTogglePinned, prefix: new HarmonyMethod(typeof(FieldV2TileFilter), nameof(PreTogglePinned)));
                    Log.Message(Tag + "Patched TileFilterWorldComponent.TogglePinned.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve TileFilterWorldComponent.TogglePinned.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreTogglePinned(object __instance, PlanetTile tile, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (!(bool)mIsSurfaceTile.Invoke(__instance, new object[] { tile }))
                return false;

            bool currentlyPinned = (bool)mIsPinned.Invoke(__instance, new object[] { tile });
            SyncTogglePinnedTile(tile);
            __result = !currentlyPinned;
            return false;
        }

        private static void SyncTogglePinnedTile(PlanetTile tile)
        {
            if (tWorldComp == null || mTogglePinned == null || mIsSurfaceTile == null || Find.World == null)
                return;

            var wc = Find.World.GetComponent(tWorldComp);
            if (wc == null)
                return;
            if (!(bool)mIsSurfaceTile.Invoke(wc, new object[] { tile }))
                return;

            mTogglePinned.Invoke(wc, new object[] { tile });
        }
    }

    // -------------------------------------------------------------------------
    // 19. paddy.rimblings (3806903620)
    // -------------------------------------------------------------------------
    [MpCompatFor("paddy.rimblings")]
    internal class FieldV2Rimblings
    {
        private const string Tag = "[MPCompat - Rimblings] ";

        private static Type tSpeechController;
        private static Type tVoiceProfile;
        private static Type tVoiceTone;

        private static FieldInfo fPitch, fCadence, fSeed, fTone, fBankIndex, fDepth;
        private static ConstructorInfo ctorVoiceProfile;
        private static MethodInfo mResetVoice;
        private static MethodInfo mSaveVoice;

        public FieldV2Rimblings(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                tSpeechController = AccessTools.TypeByName("Rimblings.SpeechController");
                tVoiceProfile = AccessTools.TypeByName("Rimblings.Core.VoiceProfile");
                tVoiceTone = AccessTools.TypeByName("Rimblings.Core.VoiceTone");

                if (tSpeechController != null && tVoiceProfile != null && tVoiceTone != null)
                {
                    fPitch = AccessTools.Field(tVoiceProfile, "Pitch");
                    fCadence = AccessTools.Field(tVoiceProfile, "Cadence");
                    fSeed = AccessTools.Field(tVoiceProfile, "Seed");
                    fTone = AccessTools.Field(tVoiceProfile, "Tone");
                    fBankIndex = AccessTools.Field(tVoiceProfile, "BankIndex");
                    fDepth = AccessTools.Field(tVoiceProfile, "Depth");
                    ctorVoiceProfile = AccessTools.Constructor(tVoiceProfile,
                        new[] { typeof(float), typeof(float), typeof(uint), tVoiceTone, typeof(int), typeof(float) });

                    mResetVoice = AccessTools.DeclaredMethod(tSpeechController, "ResetVoice", new[] { typeof(Pawn) });
                    mSaveVoice = AccessTools.DeclaredMethod(tSpeechController, "SaveVoice", new[] { typeof(Pawn), tVoiceProfile });

                    if (mResetVoice != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Rimblings), nameof(SyncResetVoice));
                        h.Patch(mResetVoice, prefix: new HarmonyMethod(typeof(FieldV2Rimblings), nameof(PreResetVoice)));
                        patched++;
                    }

                    if (mSaveVoice != null && ctorVoiceProfile != null && fPitch != null && fCadence != null && fSeed != null && fTone != null && fBankIndex != null && fDepth != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Rimblings), nameof(SyncSaveVoice));
                        h.Patch(mSaveVoice, prefix: new HarmonyMethod(typeof(FieldV2Rimblings), nameof(PreSaveVoice)));
                        patched++;
                    }
                }

                Log.Message(Tag + $"Patched {patched} Rimblings targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreResetVoice(Pawn pawn)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (pawn != null)
                SyncResetVoice(pawn);
            return false;
        }

        private static void SyncResetVoice(Pawn pawn)
        {
            if (pawn == null || tSpeechController == null || mResetVoice == null || Current.Game == null)
                return;

            var gc = Current.Game.GetComponent(tSpeechController);
            if (gc != null)
                mResetVoice.Invoke(gc, new object[] { pawn });
        }

        private static bool PreSaveVoice(Pawn pawn, object profile)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (pawn != null && profile != null)
            {
                float pitch = (float)fPitch.GetValue(profile);
                float cadence = (float)fCadence.GetValue(profile);
                int seedBits = unchecked((int)(uint)fSeed.GetValue(profile));
                int tone = Convert.ToInt32(fTone.GetValue(profile));
                int bankIndex = (int)fBankIndex.GetValue(profile);
                float depth = (float)fDepth.GetValue(profile);
                SyncSaveVoice(pawn, pitch, cadence, seedBits, tone, bankIndex, depth);
            }
            return false;
        }

        private static void SyncSaveVoice(Pawn pawn, float pitch, float cadence, int seedBits, int tone, int bankIndex, float depth)
        {
            if (pawn == null || tSpeechController == null || mSaveVoice == null || ctorVoiceProfile == null || tVoiceTone == null || Current.Game == null)
                return;

            var gc = Current.Game.GetComponent(tSpeechController);
            if (gc == null)
                return;

            var toneEnum = Enum.ToObject(tVoiceTone, tone);
            var profile = ctorVoiceProfile.Invoke(new object[] { pitch, cadence, unchecked((uint)seedBits), toneEnum, bankIndex, depth });
            mSaveVoice.Invoke(gc, new[] { (object)pawn, profile });
        }
    }

    // -------------------------------------------------------------------------
    // 20. wailor.jettisoncorpses (3816431081)
    // -------------------------------------------------------------------------
    [MpCompatFor("wailor.jettisoncorpses")]
    internal class FieldV2JettisonCorpses
    {
        private const string Tag = "[MPCompat - JettisonCorpses] ";

        private static FieldInfo fEdgeCache;
        private static FieldInfo fLastCacheClear;

        private struct OwnerPushState
        {
            public bool Pushed;
            public Map Map;
        }

        public FieldV2JettisonCorpses(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                var tUtil = AccessTools.TypeByName("JettisonCorpses.JettisonUtility");
                var mJettison = tUtil != null ? AccessTools.DeclaredMethod(tUtil, "Jettison", new[] { typeof(Pawn), typeof(Corpse), typeof(IntVec3) }) : null;
                if (mJettison != null)
                {
                    h.Patch(mJettison,
                        prefix: new HarmonyMethod(typeof(FieldV2JettisonCorpses), nameof(PreJettison)),
                        finalizer: new HarmonyMethod(typeof(FieldV2JettisonCorpses), nameof(FinJettison)));
                    patched++;
                }

                var tWorkGiver = AccessTools.TypeByName("JettisonCorpses.WorkGiver_Jettison");
                if (tWorkGiver != null)
                {
                    fEdgeCache = AccessTools.Field(tWorkGiver, "edgeCache");
                    fLastCacheClear = AccessTools.Field(tWorkGiver, "lastCacheClear");
                    Track2SMF.RegisterReset(ResetStatics);
                    MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                    patched++;
                }

                Log.Message(Tag + $"Patched {patched} JettisonCorpses targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static void PreJettison(Pawn pawn, out OwnerPushState __state)
        {
            __state = default;
            var owner = pawn?.Faction ?? pawn?.Map?.ParentFaction;
            if (owner != null)
                __state.Pushed = FieldV2NewModsUtil.TryPushOwner(owner, pawn?.Map, out __state.Map);
        }

        private static Exception FinJettison(Exception __exception, OwnerPushState __state)
        {
            FieldV2NewModsUtil.SafePop(__state.Pushed, __state.Map);
            return __exception;
        }

        private static void ResetStatics()
        {
            try
            {
                if (fEdgeCache?.GetValue(null) is IDictionary dict)
                    dict.Clear();
                fLastCacheClear?.SetValue(null, 0);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + $"ResetStatics warning: {ex.Message}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 21. lebek.workhistory (3727287885)
    // -------------------------------------------------------------------------
    [MpCompatFor("lebek.workhistory")]
    internal class FieldV2WorkHistory
    {
        private const string Tag = "[MPCompat - WorkHistory] ";

        private static Type tGc;
        private static Type tRangeEnum;
        private static FieldInfo fGcInstance;
        private static FieldInfo fCurrentRange;

        private static FieldInfo fKeyToIdx;
        private static FieldInfo fIdxToKey;
        private static FieldInfo fIdxToColor;
        private static FieldInfo fIdxToLabel;

        public FieldV2WorkHistory(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                tGc = AccessTools.TypeByName("WorkHistory.Data.WorkHistoryGameComponent");
                tRangeEnum = AccessTools.TypeByName("WorkHistory.Data.OverlayRange");
                var tOverlay = AccessTools.TypeByName("WorkHistory.UI.InspectPaneOverlay");
                var tCat = AccessTools.TypeByName("WorkHistory.Data.Categorizer");

                if (tGc != null && tRangeEnum != null && tOverlay != null)
                {
                    fGcInstance = AccessTools.Field(tGc, "Instance");
                    fCurrentRange = AccessTools.Field(tGc, "CurrentRange");

                    var mDrawRange = AccessTools.DeclaredMethod(tOverlay, "DrawRangeButtons", new[] { typeof(Rect), tGc });
                    if (mDrawRange != null && fCurrentRange != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2WorkHistory), nameof(SyncSetWorkHistoryRange));
                        h.Patch(mDrawRange, transpiler: new HarmonyMethod(typeof(FieldV2WorkHistory), nameof(TranspileDrawRangeButtons)));
                        patched++;
                    }
                }

                if (tCat != null)
                {
                    fKeyToIdx = AccessTools.Field(tCat, "_keyToIdx");
                    fIdxToKey = AccessTools.Field(tCat, "_idxToKey");
                    fIdxToColor = AccessTools.Field(tCat, "_idxToColor");
                    fIdxToLabel = AccessTools.Field(tCat, "_idxToLabel");
                    Track2SMF.RegisterReset(ResetStatics);
                    MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                    patched++;
                }

                Log.Message(Tag + $"Patched {patched} WorkHistory targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDrawRangeButtons(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(FieldV2WorkHistory), nameof(SetCurrentRangeMpSafe));
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if (ins.opcode == OpCodes.Stfld && ins.operand is FieldInfo fi && fi == fCurrentRange)
                {
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                    replaced++;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced == 0)
                Log.Error(Tag + "TranspileDrawRangeButtons did not match stfld CurrentRange.");
        }

        private static void SetCurrentRangeMpSafe(object gc, int rangeValue)
        {
            if (gc == null || fCurrentRange == null || tRangeEnum == null)
                return;

            if (MP.IsInMultiplayer && MP.InInterface)
            {
                SyncSetWorkHistoryRange(rangeValue);
                return;
            }

            fCurrentRange.SetValue(gc, Enum.ToObject(tRangeEnum, rangeValue));
        }

        private static void SyncSetWorkHistoryRange(int rangeValue)
        {
            if (fGcInstance == null || fCurrentRange == null || tRangeEnum == null)
                return;

            var gc = fGcInstance.GetValue(null);
            if (gc != null)
                fCurrentRange.SetValue(gc, Enum.ToObject(tRangeEnum, rangeValue));
        }

        private static void ResetStatics()
        {
            fKeyToIdx?.SetValue(null, null);
            fIdxToKey?.SetValue(null, null);
            fIdxToColor?.SetValue(null, null);
            fIdxToLabel?.SetValue(null, null);
        }
    }

    // -------------------------------------------------------------------------
    // 22. mrbeverage.shiftchange (3783456242)
    // -------------------------------------------------------------------------
    [MpCompatFor("mrbeverage.shiftchange")]
    internal class FieldV2ShiftChangeDeterminism
    {
        private const string Tag = "[MPCompat - ShiftChange Determinism] ";

        private struct TieBreakState
        {
            public bool Bumped;
            public ThingComp OldBest;
            public int OldBestDistance;
        }

        public FieldV2ShiftChangeDeterminism(ModContentPack mod)
        {
            try
            {
                var tPatch = AccessTools.TypeByName("ShiftChange.Patch_JobInterception");
                var mConsider = tPatch != null ? AccessTools.DeclaredMethod(tPatch, "Consider") : null;
                if (mConsider != null)
                {
                    MpCompat.harmony.Patch(mConsider,
                        prefix: new HarmonyMethod(typeof(FieldV2ShiftChangeDeterminism), nameof(PreConsider)),
                        postfix: new HarmonyMethod(typeof(FieldV2ShiftChangeDeterminism), nameof(PostConsider)));
                    Log.Message(Tag + "Patched ShiftChange.Patch_JobInterception.Consider deterministic tie-breaker.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve ShiftChange.Patch_JobInterception.Consider.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static void PreConsider(ThingComp comp, Pawn pawn, ThingComp best, ref int bestDistance, out TieBreakState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || comp?.parent == null || best?.parent == null || pawn == null)
                return;

            int dist = pawn.Position.DistanceToSquared(comp.parent.Position);
            if (dist == bestDistance && comp.parent.thingIDNumber < best.parent.thingIDNumber && bestDistance < int.MaxValue)
            {
                __state.Bumped = true;
                __state.OldBest = best;
                __state.OldBestDistance = bestDistance;
                bestDistance = dist + 1;
            }
        }

        private static void PostConsider(ThingComp best, ref int bestDistance, TieBreakState __state)
        {
            if (__state.Bumped && ReferenceEquals(best, __state.OldBest))
                bestDistance = __state.OldBestDistance;
        }
    }

    // -------------------------------------------------------------------------
    // 23. onofre150.me.vaccines (3705179186)
    // -------------------------------------------------------------------------
    [MpCompatFor("onofre150.me.vaccines")]
    internal class FieldV2VaccinesEpidemiology
    {
        private const string Tag = "[MPCompat - Vaccines] ";

        private static Type tDiseaseHistory;
        private static FieldInfo fHistories;
        private static FieldInfo fCampaignDefName;

        public FieldV2VaccinesEpidemiology(ModContentPack mod)
        {
            try
            {
                var tGc = AccessTools.TypeByName("MedicalExpansionVaccines.GameComponent_Epidemiology");
                tDiseaseHistory = AccessTools.TypeByName("MedicalExpansionVaccines.DiseaseHistory");
                if (tGc == null || tDiseaseHistory == null) return;

                fHistories = AccessTools.Field(tGc, "histories");
                fCampaignDefName = AccessTools.Field(tDiseaseHistory, "campaignDefName");
                var mGetHistory = AccessTools.DeclaredMethod(tGc, "GetHistory");

                if (mGetHistory != null && fHistories != null && fCampaignDefName != null)
                {
                    MpCompat.harmony.Patch(mGetHistory, prefix: new HarmonyMethod(typeof(FieldV2VaccinesEpidemiology), nameof(PreGetHistory)));
                    Log.Message(Tag + "Patched GameComponent_Epidemiology.GetHistory UI read-only guard.");
                }
                else
                {
                    Log.Error(Tag + "Failed to resolve GameComponent_Epidemiology.GetHistory handles.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreGetHistory(object __instance, Def campaign, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (campaign == null)
                return true;

            if (fHistories?.GetValue(__instance) is IList list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var entry = list[i];
                    if (entry != null && string.Equals(fCampaignDefName.GetValue(entry) as string, campaign.defName, StringComparison.Ordinal))
                    {
                        __result = entry;
                        return false;
                    }
                }
            }

            var temp = Activator.CreateInstance(tDiseaseHistory);
            fCampaignDefName.SetValue(temp, campaign.defName);
            __result = temp;
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 24. dprtf.darkpsychicrituals.sentinel (3596468709)
    // -------------------------------------------------------------------------
    [MpCompatFor("dprtf.darkpsychicrituals.sentinel")]
    internal class FieldV2DarkPsychicRituals
    {
        private const string Tag = "[MPCompat - DarkPsychicRituals] ";

        private static FieldInfo fLoadedSpliceSets;

        public FieldV2DarkPsychicRituals(ModContentPack mod)
        {
            try
            {
                int patched = 0;

                var tUtil = AccessTools.TypeByName("MorePsyRitualsSTNL.DarkRitualUtility");
                fLoadedSpliceSets = tUtil != null ? AccessTools.Field(tUtil, "loadedSpliceSets") : null;
                if (fLoadedSpliceSets != null)
                {
                    Track2SMF.RegisterReset(ResetStatics);
                    MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);
                    patched++;
                }

                var tSpot = AccessTools.TypeByName("MorePsyRitualsSTNL.Comp_SmallPsychicRitualSpot");
                var tShared = tSpot != null ? AccessTools.Inner(tSpot, "<>c") : null;
                var mClearCooldowns = tShared != null ? AccessTools.DeclaredMethod(tShared, "<CompGetGizmosExtra>b__7_0") : null;
                if (mClearCooldowns != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2DarkPsychicRituals), nameof(SyncClearAllRitualCooldowns));
                    MpCompat.harmony.Patch(mClearCooldowns, prefix: new HarmonyMethod(typeof(FieldV2DarkPsychicRituals), nameof(PreClearAllRitualCooldowns)));
                    patched++;
                }

                Log.Message(Tag + $"Patched {patched} DarkPsychicRituals targets.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + $"Init failed: {ex}");
            }
        }

        private static bool PreClearAllRitualCooldowns()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            SyncClearAllRitualCooldowns();
            return false;
        }

        private static void SyncClearAllRitualCooldowns()
        {
            Find.PsychicRitualManager?.ClearAllCooldowns();
        }

        private static void ResetStatics()
        {
            try
            {
                if (fLoadedSpliceSets?.GetValue(null) is IDictionary dict)
                    dict.Clear();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + $"ResetStatics warning: {ex.Message}");
            }
        }
    }
}
