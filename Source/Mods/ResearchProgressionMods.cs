using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Profile;
using Verse.Sound;

namespace Multiplayer.Compat
{
    internal static class ResearchProgressionUtil
    {
        private static PropertyInfo mpRealPlayerProp;
        private static bool mpRealPlayerLooked;

        public static Faction RealPlayerFaction()
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayerSilentFail;
            if (!mpRealPlayerLooked)
            {
                mpRealPlayerLooked = true;
                var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
                mpRealPlayerProp = mpType == null ? null : AccessTools.Property(mpType, "RealPlayerFaction");
            }
            try { return mpRealPlayerProp?.GetValue(null) as Faction; }
            catch { return null; }
        }

        public static bool IsLocalRealPlayer()
        {
            if (!MP.IsInMultiplayer) return true;
            var cur = Faction.OfPlayerSilentFail;
            if (cur == null || TribalsEraStore.IsSpectator(cur)) return false;
            var real = RealPlayerFaction();
            return real != null && cur == real;
        }

        public static List<Faction> GetRealPlayerFactionsSorted()
        {
            var result = new List<Faction>();
            var all = Find.FactionManager?.AllFactionsListForReading;
            if (all == null) return result;
            Faction spec = TribalsEraStore.Spectator();
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f, spec))
                    result.Add(f);
            }
            result.Sort((a, b) => a.loadID.CompareTo(b.loadID));
            return result;
        }

        public static Faction LowestRealPlayer()
        {
            var list = GetRealPlayerFactionsSorted();
            return list.Count > 0 ? list[0] : null;
        }
    }

    // =========================================================================
    // 1. TriumphantResearch (ferny.TriumphantResearch) — TR-1
    // =========================================================================
    /// <summary>
    /// Fixes TriumphantResearch MP determinism and multifaction UI isolation:
    /// - Never branch ref bool doCompletionLetter / doCompletionDialog on client-local
    ///   ResearchSnoozeTracker.IsSnoozed (identical across all peers).
    /// - Gate Window_ResearchComplete popup and TR_ResearchComplete sound on the finishing
    ///   faction being the local RealPlayerFaction (and local !IsSnoozed).
    /// - Suppress Find.TickManager.Pause() inside Window_ResearchComplete.PostClose in MP.
    /// - Skip scribing client-local snoozeUntilTick into World.ExposeData in MP.
    /// </summary>
    [MpCompatFor("ferny.TriumphantResearch")]
    public class TriumphantResearchCompat
    {
        private const string LogPrefix = "[MPCompat - TriumphantResearch] ";

        private static FieldInfo fAdding;
        private static PropertyInfo pIsSnoozed;
        private static Type windowType;
        private static FieldInfo fSoundComplete;
        private static FieldInfo fModSettings;
        private static FieldInfo fPauseAfterClose;

        public TriumphantResearchCompat(ModContentPack mod)
        {
            var finishPatchType = AccessTools.TypeByName("TriumphantResearch.ResearchManager_FinishProject_Patch");
            var srrPatchType = AccessTools.TypeByName("TriumphantResearch.Patch_CM_Semi_Random_Research");
            var snoozeType = AccessTools.TypeByName("TriumphantResearch.ResearchSnoozeTracker");
            windowType = AccessTools.TypeByName("TriumphantResearch.Window_ResearchComplete");
            var defsOfType = AccessTools.TypeByName("TriumphantResearch.DefsOf");
            var modType = AccessTools.TypeByName("TriumphantResearch.TriumphantResearchMod");
            var settingsType = AccessTools.TypeByName("TriumphantResearch.TriumphantResearchSettings");

            fAdding = finishPatchType == null ? null : AccessTools.Field(finishPatchType, "adding");
            pIsSnoozed = snoozeType == null ? null : AccessTools.Property(snoozeType, "IsSnoozed");
            fSoundComplete = defsOfType == null ? null : AccessTools.Field(defsOfType, "TR_ResearchComplete");
            fModSettings = modType == null ? null : AccessTools.Field(modType, "settings");
            fPauseAfterClose = settingsType == null ? null : AccessTools.Field(settingsType, "pauseAfterClose");

            var harmony = MpCompat.harmony;
            int patched = 0;

            var finishPrefix = finishPatchType == null ? null : AccessTools.Method(finishPatchType, "Prefix");
            if (finishPrefix != null)
            {
                harmony.Patch(finishPrefix, prefix: new HarmonyMethod(typeof(TriumphantResearchCompat), nameof(PreFinishPatch)));
                patched++;
            }

            var srrPrefix = srrPatchType == null ? null : AccessTools.Method(srrPatchType, "Prefix");
            if (srrPrefix != null)
            {
                harmony.Patch(srrPrefix, prefix: new HarmonyMethod(typeof(TriumphantResearchCompat), nameof(PreSrrFinishPatch)));
                patched++;
            }

            var postClose = windowType == null ? null : AccessTools.Method(windowType, "PostClose");
            if (postClose != null)
            {
                harmony.Patch(postClose,
                    prefix: new HarmonyMethod(typeof(TriumphantResearchCompat), nameof(PreWindowPostClose)),
                    finalizer: new HarmonyMethod(typeof(TriumphantResearchCompat), nameof(FinWindowPostClose)));
                patched++;
            }

            var snoozeExpose = snoozeType == null ? null : AccessTools.Method(snoozeType, "ExposeData");
            if (snoozeExpose != null)
            {
                harmony.Patch(snoozeExpose, prefix: new HarmonyMethod(typeof(TriumphantResearchCompat), nameof(PreSnoozeExpose)));
                patched++;
            }

            Log.Message(LogPrefix + $"initialized ({patched} patches).");
        }

        private static bool IsSnoozedLocal()
        {
            if (pIsSnoozed == null) return false;
            try { return (bool)pIsSnoozed.GetValue(null); }
            catch { return false; }
        }

        private static void ShowPopupLocal(ResearchProjectDef proj)
        {
            if (windowType == null || proj == null || Find.WindowStack == null) return;
            fAdding?.SetValue(null, true);
            try
            {
                var win = Activator.CreateInstance(windowType, proj) as Window;
                if (win != null) Find.WindowStack.Add(win);
            }
            catch (Exception ex)
            {
                Log.Warning(LogPrefix + "Failed to open Window_ResearchComplete: " + ex);
            }
            finally
            {
                fAdding?.SetValue(null, false);
            }
        }

        private static void PlaySoundLocal()
        {
            var sound = fSoundComplete?.GetValue(null) as SoundDef;
            if (sound != null)
                sound.PlayOneShotOnCamera();
        }

        // Target: TriumphantResearch.ResearchManager_FinishProject_Patch.Prefix(ResearchProjectDef proj, ref bool doCompletionDialog, ref bool doCompletionLetter)
        private static bool PreFinishPatch(ResearchProjectDef __0, ref bool __1, ref bool __2)
        {
            if (!MP.IsInMultiplayer) return true;
            if (Current.ProgramState != ProgramState.Playing || Find.GameInitData != null || __0 == null)
                return false;

            bool hasUnlocks = __0.UnlockedDefs != null && __0.UnlockedDefs.Count > 0;
            if (hasUnlocks)
            {
                // Deterministic on all peers regardless of local snooze state
                __1 = false;
                __2 = false;
                if (ResearchProgressionUtil.IsLocalRealPlayer() && !IsSnoozedLocal())
                    ShowPopupLocal(__0);
            }
            else
            {
                if (ResearchProgressionUtil.IsLocalRealPlayer() && !IsSnoozedLocal())
                    PlaySoundLocal();
            }
            return false;
        }

        // Target: TriumphantResearch.Patch_CM_Semi_Random_Research.Prefix(ResearchProjectDef proj, ref bool doCompletionDialog, Pawn researcher, ref bool doCompletionLetter)
        private static bool PreSrrFinishPatch(ResearchProjectDef __0, ref bool __1, ref bool __3, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (Current.ProgramState != ProgramState.Playing || Find.GameInitData != null || __0 == null)
            {
                __result = true;
                return false;
            }

            bool hasUnlocks = __0.UnlockedDefs != null && __0.UnlockedDefs.Count > 0;
            if (hasUnlocks)
            {
                // Deterministic across all peers regardless of local snooze
                __1 = false;
                __3 = false;
                __result = false;
                if (ResearchProgressionUtil.IsLocalRealPlayer() && !IsSnoozedLocal())
                    ShowPopupLocal(__0);
                return false;
            }

            if (ResearchProgressionUtil.IsLocalRealPlayer() && !IsSnoozedLocal())
                PlaySoundLocal();
            __result = true;
            return false;
        }

        private static void PreWindowPostClose(ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || fModSettings == null || fPauseAfterClose == null) return;
            var settings = fModSettings.GetValue(null);
            if (settings == null) return;
            __state = (bool)fPauseAfterClose.GetValue(settings);
            if (__state) fPauseAfterClose.SetValue(settings, false);
        }

        private static void FinWindowPostClose(bool __state)
        {
            if (!__state || fModSettings == null || fPauseAfterClose == null) return;
            var settings = fModSettings.GetValue(null);
            if (settings != null) fPauseAfterClose.SetValue(settings, true);
        }

        private static bool PreSnoozeExpose()
        {
            return !MP.IsInMultiplayer;
        }
    }

    // =========================================================================
    // 2. SemiRandomResearchProgressionContinued (cruesoe.semirandompfork.continued) — SRR-1
    // =========================================================================
    /// <summary>
    /// Full multifaction isolation & determinism for Semi Random Research Progression Continued:
    /// - Host-syncs all 17 sim-affecting SemiRandomResearchSettings fields (restoring local
    ///   settings on ClearAllMapsAndWorld & around DoSettingsWindowContents).
    /// - Stops local SemiRandomResearchSettings.UpdateSettings from mutating sim state;
    ///   routes host settings changes through SyncSrrSettings across all real player factions.
    /// - Stores & swaps per-faction ResearchTracker, ResearchSnoozeTracker, and
    ///   ResearchRateTracker state via GameComponent_SrrMp on FactionContext push/pop/change.
    /// - Skips ResearchTracker.WorldComponentTick, FinalizeInit SettingsChanged(), and
    ///   ResearchRateTracker.WorldComponentTick in MP when featureEnabled == false; otherwise
    ///   iterates real player factions deterministically (never Spectator) and bypasses the
    ///   client-local !SemiRandomResearchWindowOpen check.
    /// - Fixes Patch_ResearchManager_FinishProject.AnnounceCompletion: removes client-local
    ///   LongEventHandler.AnyEventNowOrWaiting gate on LetterStack.ReceiveLetter, gates
    ///   autoOpenOnCompletion on local RealPlayerFaction, and suppresses Pause() in MP.
    /// - Wraps MainTabWindow_NextResearch.PreOpen with Rand.PushState/PopState.
    /// </summary>
    [MpCompatFor("cruesoe.semirandompfork.continued")]
    public class SemiRandomResearchCompat
    {
        private const string LogPrefix = "[MPCompat - SemiRandomResearch] ";

        internal static bool Active;

        // Mod & Settings reflection
        internal static Type modType, settingsType, trackerType, snoozeType, rateType;
        internal static Type historyEntryType, projectRateDataType, tabSwitcherType;
        internal static FieldInfo fModSettings;
        internal static MethodInfo mTabSwitcherApply;

        // Settings fields (17 sim-affecting + 1 UI read)
        internal static FieldInfo fFeatureEnabled, fRerollAllEveryTime, fForceLowestTechLevel;
        internal static FieldInfo fRestrictToFactionTechLevel, fAllowOneHigherTechProject, fAllowSwitchingResearch;
        internal static FieldInfo fProgressAddsChoice, fShowCompletionLetter, fAutoPickNextResearch;
        internal static FieldInfo fAllowSnoozing, fAllowManualReroll, fAmountSelection;
        internal static FieldInfo fAvailableProjectCount, fAdditionalProjectPerXColonists, fMaxProjectCount;
        internal static FieldInfo fReofferAfterAmountOfRerolls, fEqualizeCost, fAutoOpenOnCompletion;

        // ResearchTracker fields & methods
        internal static FieldInfo fCurrentAvailableProjects, fLastOfferedProjects, fLastOfferedForRevision;
        internal static FieldInfo fNotChosenProjects, fCurrentRerollState, fCurrentProjects;
        internal static FieldInfo fAdditionalAvailableProjects, fSnoozeHeldSlots, fCompletedHistory;
        internal static FieldInfo fResearchPaused, fPausedTypeKey, fRerolled;
        internal static FieldInfo fProjectDefsCacheByType, fCurrentProjectDefsCacheByType, fCompletedTypes;
        internal static FieldInfo fTickCounter, fAdditionalProjectsRefresh, fPendingWorldGenOffers;
        internal static FieldInfo fLastPicked, fLoggedMessages, fActiveByTypeKeyStale, fResearchTabOpened;
        internal static MethodInfo mGetOffersRev, mSetOffersRev, mGetCompletionRev, mSetCompletionRev;
        internal static MethodInfo mSettingsChanged, mTrackerWorldTick;
        internal static FieldInfo fHistProject, fHistTick;

        // ResearchSnoozeTracker fields
        internal static FieldInfo fSnoozedProjects, fSnoozeVersion, fExcludedSnoozeVersion, fExcludedCompletionRevision;
        internal static MethodInfo mSnoozeGet;

        // ResearchRateTracker fields & methods
        internal static FieldInfo fProjectDataCache, fGlobalRateSamples, fNextSampleTick;
        internal static FieldInfo fPreviousProjectDefNames, fCategoryRateSamples;
        internal static FieldInfo fRateLastProgress, fRateSamples;
        internal static MethodInfo mRateWorldTick, mRatePruneFinished;

        // FinishProject patch reflection
        internal static MethodInfo mBuildCompletionLetterText;

        internal sealed class SrrSettingsSnapshot
        {
            public bool featureEnabled = true;
            public bool rerollAllEveryTime = true;
            public bool forceLowestTechLevel;
            public bool restrictToFactionTechLevel;
            public bool allowOneHigherTechProject;
            public bool allowSwitchingResearch;
            public int progressAddsChoice;
            public bool showCompletionLetter = true;
            public bool autoPickNextResearch;
            public bool allowSnoozing = true;
            public int allowManualReroll;
            public int amountSelection;
            public int availableProjectCount = 3;
            public int additionalProjectPerXColonists = 3;
            public int maxProjectCount = 6;
            public int reofferAfterAmountOfRerolls = 3;
            public bool equalizeCost;
        }

        private static SrrSettingsSnapshot localSettingsBackup;
        private static bool sessionSettingsApplied;
        [ThreadStatic] private static bool inSettingsWindow;
        [ThreadStatic] private static bool inSyncApply;
        [ThreadStatic] private static bool inTrackerTickLoop;
        [ThreadStatic] private static bool inRateTickLoop;

        public SemiRandomResearchCompat(ModContentPack mod)
        {
            modType = AccessTools.TypeByName("CM_Semi_Random_Research.SemiRandomResearchMod");
            settingsType = AccessTools.TypeByName("CM_Semi_Random_Research.SemiRandomResearchSettings");
            trackerType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchTracker");
            snoozeType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchSnoozeTracker");
            rateType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchRateTracker");
            historyEntryType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchHistoryEntry");
            projectRateDataType = rateType == null ? null : AccessTools.Inner(rateType, "ProjectRateData");
            tabSwitcherType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchTabWindowSwitcher");

            if (modType == null || settingsType == null || trackerType == null)
            {
                Log.Warning(LogPrefix + "Core types not found, compat inactive.");
                return;
            }

            Active = true;
            fModSettings = AccessTools.Field(modType, "settings");
            mTabSwitcherApply = tabSwitcherType == null ? null : AccessTools.Method(tabSwitcherType, "Apply");

            // Settings fields
            fFeatureEnabled = AccessTools.Field(settingsType, "featureEnabled");
            fRerollAllEveryTime = AccessTools.Field(settingsType, "rerollAllEveryTime");
            fForceLowestTechLevel = AccessTools.Field(settingsType, "forceLowestTechLevel");
            fRestrictToFactionTechLevel = AccessTools.Field(settingsType, "restrictToFactionTechLevel");
            fAllowOneHigherTechProject = AccessTools.Field(settingsType, "allowOneHigherTechProject");
            fAllowSwitchingResearch = AccessTools.Field(settingsType, "allowSwitchingResearch");
            fProgressAddsChoice = AccessTools.Field(settingsType, "progressAddsChoice");
            fShowCompletionLetter = AccessTools.Field(settingsType, "showCompletionLetter");
            fAutoPickNextResearch = AccessTools.Field(settingsType, "autoPickNextResearch");
            fAllowSnoozing = AccessTools.Field(settingsType, "allowSnoozing");
            fAllowManualReroll = AccessTools.Field(settingsType, "allowManualReroll");
            fAmountSelection = AccessTools.Field(settingsType, "amountSelection");
            fAvailableProjectCount = AccessTools.Field(settingsType, "availableProjectCount");
            fAdditionalProjectPerXColonists = AccessTools.Field(settingsType, "additionalProjectPerXColonists");
            fMaxProjectCount = AccessTools.Field(settingsType, "maxProjectCount");
            fReofferAfterAmountOfRerolls = AccessTools.Field(settingsType, "reofferAfterAmountOfRerolls");
            fEqualizeCost = AccessTools.Field(settingsType, "equalizeCost");
            fAutoOpenOnCompletion = AccessTools.Field(settingsType, "autoOpenOnCompletion");

            // ResearchTracker fields & methods
            fCurrentAvailableProjects = AccessTools.Field(trackerType, "currentAvailableProjects");
            fLastOfferedProjects = AccessTools.Field(trackerType, "lastOfferedProjects");
            fLastOfferedForRevision = AccessTools.Field(trackerType, "lastOfferedForRevision");
            fNotChosenProjects = AccessTools.Field(trackerType, "notChosenProjects");
            fCurrentRerollState = AccessTools.Field(trackerType, "currentRerollState");
            fCurrentProjects = AccessTools.Field(trackerType, "currentProjects");
            fAdditionalAvailableProjects = AccessTools.Field(trackerType, "additionalAvailableProjects");
            fSnoozeHeldSlots = AccessTools.Field(trackerType, "snoozeHeldSlots");
            fCompletedHistory = AccessTools.Field(trackerType, "completedHistory");
            fResearchPaused = AccessTools.Field(trackerType, "researchPaused");
            fPausedTypeKey = AccessTools.Field(trackerType, "pausedTypeKey");
            fRerolled = AccessTools.Field(trackerType, "rerolled");
            fProjectDefsCacheByType = AccessTools.Field(trackerType, "projectDefsCacheByType");
            fCurrentProjectDefsCacheByType = AccessTools.Field(trackerType, "currentProjectDefsCacheByType");
            fCompletedTypes = AccessTools.Field(trackerType, "completedTypes");
            fTickCounter = AccessTools.Field(trackerType, "tickCounter");
            fAdditionalProjectsRefresh = AccessTools.Field(trackerType, "additionalProjectsRefresh");
            fPendingWorldGenOffers = AccessTools.Field(trackerType, "pendingWorldGenOffers");
            fLastPicked = AccessTools.Field(trackerType, "lastPicked");
            fLoggedMessages = AccessTools.Field(trackerType, "loggedMessages");
            fActiveByTypeKeyStale = AccessTools.Field(trackerType, "activeByTypeKeyStale");
            fResearchTabOpened = AccessTools.Field(trackerType, "researchTabOpened");
            mGetOffersRev = AccessTools.PropertyGetter(trackerType, "OffersRevision");
            mSetOffersRev = AccessTools.PropertySetter(trackerType, "OffersRevision");
            mGetCompletionRev = AccessTools.PropertyGetter(trackerType, "CompletionRevision");
            mSetCompletionRev = AccessTools.PropertySetter(trackerType, "CompletionRevision");
            mSettingsChanged = AccessTools.Method(trackerType, "SettingsChanged");
            mTrackerWorldTick = AccessTools.Method(trackerType, "WorldComponentTick");

            if (historyEntryType != null)
            {
                fHistProject = AccessTools.Field(historyEntryType, "project");
                fHistTick = AccessTools.Field(historyEntryType, "tick");
            }

            if (snoozeType != null)
            {
                fSnoozedProjects = AccessTools.Field(snoozeType, "snoozedProjects");
                fSnoozeVersion = AccessTools.Field(snoozeType, "snoozeVersion");
                fExcludedSnoozeVersion = AccessTools.Field(snoozeType, "excludedSnoozeVersion");
                fExcludedCompletionRevision = AccessTools.Field(snoozeType, "excludedCompletionRevision");
                mSnoozeGet = AccessTools.Method(snoozeType, "Get");
            }

            if (rateType != null)
            {
                fProjectDataCache = AccessTools.Field(rateType, "projectDataCache");
                fGlobalRateSamples = AccessTools.Field(rateType, "globalRateSamples");
                fNextSampleTick = AccessTools.Field(rateType, "nextSampleTick");
                fPreviousProjectDefNames = AccessTools.Field(rateType, "previousProjectDefNames");
                fCategoryRateSamples = AccessTools.Field(rateType, "categoryRateSamples");
                mRateWorldTick = AccessTools.Method(rateType, "WorldComponentTick");
                mRatePruneFinished = AccessTools.Method(rateType, "PruneFinishedProjects");
            }
            if (projectRateDataType != null)
            {
                fRateLastProgress = AccessTools.Field(projectRateDataType, "lastSampleProgress");
                fRateSamples = AccessTools.Field(projectRateDataType, "rateSamples");
            }

            var finishPatchType = AccessTools.TypeByName("CM_Semi_Random_Research.Patch_ResearchManager_FinishProject");
            mBuildCompletionLetterText = finishPatchType == null ? null : AccessTools.Method(finishPatchType, "BuildCompletionLetterText");

            MP.RegisterSyncMethod(typeof(SemiRandomResearchCompat), nameof(SyncSrrSettings));

            var harmony = MpCompat.harmony;
            int patched = 0;

            // 1. Settings UI isolation & synced WriteSettings / UpdateSettings
            var doSettings = AccessTools.Method(modType, "DoSettingsWindowContents", new[] { typeof(Rect) });
            if (doSettings != null)
            {
                harmony.Patch(doSettings,
                    prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreDoSettings)),
                    finalizer: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(FinDoSettings)));
                patched++;
            }

            var writeSettings = AccessTools.Method(modType, "WriteSettings");
            if (writeSettings != null)
            {
                harmony.Patch(writeSettings,
                    prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreWriteSettings)),
                    finalizer: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(FinWriteSettings)));
                patched++;
            }

            var updateSettings = AccessTools.Method(settingsType, "UpdateSettings");
            if (updateSettings != null)
            {
                harmony.Patch(updateSettings, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreUpdateSettings)));
                patched++;
            }

            harmony.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)),
                prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreClearAllMapsAndWorld)));
            patched++;

            // 2. FactionContext hooks for per-faction swapping
            var fcType = AccessTools.TypeByName("Multiplayer.Client.Factions.FactionContext");
            var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            var fcPush = fcType == null ? null : AccessTools.Method(fcType, "Push", new[] { typeof(Faction), typeof(bool) });
            var fcPop = fcType == null ? null : AccessTools.Method(fcType, "Pop", Type.EmptyTypes);
            var fcChange = mpType == null ? null : AccessTools.Method(mpType, "ChangeRealPlayerFaction", new[] { typeof(Faction) });
            if (fcPush != null) { harmony.Patch(fcPush, postfix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PostFactionPush))); patched++; }
            if (fcPop != null) { harmony.Patch(fcPop, postfix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PostFactionPop))); patched++; }
            if (fcChange != null) { harmony.Patch(fcChange, postfix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PostFactionChange))); patched++; }

            // 3. ResearchTracker FinalizeInit, WorldComponentTick, and SemiRandomResearchWindowOpen
            var trackerFinInit = AccessTools.Method(trackerType, "FinalizeInit", new[] { typeof(bool) });
            if (trackerFinInit != null)
            {
                harmony.Patch(trackerFinInit, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreTrackerFinalizeInit)));
                patched++;
            }

            if (mTrackerWorldTick != null)
            {
                harmony.Patch(mTrackerWorldTick, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreTrackerWorldTick)));
                patched++;
            }

            var windowOpenGetter = AccessTools.PropertyGetter(trackerType, "SemiRandomResearchWindowOpen");
            if (windowOpenGetter != null)
            {
                harmony.Patch(windowOpenGetter, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreSemiRandomWindowOpen)));
                patched++;
            }

            // 4. ResearchRateTracker FinalizeInit & WorldComponentTick
            if (rateType != null)
            {
                var rateFinInit = AccessTools.Method(rateType, "FinalizeInit", new[] { typeof(bool) });
                if (rateFinInit != null)
                {
                    harmony.Patch(rateFinInit, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreRateFinalizeInit)));
                    patched++;
                }
                if (mRateWorldTick != null)
                {
                    harmony.Patch(mRateWorldTick, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreRateWorldTick)));
                    patched++;
                }
            }

            // 5. Patch_ResearchManager_FinishProject & AddProgress
            if (finishPatchType != null)
            {
                var finPre = AccessTools.Method(finishPatchType, "Prefix");
                var finPost = AccessTools.Method(finishPatchType, "Postfix");
                var announce = AccessTools.Method(finishPatchType, "AnnounceCompletion");
                if (finPre != null) { harmony.Patch(finPre, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreFinishGuard))); patched++; }
                if (finPost != null) { harmony.Patch(finPost, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreFinishGuard))); patched++; }
                if (announce != null) { harmony.Patch(announce, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreAnnounceCompletion))); patched++; }
            }

            var addProgType = AccessTools.TypeByName("CM_Semi_Random_Research.Patch_ResearchManager_AddProgress");
            var offerOnProg = addProgType == null ? null : AccessTools.Method(addProgType, "OfferOnProgress");
            if (offerOnProg != null)
            {
                harmony.Patch(offerOnProg, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreOfferOnProgress)));
                patched++;
            }

            // 6. MainTabWindow_NextResearch.PreOpen Rand isolation
            var nextResearchWinType = AccessTools.TypeByName("CM_Semi_Random_Research.MainTabWindow_NextResearch");
            var preOpen = nextResearchWinType == null ? null : AccessTools.Method(nextResearchWinType, "PreOpen");
            if (preOpen != null)
            {
                harmony.Patch(preOpen,
                    prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreNextResearchOpen)),
                    finalizer: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(FinNextResearchOpen)));
                patched++;
            }

            Log.Message(LogPrefix + $"initialized ({patched} patches).");
        }

        // ---- Settings Snapshot Helpers ----

        internal static object GetSettingsObj() => fModSettings?.GetValue(null);

        internal static bool IsFeatureEnabled()
        {
            var s = GetSettingsObj();
            return s != null && fFeatureEnabled != null && (bool)fFeatureEnabled.GetValue(s);
        }

        internal static bool IsShowCompletionLetter()
        {
            var s = GetSettingsObj();
            return s != null && fShowCompletionLetter != null && (bool)fShowCompletionLetter.GetValue(s);
        }

        internal static bool IsAutoOpenOnCompletion()
        {
            var s = GetSettingsObj();
            return s != null && fAutoOpenOnCompletion != null && (bool)fAutoOpenOnCompletion.GetValue(s);
        }

        internal static SrrSettingsSnapshot ReadSettingsSnapshot()
        {
            var snap = new SrrSettingsSnapshot();
            var s = GetSettingsObj();
            if (s == null) return snap;

            if (fFeatureEnabled != null) snap.featureEnabled = (bool)fFeatureEnabled.GetValue(s);
            if (fRerollAllEveryTime != null) snap.rerollAllEveryTime = (bool)fRerollAllEveryTime.GetValue(s);
            if (fForceLowestTechLevel != null) snap.forceLowestTechLevel = (bool)fForceLowestTechLevel.GetValue(s);
            if (fRestrictToFactionTechLevel != null) snap.restrictToFactionTechLevel = (bool)fRestrictToFactionTechLevel.GetValue(s);
            if (fAllowOneHigherTechProject != null) snap.allowOneHigherTechProject = (bool)fAllowOneHigherTechProject.GetValue(s);
            if (fAllowSwitchingResearch != null) snap.allowSwitchingResearch = (bool)fAllowSwitchingResearch.GetValue(s);
            if (fProgressAddsChoice != null) snap.progressAddsChoice = Convert.ToInt32(fProgressAddsChoice.GetValue(s));
            if (fShowCompletionLetter != null) snap.showCompletionLetter = (bool)fShowCompletionLetter.GetValue(s);
            if (fAutoPickNextResearch != null) snap.autoPickNextResearch = (bool)fAutoPickNextResearch.GetValue(s);
            if (fAllowSnoozing != null) snap.allowSnoozing = (bool)fAllowSnoozing.GetValue(s);
            if (fAllowManualReroll != null) snap.allowManualReroll = Convert.ToInt32(fAllowManualReroll.GetValue(s));
            if (fAmountSelection != null) snap.amountSelection = Convert.ToInt32(fAmountSelection.GetValue(s));
            if (fAvailableProjectCount != null) snap.availableProjectCount = (int)fAvailableProjectCount.GetValue(s);
            if (fAdditionalProjectPerXColonists != null) snap.additionalProjectPerXColonists = (int)fAdditionalProjectPerXColonists.GetValue(s);
            if (fMaxProjectCount != null) snap.maxProjectCount = (int)fMaxProjectCount.GetValue(s);
            if (fReofferAfterAmountOfRerolls != null) snap.reofferAfterAmountOfRerolls = (int)fReofferAfterAmountOfRerolls.GetValue(s);
            if (fEqualizeCost != null) snap.equalizeCost = (bool)fEqualizeCost.GetValue(s);
            return snap;
        }

        internal static void WriteSettingsSnapshot(SrrSettingsSnapshot snap)
        {
            var s = GetSettingsObj();
            if (s == null || snap == null) return;

            fFeatureEnabled?.SetValue(s, snap.featureEnabled);
            fRerollAllEveryTime?.SetValue(s, snap.rerollAllEveryTime);
            fForceLowestTechLevel?.SetValue(s, snap.forceLowestTechLevel);
            fRestrictToFactionTechLevel?.SetValue(s, snap.restrictToFactionTechLevel);
            fAllowOneHigherTechProject?.SetValue(s, snap.allowOneHigherTechProject);
            fAllowSwitchingResearch?.SetValue(s, snap.allowSwitchingResearch);
            if (fProgressAddsChoice != null) fProgressAddsChoice.SetValue(s, Enum.ToObject(fProgressAddsChoice.FieldType, snap.progressAddsChoice));
            fShowCompletionLetter?.SetValue(s, snap.showCompletionLetter);
            fAutoPickNextResearch?.SetValue(s, snap.autoPickNextResearch);
            fAllowSnoozing?.SetValue(s, snap.allowSnoozing);
            if (fAllowManualReroll != null) fAllowManualReroll.SetValue(s, Enum.ToObject(fAllowManualReroll.FieldType, snap.allowManualReroll));
            if (fAmountSelection != null) fAmountSelection.SetValue(s, Enum.ToObject(fAmountSelection.FieldType, snap.amountSelection));
            fAvailableProjectCount?.SetValue(s, snap.availableProjectCount);
            fAdditionalProjectPerXColonists?.SetValue(s, snap.additionalProjectPerXColonists);
            fMaxProjectCount?.SetValue(s, snap.maxProjectCount);
            fReofferAfterAmountOfRerolls?.SetValue(s, snap.reofferAfterAmountOfRerolls);
            fEqualizeCost?.SetValue(s, snap.equalizeCost);
        }

        internal static void ApplySessionSettings(SrrSettingsSnapshot snap)
        {
            if (snap == null) return;
            if (!sessionSettingsApplied)
            {
                localSettingsBackup = ReadSettingsSnapshot();
                sessionSettingsApplied = true;
            }
            WriteSettingsSnapshot(snap);
            mTabSwitcherApply?.Invoke(null, null);
        }

        private static void PreClearAllMapsAndWorld()
        {
            if (sessionSettingsApplied && localSettingsBackup != null)
            {
                WriteSettingsSnapshot(localSettingsBackup);
                mTabSwitcherApply?.Invoke(null, null);
            }
            sessionSettingsApplied = false;
            localSettingsBackup = null;
        }

        private static void PreDoSettings()
        {
            if (!MP.IsInMultiplayer || !sessionSettingsApplied) return;
            inSettingsWindow = true;
            if (!MP.IsHosting && localSettingsBackup != null)
                WriteSettingsSnapshot(localSettingsBackup);
        }

        private static void FinDoSettings()
        {
            if (!inSettingsWindow) return;
            inSettingsWindow = false;
            if (!MP.IsInMultiplayer || !sessionSettingsApplied) return;
            if (!MP.IsHosting)
            {
                localSettingsBackup = ReadSettingsSnapshot();
                var comp = GameComponent_SrrMp.Instance;
                if (comp != null && comp.hasSyncedSettings)
                    WriteSettingsSnapshot(comp.syncedSettings);
            }
        }

        private static void PreWriteSettings()
        {
            if (!MP.IsInMultiplayer || !sessionSettingsApplied) return;
            if (!MP.IsHosting && localSettingsBackup != null)
                WriteSettingsSnapshot(localSettingsBackup);
        }

        private static void FinWriteSettings()
        {
            if (!MP.IsInMultiplayer) return;
            var comp = GameComponent_SrrMp.Instance;
            if (MP.IsHosting)
            {
                var snap = ReadSettingsSnapshot();
                localSettingsBackup = snap;
                if (Current.ProgramState == ProgramState.Playing && comp != null)
                {
                    SyncSrrSettings(
                        snap.featureEnabled, snap.rerollAllEveryTime, snap.forceLowestTechLevel,
                        snap.restrictToFactionTechLevel, snap.allowOneHigherTechProject, snap.allowSwitchingResearch,
                        snap.progressAddsChoice, snap.showCompletionLetter, snap.autoPickNextResearch,
                        snap.allowSnoozing, snap.allowManualReroll, snap.amountSelection,
                        snap.availableProjectCount, snap.additionalProjectPerXColonists, snap.maxProjectCount,
                        snap.reofferAfterAmountOfRerolls, snap.equalizeCost);
                }
            }
            else if (sessionSettingsApplied && comp != null && comp.hasSyncedSettings)
            {
                localSettingsBackup = ReadSettingsSnapshot();
                WriteSettingsSnapshot(comp.syncedSettings);
                mTabSwitcherApply?.Invoke(null, null);
            }
        }

        private static bool PreUpdateSettings()
        {
            if (!MP.IsInMultiplayer || inSyncApply) return true;
            // Do not call tracker.SettingsChanged() locally from UI; only refresh local tab ownership.
            mTabSwitcherApply?.Invoke(null, null);
            return false;
        }

        private static void SyncSrrSettings(
            bool featureEnabled, bool rerollAllEveryTime, bool forceLowestTechLevel,
            bool restrictToFactionTechLevel, bool allowOneHigherTechProject, bool allowSwitchingResearch,
            int progressAddsChoice, bool showCompletionLetter, bool autoPickNextResearch,
            bool allowSnoozing, int allowManualReroll, int amountSelection,
            int availableProjectCount, int additionalProjectPerXColonists, int maxProjectCount,
            int reofferAfterAmountOfRerolls, bool equalizeCost)
        {
            var comp = GameComponent_SrrMp.Instance;
            if (comp == null) return;
            var snap = comp.syncedSettings ?? new SrrSettingsSnapshot();
            snap.featureEnabled = featureEnabled;
            snap.rerollAllEveryTime = rerollAllEveryTime;
            snap.forceLowestTechLevel = forceLowestTechLevel;
            snap.restrictToFactionTechLevel = restrictToFactionTechLevel;
            snap.allowOneHigherTechProject = allowOneHigherTechProject;
            snap.allowSwitchingResearch = allowSwitchingResearch;
            snap.progressAddsChoice = progressAddsChoice;
            snap.showCompletionLetter = showCompletionLetter;
            snap.autoPickNextResearch = autoPickNextResearch;
            snap.allowSnoozing = allowSnoozing;
            snap.allowManualReroll = allowManualReroll;
            snap.amountSelection = amountSelection;
            snap.availableProjectCount = availableProjectCount;
            snap.additionalProjectPerXColonists = additionalProjectPerXColonists;
            snap.maxProjectCount = maxProjectCount;
            snap.reofferAfterAmountOfRerolls = reofferAfterAmountOfRerolls;
            snap.equalizeCost = equalizeCost;
            comp.syncedSettings = snap;
            comp.hasSyncedSettings = true;

            inSyncApply = true;
            try
            {
                ApplySessionSettings(snap);
                if (snap.featureEnabled)
                    RefreshAllRealFactions();
            }
            finally
            {
                inSyncApply = false;
            }
        }

        internal static void RefreshAllRealFactions()
        {
            var tracker = Find.World?.GetComponent(trackerType);
            if (tracker == null || mSettingsChanged == null) return;
            var comp = GameComponent_SrrMp.Instance;
            var factions = ResearchProgressionUtil.GetRealPlayerFactionsSorted();
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                FullCust3.Push(null, f);
                try
                {
                    TribalsEraStore.Ensure();
                    comp?.SwapToFaction(f);
                    mSettingsChanged.Invoke(tracker, null);
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }
        }

        // ---- FactionContext Swap Hooks ----

        private static void PostFactionPush(Faction __result)
        {
            if (__result != null && Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_SrrMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        private static void PostFactionPop(Faction __result)
        {
            if (__result != null && Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_SrrMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        private static void PostFactionChange()
        {
            if (Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_SrrMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        // ---- Tracker & RateTracker Lifecycle / Tick Hooks ----

        private static bool PreTrackerFinalizeInit(object __instance, bool fromLoad)
        {
            if (!MP.IsInMultiplayer) return true;
            mTabSwitcherApply?.Invoke(null, null);
            fPendingWorldGenOffers?.SetValue(__instance, false);

            var comp = GameComponent_SrrMp.Instance;
            if (comp != null)
            {
                if (!comp.hasSyncedSettings && MP.IsHosting)
                {
                    comp.syncedSettings = ReadSettingsSnapshot();
                    comp.hasSyncedSettings = true;
                }
                ApplySessionSettings(comp.syncedSettings ?? new SrrSettingsSnapshot());
            }

            if (IsFeatureEnabled())
                RefreshAllRealFactions();
            return false;
        }

        private static bool PreTrackerWorldTick(object __instance)
        {
            if (!MP.IsInMultiplayer || inTrackerTickLoop) return true;
            if (!IsFeatureEnabled()) return false;

            var comp = GameComponent_SrrMp.Instance;
            var factions = ResearchProgressionUtil.GetRealPlayerFactionsSorted();
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                FullCust3.Push(null, f);
                try
                {
                    TribalsEraStore.Ensure();
                    comp?.SwapToFaction(f);
                    inTrackerTickLoop = true;
                    try { mTrackerWorldTick?.Invoke(__instance, null); }
                    finally { inTrackerTickLoop = false; }
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }
            return false;
        }

        private static bool PreSemiRandomWindowOpen(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            return false;
        }

        private static bool PreRateFinalizeInit(object __instance, bool fromLoad)
        {
            if (!MP.IsInMultiplayer) return true;
            if (!IsFeatureEnabled()) return false;

            var comp = GameComponent_SrrMp.Instance;
            float initNext = TribalsEraTick.FireClock() + 2500f;
            var factions = ResearchProgressionUtil.GetRealPlayerFactionsSorted();
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                FullCust3.Push(null, f);
                try
                {
                    comp?.SwapToFaction(f);
                    if (fNextSampleTick != null && (float)fNextSampleTick.GetValue(__instance) <= 0f)
                        fNextSampleTick.SetValue(__instance, initNext);
                    mRatePruneFinished?.Invoke(__instance, null);
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }
            return false;
        }

        private static bool PreRateWorldTick(object __instance)
        {
            if (!MP.IsInMultiplayer || inRateTickLoop) return true;
            if (!IsFeatureEnabled()) return false;

            var comp = GameComponent_SrrMp.Instance;
            var factions = ResearchProgressionUtil.GetRealPlayerFactionsSorted();
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                FullCust3.Push(null, f);
                try
                {
                    comp?.SwapToFaction(f);
                    inRateTickLoop = true;
                    try { mRateWorldTick?.Invoke(__instance, null); }
                    finally { inRateTickLoop = false; }
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }
            return false;
        }

        // ---- FinishProject, AddProgress & PreOpen Hooks ----

        private static bool PreFinishGuard()
        {
            if (!MP.IsInMultiplayer) return true;
            var f = Faction.OfPlayerSilentFail;
            if (f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f))
                return false;
            return true;
        }

        private static bool PreOfferOnProgress()
        {
            if (!MP.IsInMultiplayer) return true;
            if (!IsFeatureEnabled()) return false;
            var f = Faction.OfPlayerSilentFail;
            return f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f);
        }

        // Target: Patch_ResearchManager_FinishProject.AnnounceCompletion(ResearchProjectDef proj, Pawn researcher)
        private static bool PreAnnounceCompletion(ResearchProjectDef __0, Pawn __1)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || GenScene.InEntryScene || Current.Game?.World?.worldObjects == null)
                return false;

            var f = Faction.OfPlayerSilentFail;
            if (f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f))
                return false;

            // Deterministic across all peers: NEVER gate LetterStack.ReceiveLetter on client-local LongEventHandler.AnyEventNowOrWaiting!
            if (IsShowCompletionLetter())
            {
                string body = mBuildCompletionLetterText?.Invoke(null, new object[] { __0, __1 }) as string ?? string.Empty;
                var letter = LetterMaker.MakeLetter(
                    "CM_Semi_Random_Research_LetterTitle".Translate(__0.LabelCap),
                    body,
                    LetterDefOf.PositiveEvent,
                    __1 != null ? new LookTargets(__1) : null);
                Find.LetterStack.ReceiveLetter(letter);
            }

            // Local UI tab auto-open only for the finishing player; NEVER call Find.TickManager.Pause() in MP!
            if (ResearchProgressionUtil.IsLocalRealPlayer() && IsAutoOpenOnCompletion())
            {
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    try
                    {
                        if (Find.UIRoot is UIRoot_Play && IsAutoOpenOnCompletion())
                            Find.MainTabsRoot?.SetCurrentTab(MainButtonDefOf.Research);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(LogPrefix + "Error in queued UI tab open: " + ex);
                    }
                });
            }
            return false;
        }

        private static void PreNextResearchOpen(ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer) return;
            Rand.PushState(Gen.HashCombineInt(718293, Find.TickManager?.TicksGame ?? 0));
            __state = true;
        }

        private static void FinNextResearchOpen(bool __state)
        {
            if (__state) Rand.PopState();
        }
    }

    public sealed class SrrHistoryEntryRecord : IExposable
    {
        public ResearchProjectDef project;
        public int tick;

        public void ExposeData()
        {
            Scribe_Defs.Look(ref project, "project");
            Scribe_Values.Look(ref tick, "tick", 0);
        }
    }

    public sealed class SrrProjectRateRecord : IExposable
    {
        public string defName;
        public float lastSampleProgress = -1f;
        public List<float> rateSamples = new List<float>();

        public void ExposeData()
        {
            Scribe_Values.Look(ref defName, "defName");
            Scribe_Values.Look(ref lastSampleProgress, "lastSampleProgress", -1f);
            Scribe_Collections.Look(ref rateSamples, "rateSamples", LookMode.Value);
            if (rateSamples == null) rateSamples = new List<float>();
        }
    }

    public sealed class SrrCategoryRateRecord : IExposable
    {
        public string key;
        public List<float> rateSamples = new List<float>();

        public void ExposeData()
        {
            Scribe_Values.Look(ref key, "key");
            Scribe_Collections.Look(ref rateSamples, "rateSamples", LookMode.Value);
            if (rateSamples == null) rateSamples = new List<float>();
        }
    }

    public sealed class SrrFactionRecord : IExposable
    {
        // ResearchTracker state
        public List<ResearchProjectDef> currentAvailableProjects = new List<ResearchProjectDef>();
        public List<ResearchProjectDef> lastOfferedProjects = new List<ResearchProjectDef>();
        public Dictionary<ResearchProjectDef, int> notChosenProjects = new Dictionary<ResearchProjectDef, int>();
        public Dictionary<string, int> currentRerollState = new Dictionary<string, int>();
        public List<ResearchProjectDef> currentProjects = new List<ResearchProjectDef>();
        public HashSet<ResearchProjectDef> additionalAvailableProjects = new HashSet<ResearchProjectDef>();
        public Dictionary<string, int> snoozeHeldSlots = new Dictionary<string, int>();
        public List<SrrHistoryEntryRecord> completedHistory = new List<SrrHistoryEntryRecord>();
        public bool researchPaused;
        public string pausedTypeKey;
        public Dictionary<string, bool> rerolled = new Dictionary<string, bool>();
        public Dictionary<string, bool> lastPicked = new Dictionary<string, bool>();
        public int tickCounter;
        public bool additionalProjectsRefresh = true;
        public bool pendingWorldGenOffers;
        public bool researchTabOpened;
        public int offersRevision;
        public int completionRevision;

        // ResearchSnoozeTracker state
        public HashSet<ResearchProjectDef> snoozedProjects = new HashSet<ResearchProjectDef>();

        // ResearchRateTracker state
        public float nextSampleTick;
        public List<float> globalRateSamples = new List<float>();
        public HashSet<string> previousProjectDefNames = new HashSet<string>();
        public List<SrrProjectRateRecord> projectRates = new List<SrrProjectRateRecord>();
        public List<SrrCategoryRateRecord> categoryRates = new List<SrrCategoryRateRecord>();

        private List<ResearchProjectDef> ncKeys;
        private List<int> ncVals;
        private List<string> rsKeys;
        private List<int> rsVals;
        private List<string> shKeys;
        private List<int> shVals;
        private List<string> rrKeys;
        private List<bool> rrVals;
        private List<string> lpKeys;
        private List<bool> lpVals;

        public void ExposeData()
        {
            Scribe_Collections.Look(ref currentAvailableProjects, "currentAvailableProjects", LookMode.Def);
            Scribe_Collections.Look(ref lastOfferedProjects, "lastOfferedProjects", LookMode.Def);
            Scribe_Collections.Look(ref notChosenProjects, "notChosenProjects", LookMode.Def, LookMode.Value, ref ncKeys, ref ncVals);
            Scribe_Collections.Look(ref currentRerollState, "currentRerollState", LookMode.Value, LookMode.Value, ref rsKeys, ref rsVals);
            Scribe_Collections.Look(ref currentProjects, "currentProjects", LookMode.Def);
            Scribe_Collections.Look(ref additionalAvailableProjects, "additionalAvailableProjects", LookMode.Def);
            Scribe_Collections.Look(ref snoozeHeldSlots, "snoozeHeldSlots", LookMode.Value, LookMode.Value, ref shKeys, ref shVals);
            Scribe_Collections.Look(ref completedHistory, "completedHistory", LookMode.Deep);
            Scribe_Values.Look(ref researchPaused, "researchPaused", false);
            Scribe_Values.Look(ref pausedTypeKey, "pausedTypeKey", null);
            Scribe_Collections.Look(ref rerolled, "rerolled", LookMode.Value, LookMode.Value, ref rrKeys, ref rrVals);
            Scribe_Collections.Look(ref lastPicked, "lastPicked", LookMode.Value, LookMode.Value, ref lpKeys, ref lpVals);
            Scribe_Values.Look(ref tickCounter, "tickCounter", 0);
            Scribe_Values.Look(ref additionalProjectsRefresh, "additionalProjectsRefresh", true);
            Scribe_Values.Look(ref pendingWorldGenOffers, "pendingWorldGenOffers", false);
            Scribe_Values.Look(ref researchTabOpened, "researchTabOpened", false);
            Scribe_Values.Look(ref offersRevision, "offersRevision", 0);
            Scribe_Values.Look(ref completionRevision, "completionRevision", 0);

            Scribe_Collections.Look(ref snoozedProjects, "snoozedProjects", LookMode.Def);

            Scribe_Values.Look(ref nextSampleTick, "nextSampleTick", 0f);
            Scribe_Collections.Look(ref globalRateSamples, "globalRateSamples", LookMode.Value);
            Scribe_Collections.Look(ref previousProjectDefNames, "previousProjectDefNames", LookMode.Value);
            Scribe_Collections.Look(ref projectRates, "projectRates", LookMode.Deep);
            Scribe_Collections.Look(ref categoryRates, "categoryRates", LookMode.Deep);

            EnsureNonNull();
        }

        public void EnsureNonNull()
        {
            if (currentAvailableProjects == null) currentAvailableProjects = new List<ResearchProjectDef>();
            if (lastOfferedProjects == null) lastOfferedProjects = new List<ResearchProjectDef>();
            if (notChosenProjects == null) notChosenProjects = new Dictionary<ResearchProjectDef, int>();
            if (currentRerollState == null) currentRerollState = new Dictionary<string, int>();
            if (currentProjects == null) currentProjects = new List<ResearchProjectDef>();
            if (additionalAvailableProjects == null) additionalAvailableProjects = new HashSet<ResearchProjectDef>();
            if (snoozeHeldSlots == null) snoozeHeldSlots = new Dictionary<string, int>();
            if (completedHistory == null) completedHistory = new List<SrrHistoryEntryRecord>();
            if (rerolled == null) rerolled = new Dictionary<string, bool>();
            if (lastPicked == null) lastPicked = new Dictionary<string, bool>();
            if (snoozedProjects == null) snoozedProjects = new HashSet<ResearchProjectDef>();
            if (globalRateSamples == null) globalRateSamples = new List<float>();
            if (previousProjectDefNames == null) previousProjectDefNames = new HashSet<string>();
            if (projectRates == null) projectRates = new List<SrrProjectRateRecord>();
            if (categoryRates == null) categoryRates = new List<SrrCategoryRateRecord>();

            currentAvailableProjects.RemoveAll(d => d == null);
            lastOfferedProjects.RemoveAll(d => d == null);
            currentProjects.RemoveAll(d => d == null);
            additionalAvailableProjects.RemoveWhere(d => d == null);
            completedHistory.RemoveAll(e => e == null || e.project == null);
            snoozedProjects.RemoveWhere(d => d == null);
        }
    }

    public class GameComponent_SrrMp : GameComponent
    {
        public static GameComponent_SrrMp Instance => Current.Game?.GetComponent<GameComponent_SrrMp>();

        public Dictionary<int, SrrFactionRecord> records = new Dictionary<int, SrrFactionRecord>();
        private List<int> recKeys;
        private List<SrrFactionRecord> recVals;

        public bool hasSyncedSettings;
        internal SemiRandomResearchCompat.SrrSettingsSnapshot syncedSettings = new SemiRandomResearchCompat.SrrSettingsSnapshot();

        private int activeFactionId = -1;
        [ThreadStatic] private static bool inSwap;

        public GameComponent_SrrMp(Game game) { }

        private void InitSession()
        {
            if (!SemiRandomResearchCompat.Active) return;
            if (!MP.IsInMultiplayer)
            {
                syncedSettings = SemiRandomResearchCompat.ReadSettingsSnapshot();
                hasSyncedSettings = true;
                return;
            }
            StripSpectatorRecords();
            if (!hasSyncedSettings && MP.IsHosting)
            {
                syncedSettings = SemiRandomResearchCompat.ReadSettingsSnapshot();
                hasSyncedSettings = true;
            }
            SemiRandomResearchCompat.ApplySessionSettings(syncedSettings ?? new SemiRandomResearchCompat.SrrSettingsSnapshot());
            var f = Faction.OfPlayerSilentFail;
            if (f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f))
                SwapToFaction(f);
        }

        public override void StartedNewGame() { base.StartedNewGame(); InitSession(); }
        public override void LoadedGame() { base.LoadedGame(); InitSession(); }
        public override void FinalizeInit() { base.FinalizeInit(); InitSession(); }

        public override void ExposeData()
        {
            if (!SemiRandomResearchCompat.Active) return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (MP.IsInMultiplayer && activeFactionId >= 0 && !TribalsEraStore.IsSpectatorId(activeFactionId))
                    CaptureFromLive(GetOrCreateRecord(activeFactionId));
                StripSpectatorRecords();
                if (MP.IsInMultiplayer && !hasSyncedSettings && MP.IsHosting)
                {
                    syncedSettings = SemiRandomResearchCompat.ReadSettingsSnapshot();
                    hasSyncedSettings = true;
                }
            }

            Scribe_Collections.Look(ref records, "srrFactionRecords", LookMode.Value, LookMode.Deep, ref recKeys, ref recVals);
            if (records == null) records = new Dictionary<int, SrrFactionRecord>();

            Scribe_Values.Look(ref hasSyncedSettings, "srrHasSyncedSettings", false);
            if (syncedSettings == null) syncedSettings = new SemiRandomResearchCompat.SrrSettingsSnapshot();
            Scribe_Values.Look(ref syncedSettings.featureEnabled, "srr_featureEnabled", true);
            Scribe_Values.Look(ref syncedSettings.rerollAllEveryTime, "srr_rerollAllEveryTime", true);
            Scribe_Values.Look(ref syncedSettings.forceLowestTechLevel, "srr_forceLowestTechLevel", false);
            Scribe_Values.Look(ref syncedSettings.restrictToFactionTechLevel, "srr_restrictToFactionTechLevel", false);
            Scribe_Values.Look(ref syncedSettings.allowOneHigherTechProject, "srr_allowOneHigherTechProject", false);
            Scribe_Values.Look(ref syncedSettings.allowSwitchingResearch, "srr_allowSwitchingResearch", false);
            Scribe_Values.Look(ref syncedSettings.progressAddsChoice, "srr_progressAddsChoice", 0);
            Scribe_Values.Look(ref syncedSettings.showCompletionLetter, "srr_showCompletionLetter", true);
            Scribe_Values.Look(ref syncedSettings.autoPickNextResearch, "srr_autoPickNextResearch", false);
            Scribe_Values.Look(ref syncedSettings.allowSnoozing, "srr_allowSnoozing", true);
            Scribe_Values.Look(ref syncedSettings.allowManualReroll, "srr_allowManualReroll", 0);
            Scribe_Values.Look(ref syncedSettings.amountSelection, "srr_amountSelection", 0);
            Scribe_Values.Look(ref syncedSettings.availableProjectCount, "srr_availableProjectCount", 3);
            Scribe_Values.Look(ref syncedSettings.additionalProjectPerXColonists, "srr_additionalProjectPerXColonists", 3);
            Scribe_Values.Look(ref syncedSettings.maxProjectCount, "srr_maxProjectCount", 6);
            Scribe_Values.Look(ref syncedSettings.reofferAfterAmountOfRerolls, "srr_reofferAfterAmountOfRerolls", 3);
            Scribe_Values.Look(ref syncedSettings.equalizeCost, "srr_equalizeCost", false);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                StripSpectatorRecords();
                activeFactionId = -1;
                if (MP.IsInMultiplayer)
                {
                    // Legacy save migration: seed first real player from WorldComponents if no per-faction records exist yet
                    if (records.Count == 0)
                    {
                        var first = ResearchProgressionUtil.LowestRealPlayer();
                        if (first != null)
                            CaptureFromLive(GetOrCreateRecord(first.loadID));
                    }
                    if (hasSyncedSettings)
                        SemiRandomResearchCompat.ApplySessionSettings(syncedSettings);
                }
            }
        }

        private void StripSpectatorRecords()
        {
            if (records == null || records.Count == 0) return;
            Faction spec = TribalsEraStore.Spectator();
            List<int> bad = null;
            foreach (var kv in records)
            {
                if (kv.Key < 0 || TribalsEraStore.IsSpectatorId(kv.Key, spec))
                {
                    if (bad == null) bad = new List<int>();
                    bad.Add(kv.Key);
                }
            }
            if (bad != null)
            {
                for (int i = 0; i < bad.Count; i++)
                    records.Remove(bad[i]);
            }
        }

        private SrrFactionRecord GetOrCreateRecord(int factionId)
        {
            if (!records.TryGetValue(factionId, out var rec) || rec == null)
            {
                rec = new SrrFactionRecord();
                records[factionId] = rec;
            }
            rec.EnsureNonNull();
            return rec;
        }

        public void SwapToFaction(Faction target)
        {
            if (!SemiRandomResearchCompat.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (inSwap || Find.World == null) return;
            inSwap = true;
            try
            {
                if (activeFactionId >= 0 && !TribalsEraStore.IsSpectatorId(activeFactionId))
                {
                    if (target != null && target.IsPlayer && !TribalsEraStore.IsSpectator(target) && target.loadID == activeFactionId)
                        return;
                    CaptureFromLive(GetOrCreateRecord(activeFactionId));
                }

                if (target == null || !target.IsPlayer || TribalsEraStore.IsSpectator(target))
                {
                    activeFactionId = -1;
                    ApplyToLive(new SrrFactionRecord());
                    return;
                }

                activeFactionId = target.loadID;
                ApplyToLive(GetOrCreateRecord(activeFactionId));
            }
            finally
            {
                inSwap = false;
            }
        }

        private static void CaptureFromLive(SrrFactionRecord rec)
        {
            rec.EnsureNonNull();
            var tracker = Find.World?.GetComponent(SemiRandomResearchCompat.trackerType);
            if (tracker != null)
            {
                rec.currentAvailableProjects = CloneList(SemiRandomResearchCompat.fCurrentAvailableProjects?.GetValue(tracker) as List<ResearchProjectDef>);
                rec.lastOfferedProjects = CloneList(SemiRandomResearchCompat.fLastOfferedProjects?.GetValue(tracker) as List<ResearchProjectDef>);
                rec.notChosenProjects = CloneDict(SemiRandomResearchCompat.fNotChosenProjects?.GetValue(tracker) as Dictionary<ResearchProjectDef, int>);
                rec.currentRerollState = CloneDict(SemiRandomResearchCompat.fCurrentRerollState?.GetValue(tracker) as Dictionary<string, int>);
                rec.currentProjects = CloneList(SemiRandomResearchCompat.fCurrentProjects?.GetValue(tracker) as List<ResearchProjectDef>);
                rec.additionalAvailableProjects = CloneSet(SemiRandomResearchCompat.fAdditionalAvailableProjects?.GetValue(tracker) as HashSet<ResearchProjectDef>);
                rec.snoozeHeldSlots = CloneDict(SemiRandomResearchCompat.fSnoozeHeldSlots?.GetValue(tracker) as Dictionary<string, int>);
                rec.researchPaused = SemiRandomResearchCompat.fResearchPaused != null && (bool)SemiRandomResearchCompat.fResearchPaused.GetValue(tracker);
                rec.pausedTypeKey = SemiRandomResearchCompat.fPausedTypeKey?.GetValue(tracker) as string;
                rec.rerolled = CloneDict(SemiRandomResearchCompat.fRerolled?.GetValue(tracker) as Dictionary<string, bool>);
                rec.lastPicked = CloneDict(SemiRandomResearchCompat.fLastPicked?.GetValue(tracker) as Dictionary<string, bool>);
                rec.tickCounter = SemiRandomResearchCompat.fTickCounter != null ? (int)SemiRandomResearchCompat.fTickCounter.GetValue(tracker) : 0;
                rec.additionalProjectsRefresh = SemiRandomResearchCompat.fAdditionalProjectsRefresh == null || (bool)SemiRandomResearchCompat.fAdditionalProjectsRefresh.GetValue(tracker);
                rec.pendingWorldGenOffers = SemiRandomResearchCompat.fPendingWorldGenOffers != null && (bool)SemiRandomResearchCompat.fPendingWorldGenOffers.GetValue(tracker);
                rec.researchTabOpened = SemiRandomResearchCompat.fResearchTabOpened != null && (bool)SemiRandomResearchCompat.fResearchTabOpened.GetValue(tracker);
                rec.offersRevision = SemiRandomResearchCompat.mGetOffersRev != null ? (int)SemiRandomResearchCompat.mGetOffersRev.Invoke(tracker, null) : 0;
                rec.completionRevision = SemiRandomResearchCompat.mGetCompletionRev != null ? (int)SemiRandomResearchCompat.mGetCompletionRev.Invoke(tracker, null) : 0;

                rec.completedHistory.Clear();
                if (SemiRandomResearchCompat.fCompletedHistory?.GetValue(tracker) is IList histList &&
                    SemiRandomResearchCompat.fHistProject != null && SemiRandomResearchCompat.fHistTick != null)
                {
                    for (int i = 0; i < histList.Count; i++)
                    {
                        var item = histList[i];
                        if (item == null) continue;
                        var proj = SemiRandomResearchCompat.fHistProject.GetValue(item) as ResearchProjectDef;
                        if (proj == null) continue;
                        rec.completedHistory.Add(new SrrHistoryEntryRecord
                        {
                            project = proj,
                            tick = (int)SemiRandomResearchCompat.fHistTick.GetValue(item)
                        });
                    }
                }
            }

            var snooze = SemiRandomResearchCompat.snoozeType == null ? null : Find.World?.GetComponent(SemiRandomResearchCompat.snoozeType);
            if (snooze != null)
            {
                rec.snoozedProjects = CloneSet(SemiRandomResearchCompat.fSnoozedProjects?.GetValue(snooze) as HashSet<ResearchProjectDef>);
            }

            var rate = SemiRandomResearchCompat.rateType == null ? null : Find.World?.GetComponent(SemiRandomResearchCompat.rateType);
            if (rate != null)
            {
                rec.nextSampleTick = SemiRandomResearchCompat.fNextSampleTick != null ? (float)SemiRandomResearchCompat.fNextSampleTick.GetValue(rate) : 0f;
                rec.globalRateSamples = CloneList(SemiRandomResearchCompat.fGlobalRateSamples?.GetValue(rate) as List<float>);
                rec.previousProjectDefNames = CloneSet(SemiRandomResearchCompat.fPreviousProjectDefNames?.GetValue(rate) as HashSet<string>);

                rec.projectRates.Clear();
                if (SemiRandomResearchCompat.fProjectDataCache?.GetValue(rate) is IDictionary pdDict &&
                    SemiRandomResearchCompat.fRateLastProgress != null && SemiRandomResearchCompat.fRateSamples != null)
                {
                    foreach (DictionaryEntry de in pdDict)
                    {
                        if (de.Key is string k && de.Value != null)
                        {
                            rec.projectRates.Add(new SrrProjectRateRecord
                            {
                                defName = k,
                                lastSampleProgress = (float)SemiRandomResearchCompat.fRateLastProgress.GetValue(de.Value),
                                rateSamples = CloneList(SemiRandomResearchCompat.fRateSamples.GetValue(de.Value) as List<float>)
                            });
                        }
                    }
                    rec.projectRates.Sort((a, b) => string.CompareOrdinal(a.defName, b.defName));
                }

                rec.categoryRates.Clear();
                if (SemiRandomResearchCompat.fCategoryRateSamples?.GetValue(rate) is Dictionary<string, List<float>> catDict)
                {
                    foreach (var kv in catDict)
                    {
                        rec.categoryRates.Add(new SrrCategoryRateRecord
                        {
                            key = kv.Key,
                            rateSamples = CloneList(kv.Value)
                        });
                    }
                    rec.categoryRates.Sort((a, b) => string.CompareOrdinal(a.key, b.key));
                }
            }
        }

        private static void ApplyToLive(SrrFactionRecord rec)
        {
            rec.EnsureNonNull();
            var tracker = Find.World?.GetComponent(SemiRandomResearchCompat.trackerType);
            if (tracker != null)
            {
                var avail = CloneList(rec.currentAvailableProjects);
                var offered = rec.lastOfferedProjects.Count > 0 ? CloneList(rec.lastOfferedProjects) : CloneList(rec.currentAvailableProjects);
                SemiRandomResearchCompat.fCurrentAvailableProjects?.SetValue(tracker, avail);
                SemiRandomResearchCompat.fLastOfferedProjects?.SetValue(tracker, offered);
                SemiRandomResearchCompat.fLastOfferedForRevision?.SetValue(tracker, CloneList(offered));
                SemiRandomResearchCompat.fNotChosenProjects?.SetValue(tracker, CloneDict(rec.notChosenProjects));
                SemiRandomResearchCompat.fCurrentRerollState?.SetValue(tracker, CloneDict(rec.currentRerollState));
                SemiRandomResearchCompat.fCurrentProjects?.SetValue(tracker, CloneList(rec.currentProjects));
                SemiRandomResearchCompat.fAdditionalAvailableProjects?.SetValue(tracker, CloneSet(rec.additionalAvailableProjects));
                SemiRandomResearchCompat.fSnoozeHeldSlots?.SetValue(tracker, CloneDict(rec.snoozeHeldSlots));
                SemiRandomResearchCompat.fResearchPaused?.SetValue(tracker, rec.researchPaused);
                SemiRandomResearchCompat.fPausedTypeKey?.SetValue(tracker, rec.pausedTypeKey);
                SemiRandomResearchCompat.fRerolled?.SetValue(tracker, CloneDict(rec.rerolled));
                SemiRandomResearchCompat.fLastPicked?.SetValue(tracker, CloneDict(rec.lastPicked));
                SemiRandomResearchCompat.fTickCounter?.SetValue(tracker, rec.tickCounter);
                SemiRandomResearchCompat.fAdditionalProjectsRefresh?.SetValue(tracker, rec.additionalProjectsRefresh);
                SemiRandomResearchCompat.fPendingWorldGenOffers?.SetValue(tracker, rec.pendingWorldGenOffers);
                SemiRandomResearchCompat.fResearchTabOpened?.SetValue(tracker, rec.researchTabOpened);
                SemiRandomResearchCompat.mSetOffersRev?.Invoke(tracker, new object[] { rec.offersRevision });
                SemiRandomResearchCompat.mSetCompletionRev?.Invoke(tracker, new object[] { rec.completionRevision });

                // Invalidate per-faction derived caches on every faction swap
                (SemiRandomResearchCompat.fProjectDefsCacheByType?.GetValue(tracker) as IDictionary)?.Clear();
                (SemiRandomResearchCompat.fCurrentProjectDefsCacheByType?.GetValue(tracker) as IDictionary)?.Clear();
                (SemiRandomResearchCompat.fCompletedTypes?.GetValue(tracker) as HashSet<string>)?.Clear();
                (SemiRandomResearchCompat.fLoggedMessages?.GetValue(tracker) as IDictionary)?.Clear();
                SemiRandomResearchCompat.fActiveByTypeKeyStale?.SetValue(tracker, true);

                if (SemiRandomResearchCompat.fCompletedHistory?.GetValue(tracker) is IList histList &&
                    SemiRandomResearchCompat.historyEntryType != null &&
                    SemiRandomResearchCompat.fHistProject != null && SemiRandomResearchCompat.fHistTick != null)
                {
                    histList.Clear();
                    for (int i = 0; i < rec.completedHistory.Count; i++)
                    {
                        var e = rec.completedHistory[i];
                        if (e?.project == null) continue;
                        var inst = Activator.CreateInstance(SemiRandomResearchCompat.historyEntryType);
                        SemiRandomResearchCompat.fHistProject.SetValue(inst, e.project);
                        SemiRandomResearchCompat.fHistTick.SetValue(inst, e.tick);
                        histList.Add(inst);
                    }
                }
            }

            var snooze = SemiRandomResearchCompat.snoozeType == null ? null : Find.World?.GetComponent(SemiRandomResearchCompat.snoozeType);
            if (snooze != null)
            {
                SemiRandomResearchCompat.fSnoozedProjects?.SetValue(snooze, CloneSet(rec.snoozedProjects));
                if (SemiRandomResearchCompat.fSnoozeVersion != null)
                {
                    int v = (int)SemiRandomResearchCompat.fSnoozeVersion.GetValue(snooze);
                    SemiRandomResearchCompat.fSnoozeVersion.SetValue(snooze, v + 1);
                }
                SemiRandomResearchCompat.fExcludedSnoozeVersion?.SetValue(snooze, -1);
                SemiRandomResearchCompat.fExcludedCompletionRevision?.SetValue(snooze, -1);
            }

            var rate = SemiRandomResearchCompat.rateType == null ? null : Find.World?.GetComponent(SemiRandomResearchCompat.rateType);
            if (rate != null)
            {
                SemiRandomResearchCompat.fNextSampleTick?.SetValue(rate, rec.nextSampleTick);
                SemiRandomResearchCompat.fGlobalRateSamples?.SetValue(rate, CloneList(rec.globalRateSamples));
                SemiRandomResearchCompat.fPreviousProjectDefNames?.SetValue(rate, CloneSet(rec.previousProjectDefNames));

                if (SemiRandomResearchCompat.fProjectDataCache?.GetValue(rate) is IDictionary pdDict &&
                    SemiRandomResearchCompat.projectRateDataType != null &&
                    SemiRandomResearchCompat.fRateLastProgress != null && SemiRandomResearchCompat.fRateSamples != null)
                {
                    pdDict.Clear();
                    for (int i = 0; i < rec.projectRates.Count; i++)
                    {
                        var pr = rec.projectRates[i];
                        if (pr == null || string.IsNullOrEmpty(pr.defName)) continue;
                        var inst = Activator.CreateInstance(SemiRandomResearchCompat.projectRateDataType);
                        SemiRandomResearchCompat.fRateLastProgress.SetValue(inst, pr.lastSampleProgress);
                        SemiRandomResearchCompat.fRateSamples.SetValue(inst, CloneList(pr.rateSamples));
                        pdDict[pr.defName] = inst;
                    }
                }

                if (SemiRandomResearchCompat.fCategoryRateSamples?.GetValue(rate) is Dictionary<string, List<float>> catDict)
                {
                    catDict.Clear();
                    for (int i = 0; i < rec.categoryRates.Count; i++)
                    {
                        var cr = rec.categoryRates[i];
                        if (cr == null || string.IsNullOrEmpty(cr.key)) continue;
                        catDict[cr.key] = CloneList(cr.rateSamples);
                    }
                }
            }
        }

        private static List<T> CloneList<T>(List<T> src) => src == null ? new List<T>() : new List<T>(src);
        private static HashSet<T> CloneSet<T>(HashSet<T> src) => src == null ? new HashSet<T>() : new HashSet<T>(src);
        private static Dictionary<K, V> CloneDict<K, V>(Dictionary<K, V> src) => src == null ? new Dictionary<K, V>() : new Dictionary<K, V>(src);
    }

    // =========================================================================
    // 3. PetoProgression (ferny.PetoProgression) — PETO-1
    // =========================================================================
    /// <summary>
    /// Full multifaction isolation & host-synced settings for PetoProgression:
    /// - Host-syncs PetoProgressionSettings (threatCaps, uncappedEras, randomStyleEvents,
    ///   requireMastery) via GameComponent_PetoMp and restores local settings on exit.
    /// - Intercepts local Find.Storyteller.Notify_DefChanged() from ModSettings.WriteSettings
    ///   and Dialog_PetoSettings.PostClose, dispatching SyncPetoSettings so all peers update
    ///   settings & rebuild StorytellerComps together.
    /// - Makes PetoProgression.State (masteredEras, pendingMasteryEras) per-faction, swapped
    ///   on FactionContext push/pop/change and scribed in GameComponent_PetoMp.
    /// - Fixes State.Tick() to iterate real player factions, check danger ONLY on maps owned
    ///   by that faction, and deliver PP_EraMasteredLabel letters under that faction's context.
    /// - Fixes Storyteller_TryFire_Patch.Prefix to resolve target faction from fi.parms.target
    ///   (Map.ParentFaction / WorldObject.Faction) and read its era via TribalsEraStore,
    ///   registering pending mastery on that target faction's record.
    /// </summary>
    [MpCompatFor("ferny.PetoProgression")]
    public class PetoProgressionCompat
    {
        private const string LogPrefix = "[MPCompat - PetoProgression] ";

        internal static bool Active;

        internal static Type modType, settingsType, stateType, identityType, dialogType;
        internal static FieldInfo fModSettings;
        internal static FieldInfo fThreatCaps, fUncappedEras, fRandomStyleEvents, fRequireMastery;
        internal static MethodInfo mIsEraUncapped, mGetThreatCap;
        internal static FieldInfo fMasteredEras, fPendingMasteryEras;
        internal static PropertyInfo pPetoIsActive;

        internal sealed class PetoSettingsSnapshot
        {
            public Dictionary<TechLevel, float> threatCaps = new Dictionary<TechLevel, float>();
            public Dictionary<TechLevel, bool> uncappedEras = new Dictionary<TechLevel, bool>();
            public bool randomStyleEvents;
            public bool requireMastery;

            public static PetoSettingsSnapshot CreateDefaults()
            {
                return new PetoSettingsSnapshot
                {
                    threatCaps = new Dictionary<TechLevel, float>
                    {
                        [TechLevel.Animal] = 50f,
                        [TechLevel.Neolithic] = 700f,
                        [TechLevel.Medieval] = 1500f,
                        [TechLevel.Industrial] = 5000f,
                        [TechLevel.Spacer] = 8000f,
                        [TechLevel.Ultra] = 10000f,
                        [TechLevel.Archotech] = 10000f,
                    },
                    uncappedEras = new Dictionary<TechLevel, bool>
                    {
                        [TechLevel.Animal] = false,
                        [TechLevel.Neolithic] = false,
                        [TechLevel.Medieval] = false,
                        [TechLevel.Industrial] = false,
                        [TechLevel.Spacer] = false,
                        [TechLevel.Ultra] = true,
                        [TechLevel.Archotech] = true,
                    },
                    randomStyleEvents = false,
                    requireMastery = false
                };
            }
        }

        private static PetoSettingsSnapshot localSettingsBackup;
        private static bool sessionSettingsApplied;
        [ThreadStatic] private static bool inSettingsWindow;
        [ThreadStatic] private static bool suppressNotifyDefChanged;

        public PetoProgressionCompat(ModContentPack mod)
        {
            modType = AccessTools.TypeByName("PetoProgression.PetoProgressionMod");
            settingsType = AccessTools.TypeByName("PetoProgression.PetoProgressionSettings");
            stateType = AccessTools.TypeByName("PetoProgression.State");
            identityType = AccessTools.TypeByName("PetoProgression.PetoIdentity");
            dialogType = AccessTools.TypeByName("PetoProgression.Dialog_PetoSettings");

            if (modType == null || settingsType == null || stateType == null)
            {
                Log.Warning(LogPrefix + "Core types not found, compat inactive.");
                return;
            }

            Active = true;
            fModSettings = AccessTools.Field(modType, "settings");
            fThreatCaps = AccessTools.Field(settingsType, "threatCaps");
            fUncappedEras = AccessTools.Field(settingsType, "uncappedEras");
            fRandomStyleEvents = AccessTools.Field(settingsType, "randomStyleEvents");
            fRequireMastery = AccessTools.Field(settingsType, "requireMastery");
            mIsEraUncapped = AccessTools.Method(settingsType, "IsEraUncapped", new[] { typeof(TechLevel) });
            mGetThreatCap = AccessTools.Method(settingsType, "GetThreatCap", new[] { typeof(TechLevel) });

            fMasteredEras = AccessTools.Field(stateType, "masteredEras");
            fPendingMasteryEras = AccessTools.Field(stateType, "pendingMasteryEras");
            pPetoIsActive = identityType == null ? null : AccessTools.Property(identityType, "IsActive");

            MP.RegisterSyncMethod(typeof(PetoProgressionCompat), nameof(SyncPetoSettings));

            var harmony = MpCompat.harmony;
            int patched = 0;

            // 1. Settings UI & WriteSettings / Dialog_PetoSettings sync
            var doSettings = AccessTools.Method(modType, "DoSettingsWindowContents", new[] { typeof(Rect) });
            if (doSettings != null)
            {
                harmony.Patch(doSettings,
                    prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreDoSettings)),
                    finalizer: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(FinDoSettings)));
                patched++;
            }

            var writeSettings = AccessTools.Method(modType, "WriteSettings");
            if (writeSettings != null)
            {
                harmony.Patch(writeSettings,
                    prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreWriteSettings)),
                    finalizer: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(FinWriteSettings)));
                patched++;
            }

            if (dialogType != null)
            {
                var dlgClose = AccessTools.Method(dialogType, "PostClose");
                if (dlgClose != null)
                {
                    harmony.Patch(dlgClose,
                        prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreDialogPostClose)),
                        finalizer: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(FinDialogPostClose)));
                    patched++;
                }
            }

            harmony.Patch(AccessTools.Method(typeof(Storyteller), nameof(Storyteller.Notify_DefChanged)),
                prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreStorytellerNotifyDefChanged)));
            patched++;

            harmony.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)),
                prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreClearAllMapsAndWorld)));
            patched++;

            // 2. FactionContext hooks for per-faction State swap
            var fcType = AccessTools.TypeByName("Multiplayer.Client.Factions.FactionContext");
            var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            var fcPush = fcType == null ? null : AccessTools.Method(fcType, "Push", new[] { typeof(Faction), typeof(bool) });
            var fcPop = fcType == null ? null : AccessTools.Method(fcType, "Pop", Type.EmptyTypes);
            var fcChange = mpType == null ? null : AccessTools.Method(mpType, "ChangeRealPlayerFaction", new[] { typeof(Faction) });
            if (fcPush != null) { harmony.Patch(fcPush, postfix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PostFactionPush))); patched++; }
            if (fcPop != null) { harmony.Patch(fcPop, postfix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PostFactionPop))); patched++; }
            if (fcChange != null) { harmony.Patch(fcChange, postfix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PostFactionChange))); patched++; }

            // 3. Per-faction State.Tick & Storyteller_TryFire_Patch & VFETribals guard
            var stateTick = AccessTools.Method(stateType, "Tick");
            if (stateTick != null)
            {
                harmony.Patch(stateTick, prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreStateTick)));
                patched++;
            }

            var tryFirePatchType = AccessTools.TypeByName("PetoProgression.Storyteller_TryFire_Patch");
            var tryFirePrefix = tryFirePatchType == null ? null : AccessTools.Method(tryFirePatchType, "Prefix");
            if (tryFirePrefix != null)
            {
                harmony.Patch(tryFirePrefix, prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreTryFirePatch)));
                patched++;
            }

            var vfetPatchType = AccessTools.TypeByName("PetoProgression.VFETribals_CanUseTargetInternal_Patch");
            var vfetPostfix = vfetPatchType == null ? null : AccessTools.Method(vfetPatchType, "Postfix");
            if (vfetPostfix != null)
            {
                harmony.Patch(vfetPostfix, prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreVfetCanUseTarget)));
                patched++;
            }

            Log.Message(LogPrefix + $"initialized ({patched} patches).");
        }

        // ---- Settings Snapshot & Sync ----

        internal static object GetSettingsObj() => fModSettings?.GetValue(null);

        internal static bool IsPetoActive()
        {
            if (pPetoIsActive == null) return false;
            try { return (bool)pPetoIsActive.GetValue(null); }
            catch { return false; }
        }

        internal static PetoSettingsSnapshot ReadSettingsSnapshot()
        {
            var snap = new PetoSettingsSnapshot();
            var s = GetSettingsObj();
            if (s == null) return snap;
            if (fThreatCaps?.GetValue(s) is Dictionary<TechLevel, float> caps)
                snap.threatCaps = new Dictionary<TechLevel, float>(caps);
            if (fUncappedEras?.GetValue(s) is Dictionary<TechLevel, bool> uncaps)
                snap.uncappedEras = new Dictionary<TechLevel, bool>(uncaps);
            if (fRandomStyleEvents != null) snap.randomStyleEvents = (bool)fRandomStyleEvents.GetValue(s);
            if (fRequireMastery != null) snap.requireMastery = (bool)fRequireMastery.GetValue(s);
            return snap;
        }

        internal static void WriteSettingsSnapshot(PetoSettingsSnapshot snap)
        {
            var s = GetSettingsObj();
            if (s == null || snap == null) return;
            fThreatCaps?.SetValue(s, new Dictionary<TechLevel, float>(snap.threatCaps));
            fUncappedEras?.SetValue(s, new Dictionary<TechLevel, bool>(snap.uncappedEras));
            fRandomStyleEvents?.SetValue(s, snap.randomStyleEvents);
            fRequireMastery?.SetValue(s, snap.requireMastery);
        }

        internal static void ApplySessionSettings(PetoSettingsSnapshot snap, bool rebuildStorytellerComps)
        {
            if (snap == null) return;
            if (!sessionSettingsApplied)
            {
                localSettingsBackup = ReadSettingsSnapshot();
                sessionSettingsApplied = true;
            }
            WriteSettingsSnapshot(snap);
            if (rebuildStorytellerComps && Find.Storyteller != null && IsPetoActive())
                Find.Storyteller.Notify_DefChanged();
        }

        private static void PushHostSettingsToSession(PetoSettingsSnapshot snap)
        {
            var techKeys = new List<int>();
            var capVals = new List<float>();
            foreach (var kv in snap.threatCaps.OrderBy(k => (int)k.Key))
            {
                techKeys.Add((int)kv.Key);
                capVals.Add(kv.Value);
            }
            var uncapKeys = new List<int>();
            var uncapVals = new List<bool>();
            foreach (var kv in snap.uncappedEras.OrderBy(k => (int)k.Key))
            {
                uncapKeys.Add((int)kv.Key);
                uncapVals.Add(kv.Value);
            }
            SyncPetoSettings(techKeys.ToArray(), capVals.ToArray(), uncapKeys.ToArray(), uncapVals.ToArray(),
                snap.randomStyleEvents, snap.requireMastery);
        }

        private static void SyncPetoSettings(
            int[] capKeys, float[] capVals, int[] uncapKeys, bool[] uncapVals,
            bool randomStyleEvents, bool requireMastery)
        {
            var comp = GameComponent_PetoMp.Instance;
            if (comp == null) return;

            var snap = new PetoSettingsSnapshot
            {
                randomStyleEvents = randomStyleEvents,
                requireMastery = requireMastery
            };
            if (capKeys != null && capVals != null)
            {
                int n = Math.Min(capKeys.Length, capVals.Length);
                for (int i = 0; i < n; i++)
                    snap.threatCaps[(TechLevel)capKeys[i]] = capVals[i];
            }
            if (uncapKeys != null && uncapVals != null)
            {
                int n = Math.Min(uncapKeys.Length, uncapVals.Length);
                for (int i = 0; i < n; i++)
                    snap.uncappedEras[(TechLevel)uncapKeys[i]] = uncapVals[i];
            }

            comp.syncedSettings = snap;
            comp.hasSyncedSettings = true;
            ApplySessionSettings(snap, rebuildStorytellerComps: true);
        }

        private static void PreClearAllMapsAndWorld()
        {
            if (sessionSettingsApplied && localSettingsBackup != null)
                WriteSettingsSnapshot(localSettingsBackup);
            sessionSettingsApplied = false;
            localSettingsBackup = null;
        }

        private static bool PreStorytellerNotifyDefChanged()
        {
            return !suppressNotifyDefChanged;
        }

        private static void PreDoSettings()
        {
            if (!MP.IsInMultiplayer || !sessionSettingsApplied) return;
            inSettingsWindow = true;
            if (!MP.IsHosting && localSettingsBackup != null)
                WriteSettingsSnapshot(localSettingsBackup);
        }

        private static void FinDoSettings()
        {
            if (!inSettingsWindow) return;
            inSettingsWindow = false;
            if (!MP.IsInMultiplayer || !sessionSettingsApplied) return;
            if (!MP.IsHosting)
            {
                localSettingsBackup = ReadSettingsSnapshot();
                var comp = GameComponent_PetoMp.Instance;
                if (comp != null && comp.hasSyncedSettings)
                    WriteSettingsSnapshot(comp.syncedSettings);
            }
        }

        private static void PreWriteSettings()
        {
            if (!MP.IsInMultiplayer) return;
            suppressNotifyDefChanged = true;
            if (!MP.IsHosting && sessionSettingsApplied && localSettingsBackup != null)
                WriteSettingsSnapshot(localSettingsBackup);
        }

        private static void FinWriteSettings()
        {
            if (!MP.IsInMultiplayer) return;
            suppressNotifyDefChanged = false;
            var comp = GameComponent_PetoMp.Instance;
            if (MP.IsHosting)
            {
                var snap = ReadSettingsSnapshot();
                localSettingsBackup = snap;
                if (Current.ProgramState == ProgramState.Playing && comp != null)
                    PushHostSettingsToSession(snap);
            }
            else if (sessionSettingsApplied && comp != null && comp.hasSyncedSettings)
            {
                localSettingsBackup = ReadSettingsSnapshot();
                WriteSettingsSnapshot(comp.syncedSettings);
            }
        }

        private static bool PreDialogPostClose()
        {
            if (!MP.IsInMultiplayer) return true;
            suppressNotifyDefChanged = true;
            if (!MP.IsHosting)
            {
                // Non-host closing Dialog_PetoSettings must not overwrite session settings or disk-write host values
                var comp = GameComponent_PetoMp.Instance;
                if (comp != null && comp.hasSyncedSettings)
                    WriteSettingsSnapshot(comp.syncedSettings);
                suppressNotifyDefChanged = false;
                return false;
            }
            return true;
        }

        private static void FinDialogPostClose()
        {
            if (!MP.IsInMultiplayer) return;
            suppressNotifyDefChanged = false;
            if (MP.IsHosting && Current.ProgramState == ProgramState.Playing && GameComponent_PetoMp.Instance != null)
            {
                var snap = ReadSettingsSnapshot();
                localSettingsBackup = snap;
                PushHostSettingsToSession(snap);
            }
        }

        // ---- FactionContext Swap Hooks ----

        private static void PostFactionPush(Faction __result)
        {
            if (__result != null && Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_PetoMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        private static void PostFactionPop(Faction __result)
        {
            if (__result != null && Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_PetoMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        private static void PostFactionChange()
        {
            if (Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_PetoMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        // ---- Per-Faction State.Tick & Storyteller_TryFire_Patch ----

        private static bool PreStateTick()
        {
            if (!MP.IsInMultiplayer) return true;
            var comp = GameComponent_PetoMp.Instance;
            if (comp == null || TribalsEraTick.FireClock() % 250 != 0)
                return false;

            comp.FlushActiveIfReal();
            var factions = ResearchProgressionUtil.GetRealPlayerFactionsSorted();
            var maps = Find.Maps;

            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                if (!comp.records.TryGetValue(f.loadID, out var rec) || rec == null || rec.pendingMasteryEras.Count == 0)
                    continue;

                bool inDanger = false;
                if (maps != null)
                {
                    for (int m = 0; m < maps.Count; m++)
                    {
                        var map = maps[m];
                        if (map != null && map.IsPlayerHome && map.ParentFaction == f &&
                            map.dangerWatcher != null && map.dangerWatcher.DangerRating > StoryDanger.None)
                        {
                            inDanger = true;
                            break;
                        }
                    }
                }
                if (inDanger) continue;

                var toMaster = rec.pendingMasteryEras.OrderBy(t => (int)t).ToList();
                rec.pendingMasteryEras.Clear();
                for (int t = 0; t < toMaster.Count; t++)
                    rec.masteredEras.Add(toMaster[t]);

                FullCust3.Push(null, f);
                try
                {
                    comp.ForceApplyToLive(rec);
                    for (int t = 0; t < toMaster.Count; t++)
                    {
                        var tl = toMaster[t];
                        string eraName = tl.ToStringHuman().CapitalizeFirst();
                        Find.LetterStack.ReceiveLetter(
                            "PP_EraMasteredLabel".Translate(eraName),
                            "PP_EraMasteredDesc".Translate(),
                            LetterDefOf.PositiveEvent);
                    }
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }
            return false;
        }

        // Target: PetoProgression.Storyteller_TryFire_Patch.Prefix(FiringIncident fi)
        private static bool PreTryFirePatch(FiringIncident __0)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || __0.def == null || __0.parms == null || !IsPetoActive())
                return false;
            if (!(__0.def.Worker is IncidentWorker_RaidEnemy) || __0.parms.points <= 0f)
                return false;

            Faction targetFaction = (__0.parms.target as Map)?.ParentFaction;
            if (targetFaction == null || !targetFaction.IsPlayer || TribalsEraStore.IsSpectator(targetFaction))
                targetFaction = (__0.parms.target as WorldObject)?.Faction;
            if (targetFaction == null || !targetFaction.IsPlayer || TribalsEraStore.IsSpectator(targetFaction))
            {
                var cur = Faction.OfPlayerSilentFail;
                targetFaction = (cur != null && cur.IsPlayer && !TribalsEraStore.IsSpectator(cur))
                    ? cur
                    : ResearchProgressionUtil.LowestRealPlayer();
            }
            if (targetFaction == null) return false;

            var settings = GetSettingsObj();
            if (settings == null || mIsEraUncapped == null || mGetThreatCap == null) return false;

            TechLevel techLevel = TribalsEraStore.GetFactionEra(targetFaction) ?? targetFaction.def.techLevel;
            if ((bool)mIsEraUncapped.Invoke(settings, new object[] { techLevel }))
                return false;

            float cap = (float)mGetThreatCap.Invoke(settings, new object[] { techLevel });
            if (__0.parms.points >= cap)
            {
                __0.parms.points = cap;
                GameComponent_PetoMp.Instance?.RegisterPendingMasteryForFaction(targetFaction, techLevel);
            }
            return false;
        }

        private static bool PreVfetCanUseTarget()
        {
            if (!MP.IsInMultiplayer) return true;
            var f = Faction.OfPlayerSilentFail;
            return f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f);
        }
    }

    public sealed class PetoFactionRecord : IExposable
    {
        public HashSet<TechLevel> masteredEras = new HashSet<TechLevel>();
        public HashSet<TechLevel> pendingMasteryEras = new HashSet<TechLevel>();

        public void ExposeData()
        {
            Scribe_Collections.Look(ref masteredEras, "masteredEras", LookMode.Value);
            Scribe_Collections.Look(ref pendingMasteryEras, "pendingMasteryEras", LookMode.Value);
            if (masteredEras == null) masteredEras = new HashSet<TechLevel>();
            if (pendingMasteryEras == null) pendingMasteryEras = new HashSet<TechLevel>();
        }
    }

    public class GameComponent_PetoMp : GameComponent
    {
        public static GameComponent_PetoMp Instance => Current.Game?.GetComponent<GameComponent_PetoMp>();

        public Dictionary<int, PetoFactionRecord> records = new Dictionary<int, PetoFactionRecord>();
        private List<int> recKeys;
        private List<PetoFactionRecord> recVals;

        public bool hasSyncedSettings;
        internal PetoProgressionCompat.PetoSettingsSnapshot syncedSettings = PetoProgressionCompat.PetoSettingsSnapshot.CreateDefaults();
        private List<TechLevel> capKeys;
        private List<float> capVals;
        private List<TechLevel> uncapKeys;
        private List<bool> uncapVals;

        private int activeFactionId = -1;
        [ThreadStatic] private static bool inSwap;

        public GameComponent_PetoMp(Game game) { }

        private void InitSession(bool rebuildStoryteller)
        {
            if (!PetoProgressionCompat.Active) return;
            if (!MP.IsInMultiplayer)
            {
                syncedSettings = PetoProgressionCompat.ReadSettingsSnapshot();
                hasSyncedSettings = true;
                return;
            }
            StripSpectatorRecords();
            if (!hasSyncedSettings && MP.IsHosting)
            {
                syncedSettings = PetoProgressionCompat.ReadSettingsSnapshot();
                hasSyncedSettings = true;
            }
            PetoProgressionCompat.ApplySessionSettings(syncedSettings ?? PetoProgressionCompat.PetoSettingsSnapshot.CreateDefaults(), rebuildStorytellerComps: rebuildStoryteller);
            var f = Faction.OfPlayerSilentFail;
            if (f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f))
                SwapToFaction(f);
        }

        public override void StartedNewGame() { base.StartedNewGame(); InitSession(rebuildStoryteller: true); }
        public override void LoadedGame() { base.LoadedGame(); InitSession(rebuildStoryteller: true); }
        public override void FinalizeInit() { base.FinalizeInit(); InitSession(rebuildStoryteller: true); }

        public override void ExposeData()
        {
            if (!PetoProgressionCompat.Active) return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                FlushActiveIfReal();
                StripSpectatorRecords();
                if (MP.IsInMultiplayer && !hasSyncedSettings && MP.IsHosting)
                {
                    syncedSettings = PetoProgressionCompat.ReadSettingsSnapshot();
                    hasSyncedSettings = true;
                }
            }

            Scribe_Collections.Look(ref records, "petoFactionRecords", LookMode.Value, LookMode.Deep, ref recKeys, ref recVals);
            if (records == null) records = new Dictionary<int, PetoFactionRecord>();

            Scribe_Values.Look(ref hasSyncedSettings, "petoHasSyncedSettings", false);
            if (syncedSettings == null) syncedSettings = new PetoProgressionCompat.PetoSettingsSnapshot();
            Scribe_Collections.Look(ref syncedSettings.threatCaps, "peto_threatCaps", LookMode.Value, LookMode.Value, ref capKeys, ref capVals);
            Scribe_Collections.Look(ref syncedSettings.uncappedEras, "peto_uncappedEras", LookMode.Value, LookMode.Value, ref uncapKeys, ref uncapVals);
            if (syncedSettings.threatCaps == null) syncedSettings.threatCaps = new Dictionary<TechLevel, float>();
            if (syncedSettings.uncappedEras == null) syncedSettings.uncappedEras = new Dictionary<TechLevel, bool>();
            Scribe_Values.Look(ref syncedSettings.randomStyleEvents, "peto_randomStyleEvents", false);
            Scribe_Values.Look(ref syncedSettings.requireMastery, "peto_requireMastery", false);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                StripSpectatorRecords();
                activeFactionId = -1;
                if (MP.IsInMultiplayer)
                {
                    // Legacy save migration from static PetoProgression.State
                    if (records.Count == 0)
                    {
                        var liveMastered = PetoProgressionCompat.fMasteredEras?.GetValue(null) as HashSet<TechLevel>;
                        var livePending = PetoProgressionCompat.fPendingMasteryEras?.GetValue(null) as HashSet<TechLevel>;
                        if ((liveMastered != null && liveMastered.Count > 0) || (livePending != null && livePending.Count > 0))
                        {
                            var first = ResearchProgressionUtil.LowestRealPlayer();
                            if (first != null)
                            {
                                var rec = GetOrCreateRecord(first.loadID);
                                if (liveMastered != null) rec.masteredEras = new HashSet<TechLevel>(liveMastered);
                                if (livePending != null) rec.pendingMasteryEras = new HashSet<TechLevel>(livePending);
                            }
                        }
                    }
                    if (hasSyncedSettings)
                        PetoProgressionCompat.ApplySessionSettings(syncedSettings, rebuildStorytellerComps: false);
                }
            }
        }

        private void StripSpectatorRecords()
        {
            if (records == null || records.Count == 0) return;
            Faction spec = TribalsEraStore.Spectator();
            List<int> bad = null;
            foreach (var kv in records)
            {
                if (kv.Key < 0 || TribalsEraStore.IsSpectatorId(kv.Key, spec))
                {
                    if (bad == null) bad = new List<int>();
                    bad.Add(kv.Key);
                }
            }
            if (bad != null)
            {
                for (int i = 0; i < bad.Count; i++)
                    records.Remove(bad[i]);
            }
        }

        internal PetoFactionRecord GetOrCreateRecord(int factionId)
        {
            if (!records.TryGetValue(factionId, out var rec) || rec == null)
            {
                rec = new PetoFactionRecord();
                records[factionId] = rec;
            }
            if (rec.masteredEras == null) rec.masteredEras = new HashSet<TechLevel>();
            if (rec.pendingMasteryEras == null) rec.pendingMasteryEras = new HashSet<TechLevel>();
            return rec;
        }

        internal void FlushActiveIfReal()
        {
            if (!PetoProgressionCompat.Active || !MP.IsInMultiplayer) return;
            if (activeFactionId < 0 || TribalsEraStore.IsSpectatorId(activeFactionId)) return;
            var rec = GetOrCreateRecord(activeFactionId);
            if (PetoProgressionCompat.fMasteredEras?.GetValue(null) is HashSet<TechLevel> m)
                rec.masteredEras = new HashSet<TechLevel>(m);
            if (PetoProgressionCompat.fPendingMasteryEras?.GetValue(null) is HashSet<TechLevel> p)
                rec.pendingMasteryEras = new HashSet<TechLevel>(p);
        }

        internal void ForceApplyToLive(PetoFactionRecord rec)
        {
            PetoProgressionCompat.fMasteredEras?.SetValue(null, new HashSet<TechLevel>(rec.masteredEras));
            PetoProgressionCompat.fPendingMasteryEras?.SetValue(null, new HashSet<TechLevel>(rec.pendingMasteryEras));
        }

        internal void RegisterPendingMasteryForFaction(Faction f, TechLevel tl)
        {
            if (f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f)) return;
            FlushActiveIfReal();
            var rec = GetOrCreateRecord(f.loadID);
            if (rec.masteredEras.Contains(tl)) return;
            var settings = PetoProgressionCompat.GetSettingsObj();
            if (settings != null && PetoProgressionCompat.mIsEraUncapped != null &&
                (bool)PetoProgressionCompat.mIsEraUncapped.Invoke(settings, new object[] { tl }))
                return;
            rec.pendingMasteryEras.Add(tl);
            if (activeFactionId == f.loadID)
                ForceApplyToLive(rec);
        }

        public void SwapToFaction(Faction target)
        {
            if (!PetoProgressionCompat.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (inSwap) return;
            inSwap = true;
            try
            {
                if (activeFactionId >= 0 && !TribalsEraStore.IsSpectatorId(activeFactionId))
                {
                    if (target != null && target.IsPlayer && !TribalsEraStore.IsSpectator(target) && target.loadID == activeFactionId)
                        return;
                    FlushActiveIfReal();
                }

                if (target == null || !target.IsPlayer || TribalsEraStore.IsSpectator(target))
                {
                    activeFactionId = -1;
                    PetoProgressionCompat.fMasteredEras?.SetValue(null, new HashSet<TechLevel>());
                    PetoProgressionCompat.fPendingMasteryEras?.SetValue(null, new HashSet<TechLevel>());
                    return;
                }

                activeFactionId = target.loadID;
                ForceApplyToLive(GetOrCreateRecord(activeFactionId));
            }
            finally
            {
                inSwap = false;
            }
        }
    }

    // =========================================================================
    // 4. VFETribalDevTweaks (Eragon.VFETribalDevTweaks) — DEV-1
    // =========================================================================
    /// <summary>
    /// Registers VFETribalDevTweaks's dev-mode GiveCornerStonePoint action as a debug-only SyncMethod.
    /// </summary>
    [MpCompatFor("Eragon.VFETribalDevTweaks")]
    public class VFETribalDevTweaksCompat
    {
        public VFETribalDevTweaksCompat(ModContentPack mod)
        {
            var m = AccessTools.Method("VFETribalDevTweaks.VFETribalDevTweaks:GiveCornerStonePoint");
            if (m != null)
            {
                MP.RegisterSyncMethod(m).SetDebugOnly();
                Log.Message("[MPCompat - VFETribalDevTweaks] Registered debug-only SyncMethod for GiveCornerStonePoint.");
            }
            else
            {
                Log.Warning("[MPCompat - VFETribalDevTweaks] GiveCornerStonePoint method not found.");
            }
        }
    }
}
