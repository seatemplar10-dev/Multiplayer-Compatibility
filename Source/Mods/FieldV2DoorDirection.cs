using System;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Door Direction (toraisamu.doordirection) Field v2 multiplayer fixes:
    /// 1. Multifaction-safe OneWayUtility.Bound(Pawn) &amp; Subject(Pawn) prefixes.
    /// 2. workScan UI leak guard (blocks Patch_JobGiverWork_PawnCanUseWorkGiver.Prefix outside TryIssueJobPackage or in UI).
    /// 3. Full static reset of all 9 DoorDirection.OneWayUtility static fields on load / joinpoint.
    /// 4. MP settings lock (only alwaysShowArrows editable in MP) + WriteSettings ClearAllReachabilityCaches guard.
    /// Companion to FullN2DoorDirection in FullCustN2.cs (gizmo sync).
    /// </summary>
    [MpCompatFor("toraisamu.doordirection")]
    public class FieldV2DoorDirection
    {
        private const string Tag = "[MPCompat - DoorDirection] ";

        // OneWayUtility delegates
        private static Func<LordJob, bool> isVisitJobFn;
        private static Func<LordToil, bool> isLeavingToilFn;
        private static Func<Pawn, bool> exemptFn;

        // All 9 OneWayUtility static fields to reset on load/joinpoint
        private static FieldInfo fAnyActive;
        private static FieldInfo fCurrentFrom;
        private static FieldInfo fPendingRequest;
        private static FieldInfo fRescueDepth;
        private static FieldInfo fTendDepth;
        private static FieldInfo fPatientDepth;
        private static FieldInfo fFleeDepth;
        private static FieldInfo fWorkScan;
        private static FieldInfo fCachedComp;

        // Settings lock & WriteSettings guard
        private static FieldInfo fModSettings;
        private static FieldInfo fAlwaysShowArrows;

        [ThreadStatic] private static int tryIssueWorkDepth;
        [ThreadStatic] private static int writeSettingsDepth;

        public FieldV2DoorDirection(ModContentPack mod)
        {
            try
            {
                int patched = 0;

                Type utilType = AccessTools.TypeByName("DoorDirection.OneWayUtility");
                if (utilType != null)
                {
                    MethodInfo mIsVisit = AccessTools.DeclaredMethod(utilType, "IsVisitJob", new[] { typeof(LordJob) });
                    MethodInfo mIsLeaving = AccessTools.DeclaredMethod(utilType, "IsLeavingToil", new[] { typeof(LordToil) });
                    MethodInfo mExempt = AccessTools.DeclaredMethod(utilType, "Exempt", new[] { typeof(Pawn) });
                    if (mIsVisit != null)
                        isVisitJobFn = (Func<LordJob, bool>)Delegate.CreateDelegate(typeof(Func<LordJob, bool>), mIsVisit);
                    if (mIsLeaving != null)
                        isLeavingToilFn = (Func<LordToil, bool>)Delegate.CreateDelegate(typeof(Func<LordToil, bool>), mIsLeaving);
                    if (mExempt != null)
                        exemptFn = (Func<Pawn, bool>)Delegate.CreateDelegate(typeof(Func<Pawn, bool>), mExempt);

                    // 1. Multifaction Bound(Pawn) & Subject(Pawn)
                    MethodInfo mBound = AccessTools.DeclaredMethod(utilType, "Bound", new[] { typeof(Pawn) });
                    MethodInfo mSubject = AccessTools.DeclaredMethod(utilType, "Subject", new[] { typeof(Pawn) });
                    if (mBound != null && isVisitJobFn != null && isLeavingToilFn != null)
                    {
                        MpCompat.harmony.Patch(mBound,
                            prefix: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(PreBound)) { priority = Priority.First });
                        patched++;
                    }
                    else
                    {
                        Log.Warning(Tag + "OneWayUtility.Bound / IsVisitJob / IsLeavingToil not found; Bound prefix skipped.");
                    }

                    if (mSubject != null && exemptFn != null && isVisitJobFn != null && isLeavingToilFn != null)
                    {
                        MpCompat.harmony.Patch(mSubject,
                            prefix: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(PreSubject)) { priority = Priority.First });
                        patched++;
                    }
                    else
                    {
                        Log.Warning(Tag + "OneWayUtility.Subject / Exempt not found; Subject prefix skipped.");
                    }

                    // 3. Static reset fields
                    fAnyActive = AccessTools.DeclaredField(utilType, "AnyActive");
                    fCurrentFrom = AccessTools.DeclaredField(utilType, "currentFrom");
                    fPendingRequest = AccessTools.DeclaredField(utilType, "pendingRequest");
                    fRescueDepth = AccessTools.DeclaredField(utilType, "rescueDepth");
                    fTendDepth = AccessTools.DeclaredField(utilType, "tendDepth");
                    fPatientDepth = AccessTools.DeclaredField(utilType, "patientDepth");
                    fFleeDepth = AccessTools.DeclaredField(utilType, "fleeDepth");
                    fWorkScan = AccessTools.DeclaredField(utilType, "workScan");
                    fCachedComp = AccessTools.DeclaredField(utilType, "cachedComp");
                    Track2SMF.RegisterReset(ResetOneWayStatics);
                    patched++;

                    // 4b. ClearAllReachabilityCaches guard during WriteSettings
                    MethodInfo mClearReach = AccessTools.DeclaredMethod(utilType, "ClearAllReachabilityCaches", Type.EmptyTypes);
                    if (mClearReach != null)
                    {
                        MpCompat.harmony.Patch(mClearReach,
                            prefix: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(PreClearAllReachabilityCaches)) { priority = Priority.First });
                        patched++;
                    }
                }
                else
                {
                    Log.Warning(Tag + "DoorDirection.OneWayUtility not found.");
                }

                // 2. workScan UI leak guard
                MethodInfo mTryIssueWork = AccessTools.DeclaredMethod(typeof(JobGiver_Work), nameof(JobGiver_Work.TryIssueJobPackage));
                MethodInfo mWorkScanPrefix = AccessTools.DeclaredMethod("DoorDirection.Patch_JobGiverWork_PawnCanUseWorkGiver:Prefix");
                if (mTryIssueWork != null && mWorkScanPrefix != null)
                {
                    MpCompat.harmony.Patch(mTryIssueWork,
                        prefix: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(PreTryIssueWork)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(FinalTryIssueWork)) { priority = Priority.Last });
                    MpCompat.harmony.Patch(mWorkScanPrefix,
                        prefix: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(PreWorkScanPatchPrefix)) { priority = Priority.First });
                    patched++;
                }
                else
                {
                    Log.Warning(Tag + "JobGiver_Work.TryIssueJobPackage or Patch_JobGiverWork_PawnCanUseWorkGiver.Prefix not found; workScan guard skipped.");
                }

                // 4a. MP settings lock & WriteSettings scope
                Type modType = AccessTools.TypeByName("DoorDirection.DoorDirectionMod");
                Type settingsType = AccessTools.TypeByName("DoorDirection.DoorDirectionSettings");
                if (modType != null && settingsType != null)
                {
                    fModSettings = AccessTools.DeclaredField(modType, "Settings");
                    fAlwaysShowArrows = AccessTools.DeclaredField(settingsType, "alwaysShowArrows");

                    MethodInfo mDoSettings = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents", new[] { typeof(Rect) });
                    if (mDoSettings != null && fModSettings != null && fAlwaysShowArrows != null)
                    {
                        MpCompat.harmony.Patch(mDoSettings,
                            prefix: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(PreDoSettingsWindowContents)) { priority = Priority.First });
                        patched++;
                    }

                    MethodInfo mWriteSettings = AccessTools.DeclaredMethod(modType, "WriteSettings", Type.EmptyTypes);
                    if (mWriteSettings != null)
                    {
                        MpCompat.harmony.Patch(mWriteSettings,
                            prefix: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(PreWriteSettings)) { priority = Priority.First },
                            finalizer: new HarmonyMethod(typeof(FieldV2DoorDirection), nameof(FinalWriteSettings)) { priority = Priority.Last });
                        patched++;
                    }
                }

                Log.Message($"{Tag}Field v2 compat active ({patched}/7 groups: multifaction Bound/Subject, workScan UI guard, 9 static resets, MP settings lock + WriteSettings guard).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool IsBoundMp(Pawn pawn)
        {
            if (pawn == null)
                return false;
            if (Track2SMF.IsRealPlayerFaction(pawn.Faction))
                return true;
            Lord lord = LordUtility.GetLord(pawn);
            if (lord != null && isVisitJobFn(lord.LordJob))
                return !isLeavingToilFn(lord.CurLordToil);
            return false;
        }

        private static bool PreBound(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = IsBoundMp(pawn);
            return false;
        }

        private static bool PreSubject(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (pawn == null || !IsBoundMp(pawn) || exemptFn(pawn))
            {
                __result = false;
                return false;
            }

            Faction mapFaction = pawn.Map?.ParentFaction;
            if (Track2SMF.IsRealPlayerFaction(mapFaction))
            {
                __result = !pawn.HostileTo(mapFaction);
            }
            else if (Track2SMF.IsRealPlayerFaction(pawn.Faction))
            {
                __result = true;
            }
            else
            {
                bool hostile = false;
                var playerFactions = Track2SMF.RealPlayerFactions();
                for (int i = 0; i < playerFactions.Count; i++)
                {
                    if (pawn.HostileTo(playerFactions[i]))
                    {
                        hostile = true;
                        break;
                    }
                }
                __result = !hostile;
            }
            return false;
        }

        private static void PreTryIssueWork() => tryIssueWorkDepth++;

        private static void FinalTryIssueWork()
        {
            if (tryIssueWorkDepth > 0)
                tryIssueWorkDepth--;
        }

        private static bool PreWorkScanPatchPrefix()
        {
            if (MP.IsInMultiplayer && (tryIssueWorkDepth <= 0 || MP.InInterface))
                return false;
            return true;
        }

        private static void ResetOneWayStatics()
        {
            try
            {
                fAnyActive?.SetValue(null, false);
                fCurrentFrom?.SetValue(null, null);
                fPendingRequest?.SetValue(null, null);
                fRescueDepth?.SetValue(null, 0);
                fTendDepth?.SetValue(null, 0);
                fPatientDepth?.SetValue(null, 0);
                fFleeDepth?.SetValue(null, 0);
                fWorkScan?.SetValue(null, 0);
                fCachedComp?.SetValue(null, null);
                tryIssueWorkDepth = 0;
                writeSettingsDepth = 0;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "static reset failed: " + ex.Message);
            }
        }

        private static bool PreDoSettingsWindowContents(Rect inRect)
        {
            if (!MP.IsInMultiplayer)
                return true;

            object settingsObj = fModSettings?.GetValue(null);
            if (settingsObj == null || fAlwaysShowArrows == null)
                return true;

            var listing = new Listing_Standard();
            listing.Begin(inRect);
            listing.Label("Multiplayer active: Door Direction simulation rules (drafted, rescue, tend, patient, flee ignore) are locked during a session to prevent desyncs.");
            listing.GapLine(12f);

            bool alwaysShow = (bool)fAlwaysShowArrows.GetValue(settingsObj);
            string label = "DoorDirection_AlwaysShowArrows".CanTranslate()
                ? "DoorDirection_AlwaysShowArrows".Translate().ToString()
                : "Always show direction arrows";
            string tooltip = "DoorDirection_AlwaysShowArrowsDesc".CanTranslate()
                ? "DoorDirection_AlwaysShowArrowsDesc".Translate().ToString()
                : null;
            listing.CheckboxLabeled(label, ref alwaysShow, tooltip);
            fAlwaysShowArrows.SetValue(settingsObj, alwaysShow);

            listing.End();
            return false;
        }

        private static void PreWriteSettings() => writeSettingsDepth++;

        private static void FinalWriteSettings()
        {
            if (writeSettingsDepth > 0)
                writeSettingsDepth--;
        }

        private static bool PreClearAllReachabilityCaches()
        {
            if (MP.IsInMultiplayer && writeSettingsDepth > 0)
                return false;
            return true;
        }
    }
}
