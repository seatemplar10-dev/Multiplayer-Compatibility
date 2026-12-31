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
            var all = Find.World?.factionManager?.AllFactionsListForReading;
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

            var getCatPath = windowType == null ? null : AccessTools.DeclaredMethod(windowType, "GetCategoryPath", new[] { typeof(DesignationCategoryDef) });
            if (getCatPath != null)
            {
                harmony.Patch(getCatPath, prefix: new HarmonyMethod(typeof(TriumphantResearchCompat), nameof(PreGetCategoryPath)));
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
            if (MP.InInterface) return false;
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
            if (MP.InInterface)
            {
                __result = true;
                return false;
            }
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

        // Window_ResearchComplete.GetCategoryPath matches modExtensions by short type name
        // ("NestedCategoryExtension") and passes every match into BetterArchitect's cached
        // FieldInfo, throwing ArgumentException on VanillaGravshipExpanded.NestedCategoryExtension.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo> nestedParentFieldCache
            = new System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo>();

        private static FieldInfo GetNestedParentCategoryField(Type extType)
        {
            if (extType == null || extType.Name != "NestedCategoryExtension")
                return null;
            return nestedParentFieldCache.GetOrAdd(extType, t =>
            {
                var field = t.GetField("parentCategory", BindingFlags.Instance | BindingFlags.Public);
                return field != null && typeof(DesignationCategoryDef).IsAssignableFrom(field.FieldType) ? field : null;
            });
        }

        private static string ResolveCategoryPath(DesignationCategoryDef category, int depth)
        {
            if (category == null) return string.Empty;
            string label = category.label ?? category.defName ?? string.Empty;
            if (depth >= 16 || category.modExtensions == null)
                return label;
            for (int i = 0; i < category.modExtensions.Count; i++)
            {
                var ext = category.modExtensions[i];
                if (ext == null) continue;
                var field = GetNestedParentCategoryField(ext.GetType());
                if (field == null) continue;
                if (field.GetValue(ext) is DesignationCategoryDef parent && parent != category)
                    return ResolveCategoryPath(parent, depth + 1) + " > " + label;
            }
            return label;
        }

        private static bool PreGetCategoryPath(DesignationCategoryDef __0, ref string __result)
        {
            __result = ResolveCategoryPath(__0, 0);
            return false;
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

        // ResearchTracker compiled fast accessors (FIELD1u)
        internal static Func<object, List<ResearchProjectDef>> gCurrentAvailableProjects, gLastOfferedProjects, gLastOfferedForRevision, gCurrentProjects;
        internal static Action<object, List<ResearchProjectDef>> sCurrentAvailableProjects, sLastOfferedProjects, sLastOfferedForRevision, sCurrentProjects;
        internal static Func<object, Dictionary<ResearchProjectDef, int>> gNotChosenProjects;
        internal static Action<object, Dictionary<ResearchProjectDef, int>> sNotChosenProjects;
        internal static Func<object, Dictionary<string, int>> gCurrentRerollState, gSnoozeHeldSlots;
        internal static Action<object, Dictionary<string, int>> sCurrentRerollState, sSnoozeHeldSlots;
        internal static Func<object, HashSet<ResearchProjectDef>> gAdditionalAvailableProjects;
        internal static Action<object, HashSet<ResearchProjectDef>> sAdditionalAvailableProjects;
        internal static Func<object, IList> gCompletedHistory;
        internal static Func<object, bool> gResearchPaused, gAdditionalProjectsRefresh, gPendingWorldGenOffers, gResearchTabOpened;
        internal static Action<object, bool> sResearchPaused, sAdditionalProjectsRefresh, sPendingWorldGenOffers, sActiveByTypeKeyStale, sResearchTabOpened;
        internal static Func<object, string> gPausedTypeKey;
        internal static Action<object, string> sPausedTypeKey;
        internal static Func<object, Dictionary<string, bool>> gRerolled, gLastPicked;
        internal static Action<object, Dictionary<string, bool>> sRerolled, sLastPicked;
        internal static Func<object, IDictionary> gProjectDefsCacheByType, gCurrentProjectDefsCacheByType, gLoggedMessages;
        internal static Func<object, HashSet<string>> gCompletedTypes;
        internal static Func<object, int> gTickCounter, callGetOffersRev, callGetCompletionRev;
        internal static Action<object, int> sTickCounter, callSetOffersRev, callSetCompletionRev;
        internal static Func<object, ResearchProjectDef> gHistProject;
        internal static Action<object, ResearchProjectDef> sHistProject;
        internal static Func<object, int> gHistTick;
        internal static Action<object, int> sHistTick;

        // ResearchSnoozeTracker compiled fast accessors
        internal static Func<object, HashSet<ResearchProjectDef>> gSnoozedProjects;
        internal static Action<object, HashSet<ResearchProjectDef>> sSnoozedProjects;
        internal static Func<object, int> gSnoozeVersion;
        internal static Action<object, int> sSnoozeVersion, sExcludedSnoozeVersion, sExcludedCompletionRevision;

        // ResearchRateTracker compiled fast accessors
        internal static Func<object, IDictionary> gProjectDataCache;
        internal static Func<object, List<float>> gGlobalRateSamples, gRateSamples;
        internal static Action<object, List<float>> sGlobalRateSamples, sRateSamples;
        internal static Func<object, float> gNextSampleTick, gRateLastProgress;
        internal static Action<object, float> sNextSampleTick, sRateLastProgress;
        internal static Func<object, HashSet<string>> gPreviousProjectDefNames;
        internal static Action<object, HashSet<string>> sPreviousProjectDefNames;
        internal static Func<object, Dictionary<string, List<float>>> gCategoryRateSamples;

        // FinishProject patch reflection
        internal static MethodInfo mBuildCompletionLetterText;
        internal static FieldInfo fFinishDepth, fFinishedChain;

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

            // Compiled fast accessors for hot-path FactionContext swaps (FIELD1u)
            gCurrentAvailableProjects = FastField.MakeGetter<List<ResearchProjectDef>>(fCurrentAvailableProjects);
            sCurrentAvailableProjects = FastField.MakeSetter<List<ResearchProjectDef>>(fCurrentAvailableProjects);
            gLastOfferedProjects = FastField.MakeGetter<List<ResearchProjectDef>>(fLastOfferedProjects);
            sLastOfferedProjects = FastField.MakeSetter<List<ResearchProjectDef>>(fLastOfferedProjects);
            gLastOfferedForRevision = FastField.MakeGetter<List<ResearchProjectDef>>(fLastOfferedForRevision);
            sLastOfferedForRevision = FastField.MakeSetter<List<ResearchProjectDef>>(fLastOfferedForRevision);
            gCurrentProjects = FastField.MakeGetter<List<ResearchProjectDef>>(fCurrentProjects);
            sCurrentProjects = FastField.MakeSetter<List<ResearchProjectDef>>(fCurrentProjects);
            gNotChosenProjects = FastField.MakeGetter<Dictionary<ResearchProjectDef, int>>(fNotChosenProjects);
            sNotChosenProjects = FastField.MakeSetter<Dictionary<ResearchProjectDef, int>>(fNotChosenProjects);
            gCurrentRerollState = FastField.MakeGetter<Dictionary<string, int>>(fCurrentRerollState);
            sCurrentRerollState = FastField.MakeSetter<Dictionary<string, int>>(fCurrentRerollState);
            gSnoozeHeldSlots = FastField.MakeGetter<Dictionary<string, int>>(fSnoozeHeldSlots);
            sSnoozeHeldSlots = FastField.MakeSetter<Dictionary<string, int>>(fSnoozeHeldSlots);
            gAdditionalAvailableProjects = FastField.MakeGetter<HashSet<ResearchProjectDef>>(fAdditionalAvailableProjects);
            sAdditionalAvailableProjects = FastField.MakeSetter<HashSet<ResearchProjectDef>>(fAdditionalAvailableProjects);
            gCompletedHistory = FastField.MakeGetter<IList>(fCompletedHistory);
            gResearchPaused = FastField.MakeGetter<bool>(fResearchPaused);
            sResearchPaused = FastField.MakeSetter<bool>(fResearchPaused);
            gPausedTypeKey = FastField.MakeGetter<string>(fPausedTypeKey);
            sPausedTypeKey = FastField.MakeSetter<string>(fPausedTypeKey);
            gRerolled = FastField.MakeGetter<Dictionary<string, bool>>(fRerolled);
            sRerolled = FastField.MakeSetter<Dictionary<string, bool>>(fRerolled);
            gLastPicked = FastField.MakeGetter<Dictionary<string, bool>>(fLastPicked);
            sLastPicked = FastField.MakeSetter<Dictionary<string, bool>>(fLastPicked);
            gProjectDefsCacheByType = FastField.MakeGetter<IDictionary>(fProjectDefsCacheByType);
            gCurrentProjectDefsCacheByType = FastField.MakeGetter<IDictionary>(fCurrentProjectDefsCacheByType);
            gCompletedTypes = FastField.MakeGetter<HashSet<string>>(fCompletedTypes);
            gLoggedMessages = FastField.MakeGetter<IDictionary>(fLoggedMessages);
            gTickCounter = FastField.MakeGetter<int>(fTickCounter);
            sTickCounter = FastField.MakeSetter<int>(fTickCounter);
            gAdditionalProjectsRefresh = FastField.MakeGetter<bool>(fAdditionalProjectsRefresh);
            sAdditionalProjectsRefresh = FastField.MakeSetter<bool>(fAdditionalProjectsRefresh);
            gPendingWorldGenOffers = FastField.MakeGetter<bool>(fPendingWorldGenOffers);
            sPendingWorldGenOffers = FastField.MakeSetter<bool>(fPendingWorldGenOffers);
            sActiveByTypeKeyStale = FastField.MakeSetter<bool>(fActiveByTypeKeyStale);
            gResearchTabOpened = FastField.MakeGetter<bool>(fResearchTabOpened);
            sResearchTabOpened = FastField.MakeSetter<bool>(fResearchTabOpened);
            callGetOffersRev = FastField.MakeInstanceFunc0<int>(mGetOffersRev);
            callSetOffersRev = FastField.MakeInstanceAction1<int>(mSetOffersRev);
            callGetCompletionRev = FastField.MakeInstanceFunc0<int>(mGetCompletionRev);
            callSetCompletionRev = FastField.MakeInstanceAction1<int>(mSetCompletionRev);
            gHistProject = FastField.MakeGetter<ResearchProjectDef>(fHistProject);
            sHistProject = FastField.MakeSetter<ResearchProjectDef>(fHistProject);
            gHistTick = FastField.MakeGetter<int>(fHistTick);
            sHistTick = FastField.MakeSetter<int>(fHistTick);

            gSnoozedProjects = FastField.MakeGetter<HashSet<ResearchProjectDef>>(fSnoozedProjects);
            sSnoozedProjects = FastField.MakeSetter<HashSet<ResearchProjectDef>>(fSnoozedProjects);
            gSnoozeVersion = FastField.MakeGetter<int>(fSnoozeVersion);
            sSnoozeVersion = FastField.MakeSetter<int>(fSnoozeVersion);
            sExcludedSnoozeVersion = FastField.MakeSetter<int>(fExcludedSnoozeVersion);
            sExcludedCompletionRevision = FastField.MakeSetter<int>(fExcludedCompletionRevision);

            gProjectDataCache = FastField.MakeGetter<IDictionary>(fProjectDataCache);
            gGlobalRateSamples = FastField.MakeGetter<List<float>>(fGlobalRateSamples);
            sGlobalRateSamples = FastField.MakeSetter<List<float>>(fGlobalRateSamples);
            gNextSampleTick = FastField.MakeGetter<float>(fNextSampleTick);
            sNextSampleTick = FastField.MakeSetter<float>(fNextSampleTick);
            gPreviousProjectDefNames = FastField.MakeGetter<HashSet<string>>(fPreviousProjectDefNames);
            sPreviousProjectDefNames = FastField.MakeSetter<HashSet<string>>(fPreviousProjectDefNames);
            gCategoryRateSamples = FastField.MakeGetter<Dictionary<string, List<float>>>(fCategoryRateSamples);
            gRateLastProgress = FastField.MakeGetter<float>(fRateLastProgress);
            sRateLastProgress = FastField.MakeSetter<float>(fRateLastProgress);
            gRateSamples = FastField.MakeGetter<List<float>>(fRateSamples);
            sRateSamples = FastField.MakeSetter<List<float>>(fRateSamples);

            var finishPatchType = AccessTools.TypeByName("CM_Semi_Random_Research.Patch_ResearchManager_FinishProject");
            mBuildCompletionLetterText = finishPatchType == null ? null : AccessTools.Method(finishPatchType, "BuildCompletionLetterText");
            fFinishDepth = finishPatchType == null ? null : AccessTools.Field(finishPatchType, "finishDepth");
            fFinishedChain = finishPatchType == null ? null : AccessTools.Field(finishPatchType, "finishedChain");

            MP.RegisterSyncMethod(typeof(SemiRandomResearchCompat), nameof(SyncSrrSettings));
            MP.RegisterSyncMethod(typeof(SemiRandomResearchCompat), nameof(SyncSetAutoPick));

            var harmony = MpCompat.harmony;
            int patched = 0;

            // 1. Settings UI isolation & synced WriteSettings / SaveSettingsOnly / UpdateSettings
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

            var saveSettingsOnly = AccessTools.DeclaredMethod(modType, "SaveSettingsOnly", Type.EmptyTypes);
            if (saveSettingsOnly != null)
            {
                harmony.Patch(saveSettingsOnly,
                    prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreSaveSettingsOnly)));
                patched++;
            }

            var updateSettings = AccessTools.Method(settingsType, "UpdateSettings");
            if (updateSettings != null)
            {
                harmony.Patch(updateSettings, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreUpdateSettings)));
                patched++;
            }

            harmony.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)),
                postfix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreClearAllMapsAndWorld)));
            patched++;

            // 2. FactionContext hooks for per-faction swapping via MpLifecycleBridge
            if (MpLifecycleBridge.SubscribeFactionContextChanged(OnFactionContextChanged, LifecyclePriority.Normal, harmony))
                patched++;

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
                var finFin = AccessTools.Method(finishPatchType, "Finalizer");
                var announce = AccessTools.Method(finishPatchType, "AnnounceCompletion");
                if (finPre != null) { harmony.Patch(finPre, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreFinishGuard))); patched++; }
                if (finPost != null) { harmony.Patch(finPost, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreFinishGuard))); patched++; }
                if (finFin != null) { harmony.Patch(finFin, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreFinishFinalizerGuard))); patched++; }
                if (announce != null) { harmony.Patch(announce, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreAnnounceCompletion))); patched++; }
            }

            var addProgType = AccessTools.TypeByName("CM_Semi_Random_Research.Patch_ResearchManager_AddProgress");
            var offerOnProg = addProgType == null ? null : AccessTools.Method(addProgType, "OfferOnProgress");
            if (offerOnProg != null)
            {
                harmony.Patch(offerOnProg, prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreOfferOnProgress)));
                patched++;
            }

            // 6. MainTabWindow_NextResearch.PreOpen Rand isolation + DrawAutoPickToggle sync (#29)
            var nextResearchWinType = AccessTools.TypeByName("CM_Semi_Random_Research.MainTabWindow_NextResearch");
            var preOpen = nextResearchWinType == null ? null : AccessTools.Method(nextResearchWinType, "PreOpen");
            if (preOpen != null)
            {
                harmony.Patch(preOpen,
                    prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreNextResearchOpen)),
                    finalizer: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(FinNextResearchOpen)));
                patched++;
            }
            var drawAutoPick = nextResearchWinType == null ? null : AccessTools.DeclaredMethod(nextResearchWinType, "DrawAutoPickToggle", new[] { typeof(Rect) });
            if (drawAutoPick != null && fAutoPickNextResearch != null)
            {
                harmony.Patch(drawAutoPick,
                    prefix: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(PreDrawAutoPick)),
                    finalizer: new HarmonyMethod(typeof(SemiRandomResearchCompat), nameof(FinDrawAutoPick)));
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

        private static void ResetFinishProjectState()
        {
            try
            {
                fFinishDepth?.SetValue(null, 0);
                if (fFinishedChain?.GetValue(null) is IList chain)
                    chain.Clear();
            }
            catch { }
        }

        private static void PreClearAllMapsAndWorld()
        {
            ResetFinishProjectState();
            GameComponent_SrrMp.ClearCaches();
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

        private static bool PreSaveSettingsOnly()
        {
            // In MP, SaveSettingsOnly is called by DrawAutoPickToggle; skip direct disk write so session settings never dirty local config.
            return !MP.IsInMultiplayer;
        }

        private static void PreDrawAutoPick(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || fAutoPickNextResearch == null) return;
            var s = GetSettingsObj();
            if (s != null) __state = (bool)fAutoPickNextResearch.GetValue(s);
        }

        private static void FinDrawAutoPick(bool __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || fAutoPickNextResearch == null) return;
            var s = GetSettingsObj();
            if (s == null) return;
            bool after = (bool)fAutoPickNextResearch.GetValue(s);
            if (after != __state)
            {
                var comp = GameComponent_SrrMp.Instance;
                if (comp != null && !comp.hasSyncedSettings)
                {
                    var snap = ReadSettingsSnapshot();
                    fAutoPickNextResearch.SetValue(s, __state);
                    SyncSrrSettings(
                        snap.featureEnabled, snap.rerollAllEveryTime, snap.forceLowestTechLevel,
                        snap.restrictToFactionTechLevel, snap.allowOneHigherTechProject, snap.allowSwitchingResearch,
                        snap.progressAddsChoice, snap.showCompletionLetter, snap.autoPickNextResearch,
                        snap.allowSnoozing, snap.allowManualReroll, snap.amountSelection,
                        snap.availableProjectCount, snap.additionalProjectPerXColonists, snap.maxProjectCount,
                        snap.reofferAfterAmountOfRerolls, snap.equalizeCost);
                    return;
                }
                fAutoPickNextResearch.SetValue(s, __state);
                SyncSetAutoPick(after);
            }
        }

        private static void SyncSetAutoPick(bool enabled)
        {
            var comp = GameComponent_SrrMp.Instance;
            if (comp == null || !comp.hasSyncedSettings || comp.syncedSettings == null) return;
            comp.syncedSettings.autoPickNextResearch = enabled;
            var s = GetSettingsObj();
            if (s != null && fAutoPickNextResearch != null)
                fAutoPickNextResearch.SetValue(s, enabled);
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

        private static void OnFactionContextChanged(Faction faction)
        {
            if (Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_SrrMp.Instance?.SwapToFaction(faction ?? Faction.OfPlayerSilentFail);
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
            if (!IsFeatureEnabled()) return false;
            var f = Faction.OfPlayerSilentFail;
            if (f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f))
                return false;
            return true;
        }

        private static bool PreFinishFinalizerGuard()
        {
            if (!MP.IsInMultiplayer) return true;
            if (!IsFeatureEnabled())
            {
                ResetFinishProjectState();
                return false;
            }
            var f = Faction.OfPlayerSilentFail;
            if (f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f))
            {
                ResetFinishProjectState();
                return false;
            }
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
            if (!IsFeatureEnabled()) return false;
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
        private static Game cachedGame;
        private static GameComponent_SrrMp cachedInstance;
        private static World cachedWorld;
        private static List<WorldComponent> cachedWorldComps;
        private static int cachedWorldCompCount = -1;
        private static WorldComponent cachedTracker, cachedSnooze, cachedRate;
        private static readonly SrrFactionRecord EmptyRecord = new SrrFactionRecord();

        public static GameComponent_SrrMp Instance
        {
            get
            {
                var g = Current.Game;
                if (g == null) return null;
                if (ReferenceEquals(g, cachedGame) && cachedInstance != null)
                    return cachedInstance;
                cachedGame = g;
                return cachedInstance = g.GetComponent<GameComponent_SrrMp>();
            }
        }

        internal static void ClearCaches()
        {
            cachedGame = null;
            cachedInstance = null;
            cachedWorld = null;
            cachedWorldComps = null;
            cachedWorldCompCount = -1;
            cachedTracker = null;
            cachedSnooze = null;
            cachedRate = null;
        }

        private static void EnsureWorldComps(out WorldComponent tracker, out WorldComponent snooze, out WorldComponent rate)
        {
            var w = Find.World;
            if (w == null)
            {
                tracker = snooze = rate = null;
                return;
            }
            var comps = w.components;
            int count = comps?.Count ?? -1;
            bool needRefresh = !ReferenceEquals(w, cachedWorld) || !ReferenceEquals(comps, cachedWorldComps) || count != cachedWorldCompCount
                || (SemiRandomResearchCompat.trackerType != null && cachedTracker == null)
                || (SemiRandomResearchCompat.snoozeType != null && cachedSnooze == null)
                || (SemiRandomResearchCompat.rateType != null && cachedRate == null);
            if (needRefresh)
            {
                cachedWorld = w;
                cachedWorldComps = comps;
                cachedWorldCompCount = count;
                cachedTracker = SemiRandomResearchCompat.trackerType == null ? null : w.GetComponent(SemiRandomResearchCompat.trackerType);
                cachedSnooze = SemiRandomResearchCompat.snoozeType == null ? null : w.GetComponent(SemiRandomResearchCompat.snoozeType);
                cachedRate = SemiRandomResearchCompat.rateType == null ? null : w.GetComponent(SemiRandomResearchCompat.rateType);
            }
            tracker = cachedTracker;
            snooze = cachedSnooze;
            rate = cachedRate;
        }

        private static bool IsLiveTrackerEmpty()
        {
            EnsureWorldComps(out var tracker, out var snooze, out var rate);
            if (tracker != null)
            {
                var avail = GetField(tracker, SemiRandomResearchCompat.gCurrentAvailableProjects, SemiRandomResearchCompat.fCurrentAvailableProjects);
                if (avail != null && avail.Count > 0) return false;
                var cur = GetField(tracker, SemiRandomResearchCompat.gCurrentProjects, SemiRandomResearchCompat.fCurrentProjects);
                if (cur != null && cur.Count > 0) return false;
                var offered = GetField(tracker, SemiRandomResearchCompat.gLastOfferedProjects, SemiRandomResearchCompat.fLastOfferedProjects);
                if (offered != null && offered.Count > 0) return false;
                var add = GetField(tracker, SemiRandomResearchCompat.gAdditionalAvailableProjects, SemiRandomResearchCompat.fAdditionalAvailableProjects);
                if (add != null && add.Count > 0) return false;
                var notChosen = GetField(tracker, SemiRandomResearchCompat.gNotChosenProjects, SemiRandomResearchCompat.fNotChosenProjects);
                if (notChosen != null && notChosen.Count > 0) return false;
                var hist = GetField(tracker, SemiRandomResearchCompat.gCompletedHistory, SemiRandomResearchCompat.fCompletedHistory);
                if (hist != null && hist.Count > 0) return false;
            }
            if (snooze != null)
            {
                var sn = GetField(snooze, SemiRandomResearchCompat.gSnoozedProjects, SemiRandomResearchCompat.fSnoozedProjects);
                if (sn != null && sn.Count > 0) return false;
            }
            if (rate != null)
            {
                var gr = GetField(rate, SemiRandomResearchCompat.gGlobalRateSamples, SemiRandomResearchCompat.fGlobalRateSamples);
                if (gr != null && gr.Count > 0) return false;
            }
            return true;
        }

        public Dictionary<int, SrrFactionRecord> records = new Dictionary<int, SrrFactionRecord>();
        private List<int> recKeys;
        private List<SrrFactionRecord> recVals;

        public bool hasSyncedSettings;
        internal SemiRandomResearchCompat.SrrSettingsSnapshot syncedSettings = new SemiRandomResearchCompat.SrrSettingsSnapshot();

        private int activeFactionId = -1;
        private bool liveIsEmpty;
        [ThreadStatic] private static bool inSwap;

        public GameComponent_SrrMp(Game game)
        {
            cachedGame = game;
            cachedInstance = this;
        }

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
            liveIsEmpty = false;
            var f = Faction.OfPlayerSilentFail;
            if (f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f))
                SwapToFaction(f);
        }

        public override void StartedNewGame() { base.StartedNewGame(); cachedGame = Current.Game; cachedInstance = this; InitSession(); }
        public override void LoadedGame() { base.LoadedGame(); cachedGame = Current.Game; cachedInstance = this; InitSession(); }
        public override void FinalizeInit() { base.FinalizeInit(); cachedGame = Current.Game; cachedInstance = this; InitSession(); }

        public override void ExposeData()
        {
            cachedGame = Current.Game;
            cachedInstance = this;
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
                liveIsEmpty = false;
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

            var spec = TribalsEraStore.Spectator();
            bool targetIsReal = target != null && target.IsPlayer && !TribalsEraStore.IsSpectator(target, spec);
            if (targetIsReal)
            {
                if (activeFactionId == target.loadID)
                    return;
            }
            else if (activeFactionId == -1 && liveIsEmpty && IsLiveTrackerEmpty())
            {
                return;
            }

            inSwap = true;
            try
            {
                if (activeFactionId >= 0 && !TribalsEraStore.IsSpectatorId(activeFactionId, spec))
                    CaptureFromLive(GetOrCreateRecord(activeFactionId));

                if (!targetIsReal)
                {
                    activeFactionId = -1;
                    liveIsEmpty = true;
                    ApplyToLive(EmptyRecord);
                    return;
                }

                activeFactionId = target.loadID;
                liveIsEmpty = false;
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
            EnsureWorldComps(out var tracker, out var snooze, out var rate);
            if (tracker != null)
            {
                CopyListInto(GetField(tracker, SemiRandomResearchCompat.gCurrentAvailableProjects, SemiRandomResearchCompat.fCurrentAvailableProjects), ref rec.currentAvailableProjects);
                CopyListInto(GetField(tracker, SemiRandomResearchCompat.gLastOfferedProjects, SemiRandomResearchCompat.fLastOfferedProjects), ref rec.lastOfferedProjects);
                CopyDictInto(GetField(tracker, SemiRandomResearchCompat.gNotChosenProjects, SemiRandomResearchCompat.fNotChosenProjects), ref rec.notChosenProjects);
                CopyDictInto(GetField(tracker, SemiRandomResearchCompat.gCurrentRerollState, SemiRandomResearchCompat.fCurrentRerollState), ref rec.currentRerollState);
                CopyListInto(GetField(tracker, SemiRandomResearchCompat.gCurrentProjects, SemiRandomResearchCompat.fCurrentProjects), ref rec.currentProjects);
                CopySetInto(GetField(tracker, SemiRandomResearchCompat.gAdditionalAvailableProjects, SemiRandomResearchCompat.fAdditionalAvailableProjects), ref rec.additionalAvailableProjects);
                CopyDictInto(GetField(tracker, SemiRandomResearchCompat.gSnoozeHeldSlots, SemiRandomResearchCompat.fSnoozeHeldSlots), ref rec.snoozeHeldSlots);
                rec.researchPaused = GetBoolField(tracker, SemiRandomResearchCompat.gResearchPaused, SemiRandomResearchCompat.fResearchPaused, false);
                rec.pausedTypeKey = GetField(tracker, SemiRandomResearchCompat.gPausedTypeKey, SemiRandomResearchCompat.fPausedTypeKey);
                CopyDictInto(GetField(tracker, SemiRandomResearchCompat.gRerolled, SemiRandomResearchCompat.fRerolled), ref rec.rerolled);
                CopyDictInto(GetField(tracker, SemiRandomResearchCompat.gLastPicked, SemiRandomResearchCompat.fLastPicked), ref rec.lastPicked);
                rec.tickCounter = GetIntField(tracker, SemiRandomResearchCompat.gTickCounter, SemiRandomResearchCompat.fTickCounter, 0);
                rec.additionalProjectsRefresh = GetBoolField(tracker, SemiRandomResearchCompat.gAdditionalProjectsRefresh, SemiRandomResearchCompat.fAdditionalProjectsRefresh, true);
                rec.pendingWorldGenOffers = GetBoolField(tracker, SemiRandomResearchCompat.gPendingWorldGenOffers, SemiRandomResearchCompat.fPendingWorldGenOffers, false);
                rec.researchTabOpened = GetBoolField(tracker, SemiRandomResearchCompat.gResearchTabOpened, SemiRandomResearchCompat.fResearchTabOpened, false);
                rec.offersRevision = SemiRandomResearchCompat.callGetOffersRev != null ? SemiRandomResearchCompat.callGetOffersRev(tracker) : (SemiRandomResearchCompat.mGetOffersRev != null ? (int)SemiRandomResearchCompat.mGetOffersRev.Invoke(tracker, null) : 0);
                rec.completionRevision = SemiRandomResearchCompat.callGetCompletionRev != null ? SemiRandomResearchCompat.callGetCompletionRev(tracker) : (SemiRandomResearchCompat.mGetCompletionRev != null ? (int)SemiRandomResearchCompat.mGetCompletionRev.Invoke(tracker, null) : 0);

                rec.completedHistory.Clear();
                var histList = GetField(tracker, SemiRandomResearchCompat.gCompletedHistory, SemiRandomResearchCompat.fCompletedHistory);
                if (histList != null && SemiRandomResearchCompat.fHistProject != null && SemiRandomResearchCompat.fHistTick != null)
                {
                    for (int i = 0; i < histList.Count; i++)
                    {
                        var item = histList[i];
                        if (item == null) continue;
                        var proj = SemiRandomResearchCompat.gHistProject != null
                            ? SemiRandomResearchCompat.gHistProject(item)
                            : SemiRandomResearchCompat.fHistProject.GetValue(item) as ResearchProjectDef;
                        if (proj == null) continue;
                        int tick = SemiRandomResearchCompat.gHistTick != null
                            ? SemiRandomResearchCompat.gHistTick(item)
                            : (int)SemiRandomResearchCompat.fHistTick.GetValue(item);
                        rec.completedHistory.Add(new SrrHistoryEntryRecord
                        {
                            project = proj,
                            tick = tick
                        });
                    }
                }
            }

            if (snooze != null)
            {
                CopySetInto(GetField(snooze, SemiRandomResearchCompat.gSnoozedProjects, SemiRandomResearchCompat.fSnoozedProjects), ref rec.snoozedProjects);
            }

            if (rate != null)
            {
                rec.nextSampleTick = GetFloatField(rate, SemiRandomResearchCompat.gNextSampleTick, SemiRandomResearchCompat.fNextSampleTick, 0f);
                CopyListInto(GetField(rate, SemiRandomResearchCompat.gGlobalRateSamples, SemiRandomResearchCompat.fGlobalRateSamples), ref rec.globalRateSamples);
                CopySetInto(GetField(rate, SemiRandomResearchCompat.gPreviousProjectDefNames, SemiRandomResearchCompat.fPreviousProjectDefNames), ref rec.previousProjectDefNames);

                rec.projectRates.Clear();
                var pdDict = GetField(rate, SemiRandomResearchCompat.gProjectDataCache, SemiRandomResearchCompat.fProjectDataCache);
                if (pdDict != null && SemiRandomResearchCompat.fRateLastProgress != null && SemiRandomResearchCompat.fRateSamples != null)
                {
                    foreach (DictionaryEntry de in pdDict)
                    {
                        if (de.Key is string k && de.Value != null)
                        {
                            float lastProg = SemiRandomResearchCompat.gRateLastProgress != null
                                ? SemiRandomResearchCompat.gRateLastProgress(de.Value)
                                : (float)SemiRandomResearchCompat.fRateLastProgress.GetValue(de.Value);
                            var samples = SemiRandomResearchCompat.gRateSamples != null
                                ? SemiRandomResearchCompat.gRateSamples(de.Value)
                                : SemiRandomResearchCompat.fRateSamples.GetValue(de.Value) as List<float>;
                            rec.projectRates.Add(new SrrProjectRateRecord
                            {
                                defName = k,
                                lastSampleProgress = lastProg,
                                rateSamples = CloneList(samples)
                            });
                        }
                    }
                    if (rec.projectRates.Count > 1)
                        rec.projectRates.Sort((a, b) => string.CompareOrdinal(a.defName, b.defName));
                }

                rec.categoryRates.Clear();
                var catDict = GetField(rate, SemiRandomResearchCompat.gCategoryRateSamples, SemiRandomResearchCompat.fCategoryRateSamples);
                if (catDict != null)
                {
                    foreach (var kv in catDict)
                    {
                        rec.categoryRates.Add(new SrrCategoryRateRecord
                        {
                            key = kv.Key,
                            rateSamples = CloneList(kv.Value)
                        });
                    }
                    if (rec.categoryRates.Count > 1)
                        rec.categoryRates.Sort((a, b) => string.CompareOrdinal(a.key, b.key));
                }
            }
        }

        private static void ApplyToLive(SrrFactionRecord rec)
        {
            rec.EnsureNonNull();
            EnsureWorldComps(out var tracker, out var snooze, out var rate);
            if (tracker != null)
            {
                var offeredSrc = rec.lastOfferedProjects.Count > 0 ? rec.lastOfferedProjects : rec.currentAvailableProjects;
                var liveAvail = CopyListIntoField(tracker, SemiRandomResearchCompat.gCurrentAvailableProjects, SemiRandomResearchCompat.sCurrentAvailableProjects, SemiRandomResearchCompat.fCurrentAvailableProjects, rec.currentAvailableProjects, null);
                var liveOffered = CopyListIntoField(tracker, SemiRandomResearchCompat.gLastOfferedProjects, SemiRandomResearchCompat.sLastOfferedProjects, SemiRandomResearchCompat.fLastOfferedProjects, offeredSrc, liveAvail);
                CopyListIntoField(tracker, SemiRandomResearchCompat.gLastOfferedForRevision, SemiRandomResearchCompat.sLastOfferedForRevision, SemiRandomResearchCompat.fLastOfferedForRevision, offeredSrc, liveOffered);
                CopyDictIntoField(tracker, SemiRandomResearchCompat.gNotChosenProjects, SemiRandomResearchCompat.sNotChosenProjects, SemiRandomResearchCompat.fNotChosenProjects, rec.notChosenProjects);
                CopyDictIntoField(tracker, SemiRandomResearchCompat.gCurrentRerollState, SemiRandomResearchCompat.sCurrentRerollState, SemiRandomResearchCompat.fCurrentRerollState, rec.currentRerollState);
                CopyListIntoField(tracker, SemiRandomResearchCompat.gCurrentProjects, SemiRandomResearchCompat.sCurrentProjects, SemiRandomResearchCompat.fCurrentProjects, rec.currentProjects, null);
                CopySetIntoField(tracker, SemiRandomResearchCompat.gAdditionalAvailableProjects, SemiRandomResearchCompat.sAdditionalAvailableProjects, SemiRandomResearchCompat.fAdditionalAvailableProjects, rec.additionalAvailableProjects);
                CopyDictIntoField(tracker, SemiRandomResearchCompat.gSnoozeHeldSlots, SemiRandomResearchCompat.sSnoozeHeldSlots, SemiRandomResearchCompat.fSnoozeHeldSlots, rec.snoozeHeldSlots);
                SetField(tracker, SemiRandomResearchCompat.sResearchPaused, SemiRandomResearchCompat.fResearchPaused, rec.researchPaused);
                SetField(tracker, SemiRandomResearchCompat.sPausedTypeKey, SemiRandomResearchCompat.fPausedTypeKey, rec.pausedTypeKey);
                CopyDictIntoField(tracker, SemiRandomResearchCompat.gRerolled, SemiRandomResearchCompat.sRerolled, SemiRandomResearchCompat.fRerolled, rec.rerolled);
                CopyDictIntoField(tracker, SemiRandomResearchCompat.gLastPicked, SemiRandomResearchCompat.sLastPicked, SemiRandomResearchCompat.fLastPicked, rec.lastPicked);
                SetField(tracker, SemiRandomResearchCompat.sTickCounter, SemiRandomResearchCompat.fTickCounter, rec.tickCounter);
                SetField(tracker, SemiRandomResearchCompat.sAdditionalProjectsRefresh, SemiRandomResearchCompat.fAdditionalProjectsRefresh, rec.additionalProjectsRefresh);
                SetField(tracker, SemiRandomResearchCompat.sPendingWorldGenOffers, SemiRandomResearchCompat.fPendingWorldGenOffers, rec.pendingWorldGenOffers);
                SetField(tracker, SemiRandomResearchCompat.sResearchTabOpened, SemiRandomResearchCompat.fResearchTabOpened, rec.researchTabOpened);
                if (SemiRandomResearchCompat.callSetOffersRev != null) SemiRandomResearchCompat.callSetOffersRev(tracker, rec.offersRevision);
                else SemiRandomResearchCompat.mSetOffersRev?.Invoke(tracker, new object[] { rec.offersRevision });
                if (SemiRandomResearchCompat.callSetCompletionRev != null) SemiRandomResearchCompat.callSetCompletionRev(tracker, rec.completionRevision);
                else SemiRandomResearchCompat.mSetCompletionRev?.Invoke(tracker, new object[] { rec.completionRevision });

                // Invalidate per-faction derived caches on every faction swap
                GetField(tracker, SemiRandomResearchCompat.gProjectDefsCacheByType, SemiRandomResearchCompat.fProjectDefsCacheByType)?.Clear();
                GetField(tracker, SemiRandomResearchCompat.gCurrentProjectDefsCacheByType, SemiRandomResearchCompat.fCurrentProjectDefsCacheByType)?.Clear();
                GetField(tracker, SemiRandomResearchCompat.gCompletedTypes, SemiRandomResearchCompat.fCompletedTypes)?.Clear();
                GetField(tracker, SemiRandomResearchCompat.gLoggedMessages, SemiRandomResearchCompat.fLoggedMessages)?.Clear();
                SetField(tracker, SemiRandomResearchCompat.sActiveByTypeKeyStale, SemiRandomResearchCompat.fActiveByTypeKeyStale, true);

                var histList = GetField(tracker, SemiRandomResearchCompat.gCompletedHistory, SemiRandomResearchCompat.fCompletedHistory);
                if (histList != null &&
                    SemiRandomResearchCompat.historyEntryType != null &&
                    SemiRandomResearchCompat.fHistProject != null && SemiRandomResearchCompat.fHistTick != null)
                {
                    histList.Clear();
                    for (int i = 0; i < rec.completedHistory.Count; i++)
                    {
                        var e = rec.completedHistory[i];
                        if (e?.project == null) continue;
                        var inst = Activator.CreateInstance(SemiRandomResearchCompat.historyEntryType);
                        SetField(inst, SemiRandomResearchCompat.sHistProject, SemiRandomResearchCompat.fHistProject, e.project);
                        SetField(inst, SemiRandomResearchCompat.sHistTick, SemiRandomResearchCompat.fHistTick, e.tick);
                        histList.Add(inst);
                    }
                }
            }

            if (snooze != null)
            {
                CopySetIntoField(snooze, SemiRandomResearchCompat.gSnoozedProjects, SemiRandomResearchCompat.sSnoozedProjects, SemiRandomResearchCompat.fSnoozedProjects, rec.snoozedProjects);
                if (SemiRandomResearchCompat.fSnoozeVersion != null)
                {
                    int v = GetIntField(snooze, SemiRandomResearchCompat.gSnoozeVersion, SemiRandomResearchCompat.fSnoozeVersion, 0);
                    SetField(snooze, SemiRandomResearchCompat.sSnoozeVersion, SemiRandomResearchCompat.fSnoozeVersion, v + 1);
                }
                SetField(snooze, SemiRandomResearchCompat.sExcludedSnoozeVersion, SemiRandomResearchCompat.fExcludedSnoozeVersion, -1);
                SetField(snooze, SemiRandomResearchCompat.sExcludedCompletionRevision, SemiRandomResearchCompat.fExcludedCompletionRevision, -1);
            }

            if (rate != null)
            {
                SetField(rate, SemiRandomResearchCompat.sNextSampleTick, SemiRandomResearchCompat.fNextSampleTick, rec.nextSampleTick);
                CopyListIntoField(rate, SemiRandomResearchCompat.gGlobalRateSamples, SemiRandomResearchCompat.sGlobalRateSamples, SemiRandomResearchCompat.fGlobalRateSamples, rec.globalRateSamples, null);
                CopySetIntoField(rate, SemiRandomResearchCompat.gPreviousProjectDefNames, SemiRandomResearchCompat.sPreviousProjectDefNames, SemiRandomResearchCompat.fPreviousProjectDefNames, rec.previousProjectDefNames);

                var pdDict = GetField(rate, SemiRandomResearchCompat.gProjectDataCache, SemiRandomResearchCompat.fProjectDataCache);
                if (pdDict != null &&
                    SemiRandomResearchCompat.projectRateDataType != null &&
                    SemiRandomResearchCompat.fRateLastProgress != null && SemiRandomResearchCompat.fRateSamples != null)
                {
                    pdDict.Clear();
                    for (int i = 0; i < rec.projectRates.Count; i++)
                    {
                        var pr = rec.projectRates[i];
                        if (pr == null || string.IsNullOrEmpty(pr.defName)) continue;
                        var inst = Activator.CreateInstance(SemiRandomResearchCompat.projectRateDataType);
                        SetField(inst, SemiRandomResearchCompat.sRateLastProgress, SemiRandomResearchCompat.fRateLastProgress, pr.lastSampleProgress);
                        SetField(inst, SemiRandomResearchCompat.sRateSamples, SemiRandomResearchCompat.fRateSamples, CloneList(pr.rateSamples));
                        pdDict[pr.defName] = inst;
                    }
                }

                var catDict = GetField(rate, SemiRandomResearchCompat.gCategoryRateSamples, SemiRandomResearchCompat.fCategoryRateSamples);
                if (catDict != null)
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

        private static T GetField<T>(object target, Func<object, T> fast, FieldInfo fi) where T : class
            => fast != null ? fast(target) : (fi?.GetValue(target) as T);

        private static bool GetBoolField(object target, Func<object, bool> fast, FieldInfo fi, bool fallback)
            => fast != null ? fast(target) : (fi != null ? (bool)fi.GetValue(target) : fallback);

        private static int GetIntField(object target, Func<object, int> fast, FieldInfo fi, int fallback)
            => fast != null ? fast(target) : (fi != null ? (int)fi.GetValue(target) : fallback);

        private static float GetFloatField(object target, Func<object, float> fast, FieldInfo fi, float fallback)
            => fast != null ? fast(target) : (fi != null ? (float)fi.GetValue(target) : fallback);

        private static void SetField<T>(object target, Action<object, T> fast, FieldInfo fi, T val)
        {
            if (fast != null) fast(target, val);
            else fi?.SetValue(target, val);
        }

        private static void CopyListInto<T>(List<T> src, ref List<T> dst)
        {
            if (dst == null) dst = new List<T>();
            dst.Clear();
            if (src != null && src.Count > 0) dst.AddRange(src);
        }

        private static void CopySetInto<T>(HashSet<T> src, ref HashSet<T> dst)
        {
            if (dst == null) dst = new HashSet<T>();
            dst.Clear();
            if (src != null && src.Count > 0)
            {
                foreach (var x in src) dst.Add(x);
            }
        }

        private static void CopyDictInto<K, V>(Dictionary<K, V> src, ref Dictionary<K, V> dst)
        {
            if (dst == null) dst = new Dictionary<K, V>();
            dst.Clear();
            if (src != null && src.Count > 0)
            {
                foreach (var kv in src) dst[kv.Key] = kv.Value;
            }
        }

        private static List<T> CopyListIntoField<T>(object target, Func<object, List<T>> getter, Action<object, List<T>> setter, FieldInfo fi, List<T> src, List<T> avoidAlias)
        {
            if (fi == null) return null;
            var dst = GetField(target, getter, fi);
            if (dst == null || ReferenceEquals(dst, src) || (avoidAlias != null && ReferenceEquals(dst, avoidAlias)))
            {
                dst = new List<T>(src?.Count ?? 0);
                SetField(target, setter, fi, dst);
            }
            else
            {
                dst.Clear();
            }
            if (src != null && src.Count > 0) dst.AddRange(src);
            return dst;
        }

        private static void CopySetIntoField<T>(object target, Func<object, HashSet<T>> getter, Action<object, HashSet<T>> setter, FieldInfo fi, HashSet<T> src)
        {
            if (fi == null) return;
            var dst = GetField(target, getter, fi);
            if (dst == null || ReferenceEquals(dst, src))
            {
                dst = new HashSet<T>();
                SetField(target, setter, fi, dst);
            }
            else
            {
                dst.Clear();
            }
            if (src != null && src.Count > 0)
            {
                foreach (var x in src) dst.Add(x);
            }
        }

        private static void CopyDictIntoField<K, V>(object target, Func<object, Dictionary<K, V>> getter, Action<object, Dictionary<K, V>> setter, FieldInfo fi, Dictionary<K, V> src)
        {
            if (fi == null) return;
            var dst = GetField(target, getter, fi);
            if (dst == null || ReferenceEquals(dst, src))
            {
                dst = new Dictionary<K, V>(src?.Count ?? 0);
                SetField(target, setter, fi, dst);
            }
            else
            {
                dst.Clear();
            }
            if (src != null && src.Count > 0)
            {
                foreach (var kv in src) dst[kv.Key] = kv.Value;
            }
        }

        private static List<T> CloneList<T>(List<T> src) => src == null ? new List<T>() : new List<T>(src);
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
        internal static FieldInfo fThreatCaps, fUncappedEras, fRandomStyleEvents, fRequireMastery, fThreatCapEasing, fEasingThreatCount;
        internal static MethodInfo mIsEraUncapped, mGetThreatCap;
        internal static FieldInfo fMasteredEras, fPendingMasteryEras;
        internal static Func<HashSet<TechLevel>> gMasteredEras, gPendingMasteryEras;
        internal static Action<HashSet<TechLevel>> sMasteredEras, sPendingMasteryEras;
        internal static PropertyInfo pPetoIsActive;

        internal sealed class PetoSettingsSnapshot
        {
            public Dictionary<TechLevel, float> threatCaps = new Dictionary<TechLevel, float>();
            public Dictionary<TechLevel, bool> uncappedEras = new Dictionary<TechLevel, bool>();
            public bool randomStyleEvents;
            public bool requireMastery;
            public bool threatCapEasing;
            public int easingThreatCount = 3;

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
            fThreatCapEasing = AccessTools.Field(settingsType, "threatCapEasing");
            fEasingThreatCount = AccessTools.Field(settingsType, "easingThreatCount");
            mIsEraUncapped = AccessTools.Method(settingsType, "IsEraUncapped", new[] { typeof(TechLevel) });
            mGetThreatCap = AccessTools.Method(settingsType, "GetThreatCap", new[] { typeof(TechLevel) });

            fMasteredEras = AccessTools.Field(stateType, "masteredEras");
            fPendingMasteryEras = AccessTools.Field(stateType, "pendingMasteryEras");
            gMasteredEras = FastField.MakeStaticGetter<HashSet<TechLevel>>(fMasteredEras);
            sMasteredEras = FastField.MakeStaticSetter<HashSet<TechLevel>>(fMasteredEras);
            gPendingMasteryEras = FastField.MakeStaticGetter<HashSet<TechLevel>>(fPendingMasteryEras);
            sPendingMasteryEras = FastField.MakeStaticSetter<HashSet<TechLevel>>(fPendingMasteryEras);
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
                var dlgDraw = AccessTools.DeclaredMethod(dialogType, "DoWindowContents");
                if (dlgDraw != null)
                {
                    harmony.Patch(dlgDraw,
                        prefix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreDoSettings)),
                        finalizer: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(FinDoSettings)));
                    patched++;
                }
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
                postfix: new HarmonyMethod(typeof(PetoProgressionCompat), nameof(PreClearAllMapsAndWorld)));
            patched++;

            // 2. FactionContext hooks for per-faction State swap via MpLifecycleBridge
            if (MpLifecycleBridge.SubscribeFactionContextChanged(OnFactionContextChanged, LifecyclePriority.Normal, harmony))
                patched++;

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
            if (fThreatCapEasing != null) snap.threatCapEasing = (bool)fThreatCapEasing.GetValue(s);
            if (fEasingThreatCount != null) snap.easingThreatCount = (int)fEasingThreatCount.GetValue(s);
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
            fThreatCapEasing?.SetValue(s, snap.threatCapEasing);
            fEasingThreatCount?.SetValue(s, snap.easingThreatCount);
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
                snap.randomStyleEvents, snap.requireMastery, snap.threatCapEasing, snap.easingThreatCount);
        }

        private static void SyncPetoSettings(
            int[] capKeys, float[] capVals, int[] uncapKeys, bool[] uncapVals,
            bool randomStyleEvents, bool requireMastery, bool threatCapEasing, int easingThreatCount)
        {
            var comp = GameComponent_PetoMp.Instance;
            if (comp == null) return;

            var snap = new PetoSettingsSnapshot
            {
                randomStyleEvents = randomStyleEvents,
                requireMastery = requireMastery,
                threatCapEasing = threatCapEasing,
                easingThreatCount = easingThreatCount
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
            GameComponent_PetoMp.ClearCaches();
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

        private static void OnFactionContextChanged(Faction faction)
        {
            if (Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_PetoMp.Instance?.SwapToFaction(faction ?? Faction.OfPlayerSilentFail);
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
        private static Game cachedGame;
        private static GameComponent_PetoMp cachedInstance;

        public static GameComponent_PetoMp Instance
        {
            get
            {
                var g = Current.Game;
                if (g == null) return null;
                if (ReferenceEquals(g, cachedGame) && cachedInstance != null)
                    return cachedInstance;
                cachedGame = g;
                return cachedInstance = g.GetComponent<GameComponent_PetoMp>();
            }
        }

        internal static void ClearCaches()
        {
            cachedGame = null;
            cachedInstance = null;
        }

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
        private bool liveIsEmpty;
        [ThreadStatic] private static bool inSwap;

        public GameComponent_PetoMp(Game game)
        {
            cachedGame = game;
            cachedInstance = this;
        }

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
            liveIsEmpty = false;
            var f = Faction.OfPlayerSilentFail;
            if (f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f))
                SwapToFaction(f);
        }

        public override void StartedNewGame() { base.StartedNewGame(); cachedGame = Current.Game; cachedInstance = this; InitSession(rebuildStoryteller: true); }
        public override void LoadedGame() { base.LoadedGame(); cachedGame = Current.Game; cachedInstance = this; InitSession(rebuildStoryteller: true); }
        public override void FinalizeInit() { base.FinalizeInit(); cachedGame = Current.Game; cachedInstance = this; InitSession(rebuildStoryteller: true); }

        public override void ExposeData()
        {
            cachedGame = Current.Game;
            cachedInstance = this;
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
            Scribe_Values.Look(ref syncedSettings.threatCapEasing, "peto_threatCapEasing", false);
            Scribe_Values.Look(ref syncedSettings.easingThreatCount, "peto_easingThreatCount", 3);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                StripSpectatorRecords();
                activeFactionId = -1;
                liveIsEmpty = false;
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
            var m = PetoProgressionCompat.gMasteredEras != null
                ? PetoProgressionCompat.gMasteredEras()
                : PetoProgressionCompat.fMasteredEras?.GetValue(null) as HashSet<TechLevel>;
            rec.masteredEras.Clear();
            if (m != null)
            {
                foreach (var x in m) rec.masteredEras.Add(x);
            }
            var p = PetoProgressionCompat.gPendingMasteryEras != null
                ? PetoProgressionCompat.gPendingMasteryEras()
                : PetoProgressionCompat.fPendingMasteryEras?.GetValue(null) as HashSet<TechLevel>;
            rec.pendingMasteryEras.Clear();
            if (p != null)
            {
                foreach (var x in p) rec.pendingMasteryEras.Add(x);
            }
        }

        internal void ForceApplyToLive(PetoFactionRecord rec)
        {
            CopyStaticSet(PetoProgressionCompat.gMasteredEras, PetoProgressionCompat.sMasteredEras, PetoProgressionCompat.fMasteredEras, rec?.masteredEras);
            CopyStaticSet(PetoProgressionCompat.gPendingMasteryEras, PetoProgressionCompat.sPendingMasteryEras, PetoProgressionCompat.fPendingMasteryEras, rec?.pendingMasteryEras);
        }

        private static void CopyStaticSet(Func<HashSet<TechLevel>> getter, Action<HashSet<TechLevel>> setter, FieldInfo fi, HashSet<TechLevel> src)
        {
            if (fi == null) return;
            var dst = getter != null ? getter() : fi.GetValue(null) as HashSet<TechLevel>;
            if (dst == null || ReferenceEquals(dst, src))
            {
                dst = new HashSet<TechLevel>();
                if (setter != null) setter(dst); else fi.SetValue(null, dst);
            }
            else
            {
                dst.Clear();
            }
            if (src != null)
            {
                foreach (var x in src) dst.Add(x);
            }
        }

        private static bool IsLivePetoEmpty()
        {
            var m = PetoProgressionCompat.gMasteredEras != null
                ? PetoProgressionCompat.gMasteredEras()
                : PetoProgressionCompat.fMasteredEras?.GetValue(null) as HashSet<TechLevel>;
            if (m != null && m.Count > 0) return false;
            var p = PetoProgressionCompat.gPendingMasteryEras != null
                ? PetoProgressionCompat.gPendingMasteryEras()
                : PetoProgressionCompat.fPendingMasteryEras?.GetValue(null) as HashSet<TechLevel>;
            if (p != null && p.Count > 0) return false;
            return true;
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

            var spec = TribalsEraStore.Spectator();
            bool targetIsReal = target != null && target.IsPlayer && !TribalsEraStore.IsSpectator(target, spec);
            if (targetIsReal)
            {
                if (activeFactionId == target.loadID)
                    return;
            }
            else if (activeFactionId == -1 && liveIsEmpty && IsLivePetoEmpty())
            {
                return;
            }

            inSwap = true;
            try
            {
                if (activeFactionId >= 0 && !TribalsEraStore.IsSpectatorId(activeFactionId, spec))
                    FlushActiveIfReal();

                if (!targetIsReal)
                {
                    activeFactionId = -1;
                    liveIsEmpty = true;
                    ForceApplyToLive(null);
                    return;
                }

                activeFactionId = target.loadID;
                liveIsEmpty = false;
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
