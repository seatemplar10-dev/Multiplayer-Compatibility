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
using UnityEngine;
using Verse;
using Verse.Profile;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>
    /// BetterResearchMenu / Node Research (ferny.noderesearch) full multifaction &amp; MP determinism compat (BRM-1..BRM-4).
    /// Supersedes BetterResearchMenuCust1 (removed from FullCust1.cs).
    /// </summary>
    [MpCompatFor("ferny.noderesearch")]
    public class BetterResearchMenuCompat
    {
        private const string LogPrefix = "[MPCompat - BetterResearchMenu] ";

        internal static bool Active;

        // Reflected types & members
        private static Type modType;
        private static Type settingsType;
        private static Type stateType;
        private static Type queueType;
        private static Type queueGroupsType;
        private static Type queueTickerType;
        private static Type mainTabType;
        private static Type emergenceExtType;
        private static Type windowTechAdvanceType;
        private static Type defsOfType;
        private static Type vfetCompatType;
        private static Type startupType;
        private static Type advancementEnumType;

        private static FieldInfo modSettingsField;
        private static MethodInfo updateEmergenceNodesMethod;
        private static MethodInfo godModeRevealGetter;

        // Settings fields
        private static FieldInfo fRestrictToTech, fEnableTechAdv, fDisableVfetAdv, fEnableEmergence;
        private static FieldInfo fAdvancementTiedTo, fEraCompletionPct;
        private static FieldInfo fEmNeolithic, fEmMedieval, fEmIndustrial, fEmSpacer, fEmUltra, fEmArchotech;
        private static FieldInfo fCollapseOnCompletion, fAutoOpenMenuOnFinish;

        // State fields
        private static FieldInfo fResearchQueue, fQueueGroupRoots, fQueueGroupOf, fQueueGroupsCollapsed, fQueueActive, fSnoozedNodes;
        private static FieldInfo fInitialized, fCurrentSavedTechLevel;
        private static MethodInfo mEnsureDefaultAnchors;

        // QueueTicker & ResearchQueueGroups fields/methods
        private static FieldInfo fStartNextPending, fSyncCounter, fLastSyncTime;
        private static MethodInfo mQueueSync, mQueueStartNext, mQueuePrune, mQueueRemove, mQueueAdd, mQueueInsertFront, mQueueCanQueue, mQueueContains;
        private static MethodInfo mGroupAdd, mGroupRemove;
        private static FieldInfo fActiveProjectsCacheDirty;

        // Emergence / UI members
        private static FieldInfo fEmergenceTargetLevel;
        private static FieldInfo fSoundAdvancement;
        private static MethodInfo mGrantCornerstonePoint;
        private static PropertyInfo pLeftBarVisible, pTopBarHeight, pBottomBarHeight;
        private static MethodInfo mGetAdvancementProgress, mForceEra, mRequestFastForward, mFastForwardPhysics;
        private static FieldInfo fCurrentEra;

        // MP reflection
        private static PropertyInfo mpRealPlayerProp;
        private static PropertyInfo mpWorldCompProp;
        private static FieldInfo mpSpectatorField;

        internal sealed class BrmSettingsSnapshot
        {
            public bool restrictResearchToTechLevel = true;
            public bool enableTechAdvancement = true;
            public bool disableVFETribalsAdvancement = true;
            public bool enableEmergence = true;
            public int advancementTiedTo;
            public float eraCompletionPercentage = 1f;
            public float emergenceCostNeolithic = 500f;
            public float emergenceCostMedieval = 5000f;
            public float emergenceCostIndustrial = 10000f;
            public float emergenceCostSpacer = 20000f;
            public float emergenceCostUltra = 40000f;
            public float emergenceCostArchotech = 100000f;
        }

        private static BrmSettingsSnapshot localSettingsBackup;
        private static bool sessionSettingsApplied;
        [ThreadStatic] private static bool inSettingsWindow;
        [ThreadStatic] private static BrmSettingsSnapshot preDrawLocalSnapshot;
        [ThreadStatic] private static bool inTick;
        [ThreadStatic] private static bool inBrmSwap;
        [ThreadStatic] private static bool suppressStateExposeWrite;
        private static FactionDef exposeSavedDef;
        private static TechLevel exposeSavedLevel;

        public BetterResearchMenuCompat(ModContentPack mod)
        {
            modType = AccessTools.TypeByName("BetterResearchMenu.BetterResearchMenuMod");
            settingsType = AccessTools.TypeByName("BetterResearchMenu.BetterResearchMenuSettings");
            stateType = AccessTools.TypeByName("BetterResearchMenu.State");
            queueType = AccessTools.TypeByName("BetterResearchMenu.ResearchQueue");
            queueGroupsType = AccessTools.TypeByName("BetterResearchMenu.ResearchQueueGroups");
            queueTickerType = AccessTools.TypeByName("BetterResearchMenu.QueueTicker");
            mainTabType = AccessTools.TypeByName("BetterResearchMenu.MainTabWindow_BetterResearch");
            emergenceExtType = AccessTools.TypeByName("BetterResearchMenu.EmergenceExtension");
            windowTechAdvanceType = AccessTools.TypeByName("BetterResearchMenu.Window_TechAdvance");
            defsOfType = AccessTools.TypeByName("BetterResearchMenu.DefsOf");
            vfetCompatType = AccessTools.TypeByName("BetterResearchMenu.VFETribalsCompat");
            startupType = AccessTools.TypeByName("BetterResearchMenu.Startup");
            advancementEnumType = AccessTools.TypeByName("BetterResearchMenu.AdvancementType");

            if (modType == null || settingsType == null || stateType == null || queueType == null || queueGroupsType == null || queueTickerType == null || mainTabType == null)
            {
                Log.Error(LogPrefix + "core BetterResearchMenu types not found, compat inactive");
                return;
            }

            modSettingsField = AccessTools.Field(modType, "settings");
            updateEmergenceNodesMethod = startupType == null ? null : AccessTools.Method(startupType, "UpdateEmergenceNodes");
            godModeRevealGetter = AccessTools.PropertyGetter(mainTabType, "GodModeReveal");

            fRestrictToTech = AccessTools.Field(settingsType, "restrictResearchToTechLevel");
            fEnableTechAdv = AccessTools.Field(settingsType, "enableTechAdvancement");
            fDisableVfetAdv = AccessTools.Field(settingsType, "disableVFETribalsAdvancement");
            fEnableEmergence = AccessTools.Field(settingsType, "enableEmergence");
            fAdvancementTiedTo = AccessTools.Field(settingsType, "advancementTiedTo");
            fEraCompletionPct = AccessTools.Field(settingsType, "eraCompletionPercentage");
            fEmNeolithic = AccessTools.Field(settingsType, "emergenceCostNeolithic");
            fEmMedieval = AccessTools.Field(settingsType, "emergenceCostMedieval");
            fEmIndustrial = AccessTools.Field(settingsType, "emergenceCostIndustrial");
            fEmSpacer = AccessTools.Field(settingsType, "emergenceCostSpacer");
            fEmUltra = AccessTools.Field(settingsType, "emergenceCostUltra");
            fEmArchotech = AccessTools.Field(settingsType, "emergenceCostArchotech");
            fCollapseOnCompletion = AccessTools.Field(settingsType, "collapseOnCompletion");
            fAutoOpenMenuOnFinish = AccessTools.Field(settingsType, "autoOpenMenuOnFinish");

            fResearchQueue = AccessTools.Field(stateType, "researchQueue");
            fQueueGroupRoots = AccessTools.Field(stateType, "queueGroupRoots");
            fQueueGroupOf = AccessTools.Field(stateType, "queueGroupOf");
            fQueueGroupsCollapsed = AccessTools.Field(stateType, "queueGroupsCollapsed");
            fQueueActive = AccessTools.Field(stateType, "queueActive");
            fSnoozedNodes = AccessTools.Field(stateType, "snoozedNodes");
            fInitialized = AccessTools.Field(stateType, "initialized");
            fCurrentSavedTechLevel = AccessTools.Field(stateType, "currentSavedTechLevel");
            mEnsureDefaultAnchors = AccessTools.Method(stateType, "EnsureDefaultAnchors");

            fStartNextPending = AccessTools.Field(queueTickerType, "startNextPending");
            fSyncCounter = AccessTools.Field(queueTickerType, "syncCounter");
            fLastSyncTime = AccessTools.Field(queueGroupsType, "lastSyncTime");
            mQueueSync = AccessTools.Method(queueGroupsType, "Sync");
            mQueueStartNext = AccessTools.Method(queueType, "StartNext");
            mQueuePrune = AccessTools.Method(queueType, "Prune");
            mQueueRemove = AccessTools.Method(queueType, "Remove", new[] { typeof(ResearchProjectDef) });
            mQueueAdd = AccessTools.Method(queueType, "Add", new[] { typeof(ResearchProjectDef) });
            mQueueInsertFront = AccessTools.Method(queueType, "InsertFront", new[] { typeof(ResearchProjectDef) });
            mQueueCanQueue = AccessTools.Method(queueType, "CanQueue");
            mQueueContains = AccessTools.Method(queueType, "Contains", new[] { typeof(ResearchProjectDef) });
            mGroupAdd = AccessTools.Method(queueGroupsType, "AddGroup", new[] { typeof(ResearchProjectDef) });
            mGroupRemove = AccessTools.Method(queueGroupsType, "RemoveGroup", new[] { typeof(string) });
            fActiveProjectsCacheDirty = AccessTools.Field(mainTabType, "activeProjectsCacheDirty");

            fEmergenceTargetLevel = emergenceExtType == null ? null : AccessTools.Field(emergenceExtType, "targetLevel");
            fSoundAdvancement = defsOfType == null ? null : AccessTools.Field(defsOfType, "BRM_Advancement");
            mGrantCornerstonePoint = vfetCompatType == null ? null : AccessTools.Method(vfetCompatType, "GrantCornerstonePoint");
            pLeftBarVisible = AccessTools.Property(mainTabType, "LeftBarVisible");
            pTopBarHeight = AccessTools.Property(mainTabType, "TopBarHeight");
            pBottomBarHeight = AccessTools.Property(mainTabType, "BottomBarHeight");
            mGetAdvancementProgress = AccessTools.Method(mainTabType, "GetAdvancementProgress");
            mForceEra = AccessTools.Method(mainTabType, "ForceEra");
            mRequestFastForward = AccessTools.Method(mainTabType, "RequestFastForward");
            mFastForwardPhysics = AccessTools.Method(mainTabType, "FastForwardPhysics");
            fCurrentEra = AccessTools.Field(mainTabType, "currentEra");

            var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            mpRealPlayerProp = mpType == null ? null : AccessTools.Property(mpType, "RealPlayerFaction");
            mpWorldCompProp = mpType == null ? null : AccessTools.Property(mpType, "WorldComp");
            mpSpectatorField = AccessTools.Field("Multiplayer.Client.MultiplayerWorldComp:spectatorFaction");

            var h = MpCompat.harmony;

            // Register SyncMethods (non-debug so all players including non-dev clients can use Emergence & Queue UI!).
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncBrmSettings));
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncAdvanceEra));
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncStartEmergence)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncResearchNow)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncToggleQueue)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncQueueRemove)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncQueueAdd)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncQueueInsertFront)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncGroupAdd)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncGroupRemove));
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncSnoozeProject)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncSetSnoozed));
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncReorderQueue));
            MP.RegisterSyncMethod(typeof(BetterResearchMenuCompat), nameof(SyncStopCurrent)).CancelIfAnyArgNull();

            // 0) MPC-2: Ensure dynamically generated BRM_Emergence_* defs get deterministic shortHashes + defsByShortHash rebuild.
            var genEmergence = startupType == null ? null : AccessTools.DeclaredMethod(startupType, "GenerateEmergenceDefs");
            if (genEmergence != null)
                h.Patch(genEmergence, postfix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(EnsureEmergenceShortHashes)));
            LongEventHandler.ExecuteWhenFinished(EnsureEmergenceShortHashes);

            // 1) BRM-3: Host-sync BetterResearchMenuSettings + disable GodModeReveal in CanStartNow_Patch.
            var doSettings = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents");
            if (doSettings != null)
                h.Patch(doSettings,
                    prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreDoSettingsWindow)),
                    finalizer: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(FinalizerDoSettingsWindow)));

            var writeSettings = AccessTools.DeclaredMethod(modType, "WriteSettings");
            if (writeSettings != null)
                h.Patch(writeSettings, postfix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PostWriteSettings)));

            var canStartPatch = AccessTools.Method("BetterResearchMenu.ResearchProjectDef_CanStartNow_Patch:Postfix");
            if (canStartPatch != null)
                h.Patch(canStartPatch, transpiler: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(TranspileCanStartNow)));

            // 2) BRM-1: Wrap UI Verse.Rand calls in MainTabWindow_BetterResearch.
            var randPre = new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreUiRand)) { priority = Priority.First };
            var randFin = new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(FinalizerUiRand)) { priority = Priority.Last };
            foreach (var name in new[] { "InitPhysics", "SeedHierarchicalPositions", "PhysicsTick" })
            {
                var m = AccessTools.DeclaredMethod(mainTabType, name);
                if (m != null) h.Patch(m, prefix: randPre, finalizer: randFin);
            }

            // 3) BRM-2: Unify era advancement + prevent State.ExposeData def.techLevel stomp + per-faction FinalizeInit.
            var finishPost = AccessTools.Method("BetterResearchMenu.ResearchManager_FinishProject_Patch:Postfix");
            if (finishPost != null)
                h.Patch(finishPost, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreFinishProjectPostfix)));

            var drawAdv = AccessTools.DeclaredMethod(mainTabType, "DrawAdvanceButton");
            if (drawAdv != null)
                h.Patch(drawAdv, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreDrawAdvanceButton)));

            var stateExpose = AccessTools.DeclaredMethod(stateType, "ExposeData");
            if (stateExpose != null)
                h.Patch(stateExpose,
                    prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreStateExposeData)),
                    finalizer: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(FinalizerStateExposeData)));

            var gameFinPost = AccessTools.Method("BetterResearchMenu.Game_FinalizeInit_Patch:Postfix");
            if (gameFinPost != null)
                h.Patch(gameFinPost, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreGameFinalizeInitPostfix)));

            var setProjPost = AccessTools.Method("BetterResearchMenu.ResearchManager_SetCurrentProject_Patch:Postfix");
            if (setProjPost != null)
                h.Patch(setProjPost, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreSetCurrentProjectTip)));

            // 4) BRM-4 & Agent B: Per-faction queue store + QueueTicker + ResearchQueueGroups.Sync + synced UI actions.
            MpLifecycleBridge.SubscribeFactionContextChanged(OnFactionContextChanged, LifecyclePriority.Normal, h);

            var tickerTick = AccessTools.DeclaredMethod(queueTickerType, "GameComponentTick");
            if (tickerTick != null)
                h.Patch(tickerTick, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueTickerTick)));

            if (mQueueSync != null)
                h.Patch(mQueueSync, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueGroupsSync)));

            var isDisc = AccessTools.DeclaredMethod(queueGroupsType, "IsDiscovered");
            if (isDisc != null)
                h.Patch(isDisc, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueGroupsIsDiscovered)));

            var qProjects = AccessTools.DeclaredMethod(queueType, "Projects");
            if (qProjects != null)
                h.Patch(qProjects, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueProjects)));

            var startEmergence = AccessTools.DeclaredMethod(mainTabType, "StartEmergenceProject");
            if (startEmergence != null)
                h.Patch(startEmergence, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreStartEmergenceProject)));

            var tryResearchNow = AccessTools.DeclaredMethod(mainTabType, "TryResearchNow");
            if (tryResearchNow != null)
                h.Patch(tryResearchNow, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreTryResearchNow)));

            var toggleQueue = AccessTools.DeclaredMethod(mainTabType, "ToggleQueueEntry");
            if (toggleQueue != null)
                h.Patch(toggleQueue, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreToggleQueueEntry)));

            var snoozeProj = AccessTools.DeclaredMethod(mainTabType, "SnoozeProject");
            if (snoozeProj != null)
                h.Patch(snoozeProj, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreSnoozeProject)));

            // MPC-2: Sync the 4 direct State.snoozedNodes UI mutations (CollapseNode, WindowUpdate, DoWindowContents, RevealAllNodes).
            var snoozeTranspiler = new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(TranspileSnoozedNodes));
            foreach (var snoozeMethodName in new[] { "CollapseNode", "WindowUpdate", "DoWindowContents", "RevealAllNodes" })
            {
                var sm = AccessTools.DeclaredMethod(mainTabType, snoozeMethodName);
                if (sm != null)
                    h.Patch(sm, transpiler: snoozeTranspiler);
                else
                    Log.Warning(LogPrefix + $"snoozedNodes UI target MainTabWindow_BetterResearch.{snoozeMethodName} not found");
            }

            var moveQueueRow = AccessTools.DeclaredMethod(mainTabType, "MoveQueueRow");
            if (moveQueueRow != null)
                h.Patch(moveQueueRow,
                    prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreMoveQueueRow)),
                    postfix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PostMoveQueueRow)));

            var stopCurrent = AccessTools.DeclaredMethod(mainTabType, "StopCurrentProject", new[] { typeof(ResearchProjectDef) });
            if (stopCurrent != null)
                h.Patch(stopCurrent, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreStopCurrentProject)));

            if (mQueueStartNext != null)
                h.Patch(mQueueStartNext, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueStartNextUi)));
            if (mQueuePrune != null)
                h.Patch(mQueuePrune, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueuePruneUi)));

            if (mQueueRemove != null)
                h.Patch(mQueueRemove, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueRemoveUi)));
            if (mQueueAdd != null)
                h.Patch(mQueueAdd, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueAddUi)));
            if (mQueueInsertFront != null)
                h.Patch(mQueueInsertFront, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreQueueInsertFrontUi)));
            if (mGroupAdd != null)
                h.Patch(mGroupAdd, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreGroupAddUi)));
            if (mGroupRemove != null)
                h.Patch(mGroupRemove, prefix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PreGroupRemoveUi)));

            // 5) Clear statics & restore local settings on ClearAllMapsAndWorld.
            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, postfix: new HarmonyMethod(typeof(BetterResearchMenuCompat), nameof(PostClearAllMapsAndWorld)));

            Active = true;
            Log.Message(LogPrefix + "Full multifaction & determinism compat installed (settings sync, UI Rand isolation, unified era advance, per-faction queue, non-debug Emergence).");
        }

        // ---- MPC-2: Deterministic shortHash assignment for runtime-generated BRM_Emergence_* defs ----

        private static void EnsureEmergenceShortHashes()
        {
            var all = DefDatabase<ResearchProjectDef>.AllDefsListForReading;
            if (all == null || all.Count == 0) return;

            List<ResearchProjectDef> zeroDefs = null;
            for (int i = 0; i < all.Count; i++)
            {
                var def = all[i];
                if (def != null && def.shortHash == 0)
                {
                    zeroDefs ??= new List<ResearchProjectDef>();
                    zeroDefs.Add(def);
                }
            }
            if (zeroDefs == null || zeroDefs.Count == 0) return;

            zeroDefs.Sort((a, b) => string.CompareOrdinal(a.defName, b.defName));

            var takenField = AccessTools.Field(typeof(ShortHashGiver), "takenHashesPerDeftype");
            var giveMethod = AccessTools.Method(typeof(ShortHashGiver), "GiveShortHash", new[] { typeof(Def), typeof(Type), typeof(HashSet<ushort>) });
            var initDict = AccessTools.Method(typeof(DefDatabase<ResearchProjectDef>), "InitializeShortHashDictionary");
            if (takenField == null || giveMethod == null || initDict == null)
            {
                Log.Warning(LogPrefix + "ShortHashGiver or DefDatabase<ResearchProjectDef>.InitializeShortHashDictionary not found; Emergence shortHash fix skipped.");
                return;
            }

            var takenPerType = takenField.GetValue(null) as Dictionary<Type, HashSet<ushort>>;
            if (takenPerType == null)
            {
                takenPerType = new Dictionary<Type, HashSet<ushort>>();
                takenField.SetValue(null, takenPerType);
            }
            if (!takenPerType.TryGetValue(typeof(ResearchProjectDef), out var takenHashes) || takenHashes == null)
            {
                takenHashes = new HashSet<ushort>();
                takenPerType[typeof(ResearchProjectDef)] = takenHashes;
            }
            for (int i = 0; i < all.Count; i++)
            {
                var def = all[i];
                if (def != null && def.shortHash != 0)
                    takenHashes.Add(def.shortHash);
            }

            for (int i = 0; i < zeroDefs.Count; i++)
                giveMethod.Invoke(null, new object[] { zeroDefs[i], typeof(ResearchProjectDef), takenHashes });

            initDict.Invoke(null, null);
            Log.Message(LogPrefix + $"Assigned deterministic shortHashes to {zeroDefs.Count} zero-hash ResearchProjectDef(s) (BRM Emergence) and rebuilt defsByShortHash.");
        }

        // ---- Faction helpers ----

        internal static bool IsSpectator(Faction f)
        {
            if (f == null) return false;
            Faction spec = TribalsEraStore.HooksInstalled ? TribalsEraStore.Spectator?.Invoke() : null;
            if (spec == null && mpWorldCompProp != null && mpSpectatorField != null)
            {
                try
                {
                    var wc = mpWorldCompProp.GetValue(null);
                    spec = wc != null ? mpSpectatorField.GetValue(wc) as Faction : null;
                }
                catch { }
            }
            if (spec != null) return f.loadID == spec.loadID;
            return MP.IsInMultiplayer && f.IsPlayer && f.Hidden && f.Name == "Spectator";
        }

        internal static bool IsSpectatorId(int factionId)
        {
            if (!MP.IsInMultiplayer || Find.World == null || Find.World.factionManager == null)
                return false;
            Faction spec = TribalsEraStore.HooksInstalled ? TribalsEraStore.Spectator?.Invoke() : null;
            if (spec == null && mpWorldCompProp != null && mpSpectatorField != null)
            {
                try
                {
                    var wc = mpWorldCompProp.GetValue(null);
                    spec = wc != null ? mpSpectatorField.GetValue(wc) as Faction : null;
                }
                catch { }
            }
            if (spec != null) return factionId == spec.loadID;
            var all = Find.World.factionManager.AllFactionsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f != null && f.loadID == factionId)
                    return f.IsPlayer && f.Hidden && f.Name == "Spectator";
            }
            return false;
        }

        internal static bool IsLocalRealPlayer()
        {
            if (!MP.IsInMultiplayer) return true;
            var cur = Faction.OfPlayerSilentFail;
            if (cur == null || IsSpectator(cur)) return false;
            try
            {
                var real = mpRealPlayerProp?.GetValue(null) as Faction;
                return real == null || real.loadID == cur.loadID;
            }
            catch { return true; }
        }

        internal static List<Faction> GetRealPlayerFactionsSorted()
        {
            var res = new List<Faction>();
            var all = Find.World?.factionManager?.AllFactionsListForReading;
            if (all == null) return res;
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f != null && f.IsPlayer && !IsSpectator(f))
                    res.Add(f);
            }
            res.Sort((a, b) => a.loadID.CompareTo(b.loadID));
            return res;
        }

        // ---- BRM-3: Host-synced Settings + GodModeReveal ----

        internal static BrmSettingsSnapshot CaptureLiveSettings()
        {
            var snap = new BrmSettingsSnapshot();
            var s = modSettingsField?.GetValue(null);
            if (s == null) return snap;
            if (fRestrictToTech != null) snap.restrictResearchToTechLevel = (bool)fRestrictToTech.GetValue(s);
            if (fEnableTechAdv != null) snap.enableTechAdvancement = (bool)fEnableTechAdv.GetValue(s);
            if (fDisableVfetAdv != null) snap.disableVFETribalsAdvancement = (bool)fDisableVfetAdv.GetValue(s);
            if (fEnableEmergence != null) snap.enableEmergence = (bool)fEnableEmergence.GetValue(s);
            if (fAdvancementTiedTo != null) snap.advancementTiedTo = Convert.ToInt32(fAdvancementTiedTo.GetValue(s));
            if (fEraCompletionPct != null) snap.eraCompletionPercentage = (float)fEraCompletionPct.GetValue(s);
            if (fEmNeolithic != null) snap.emergenceCostNeolithic = (float)fEmNeolithic.GetValue(s);
            if (fEmMedieval != null) snap.emergenceCostMedieval = (float)fEmMedieval.GetValue(s);
            if (fEmIndustrial != null) snap.emergenceCostIndustrial = (float)fEmIndustrial.GetValue(s);
            if (fEmSpacer != null) snap.emergenceCostSpacer = (float)fEmSpacer.GetValue(s);
            if (fEmUltra != null) snap.emergenceCostUltra = (float)fEmUltra.GetValue(s);
            if (fEmArchotech != null) snap.emergenceCostArchotech = (float)fEmArchotech.GetValue(s);
            return snap;
        }

        internal static void ApplySettingsSnapshot(BrmSettingsSnapshot snap, bool isSessionApply, bool rebuildCaches = true)
        {
            if (snap == null || !Active) return;
            var s = modSettingsField?.GetValue(null);
            if (s == null) return;

            if (isSessionApply && localSettingsBackup == null)
                localSettingsBackup = CaptureLiveSettings();

            if (fRestrictToTech != null) fRestrictToTech.SetValue(s, snap.restrictResearchToTechLevel);
            if (fEnableTechAdv != null) fEnableTechAdv.SetValue(s, snap.enableTechAdvancement);
            if (fDisableVfetAdv != null) fDisableVfetAdv.SetValue(s, snap.disableVFETribalsAdvancement);
            if (fEnableEmergence != null) fEnableEmergence.SetValue(s, snap.enableEmergence);
            if (fAdvancementTiedTo != null && advancementEnumType != null)
                fAdvancementTiedTo.SetValue(s, Enum.ToObject(advancementEnumType, snap.advancementTiedTo));
            if (fEraCompletionPct != null) fEraCompletionPct.SetValue(s, snap.eraCompletionPercentage);
            if (fEmNeolithic != null) fEmNeolithic.SetValue(s, snap.emergenceCostNeolithic);
            if (fEmMedieval != null) fEmMedieval.SetValue(s, snap.emergenceCostMedieval);
            if (fEmIndustrial != null) fEmIndustrial.SetValue(s, snap.emergenceCostIndustrial);
            if (fEmSpacer != null) fEmSpacer.SetValue(s, snap.emergenceCostSpacer);
            if (fEmUltra != null) fEmUltra.SetValue(s, snap.emergenceCostUltra);
            if (fEmArchotech != null) fEmArchotech.SetValue(s, snap.emergenceCostArchotech);

            if (isSessionApply) sessionSettingsApplied = true;

            if (rebuildCaches)
            {
                try { updateEmergenceNodesMethod?.Invoke(null, null); }
                catch (Exception e) { Log.Warning(LogPrefix + "UpdateEmergenceNodes failed: " + e.Message); }
            }
        }

        private static bool SettingsEqual(BrmSettingsSnapshot a, BrmSettingsSnapshot b)
        {
            if (a == null || b == null) return false;
            return a.restrictResearchToTechLevel == b.restrictResearchToTechLevel
                && a.enableTechAdvancement == b.enableTechAdvancement
                && a.disableVFETribalsAdvancement == b.disableVFETribalsAdvancement
                && a.enableEmergence == b.enableEmergence
                && a.advancementTiedTo == b.advancementTiedTo
                && Mathf.Approximately(a.eraCompletionPercentage, b.eraCompletionPercentage)
                && Mathf.Approximately(a.emergenceCostNeolithic, b.emergenceCostNeolithic)
                && Mathf.Approximately(a.emergenceCostMedieval, b.emergenceCostMedieval)
                && Mathf.Approximately(a.emergenceCostIndustrial, b.emergenceCostIndustrial)
                && Mathf.Approximately(a.emergenceCostSpacer, b.emergenceCostSpacer)
                && Mathf.Approximately(a.emergenceCostUltra, b.emergenceCostUltra)
                && Mathf.Approximately(a.emergenceCostArchotech, b.emergenceCostArchotech);
        }

        private static void RestoreLocalSettings()
        {
            if (!sessionSettingsApplied || localSettingsBackup == null) return;
            var backup = localSettingsBackup;
            sessionSettingsApplied = false;
            localSettingsBackup = null;
            ApplySettingsSnapshot(backup, isSessionApply: false);
        }

        private static void PreDoSettingsWindow()
        {
            if (!MP.IsInMultiplayer || !sessionSettingsApplied || localSettingsBackup == null || inSettingsWindow) return;
            inSettingsWindow = true;
            preDrawLocalSnapshot = localSettingsBackup;
            ApplySettingsSnapshot(localSettingsBackup, isSessionApply: false, rebuildCaches: false);
        }

        private static Exception FinalizerDoSettingsWindow(Exception __exception)
        {
            if (inSettingsWindow)
            {
                inSettingsWindow = false;
                var afterLocal = CaptureLiveSettings();
                bool localChanged = preDrawLocalSnapshot == null || !SettingsEqual(preDrawLocalSnapshot, afterLocal);
                preDrawLocalSnapshot = null;
                localSettingsBackup = afterLocal;
                var comp = GameComponent_BrmMultiplayer.Instance;
                if (MP.IsInMultiplayer && comp != null && comp.settingsCaptured)
                    ApplySettingsSnapshot(comp.ToSettingsSnapshot(), isSessionApply: true, rebuildCaches: localChanged);
            }
            return __exception;
        }

        private static void PostWriteSettings()
        {
            if (!Active || Current.Game == null) return;
            var comp = GameComponent_BrmMultiplayer.Instance;
            if (comp == null) return;

            if (!MP.IsInMultiplayer)
            {
                comp.CaptureLocalSettings();
                return;
            }
            if (!MP.InInterface) return;

            var localSnap = localSettingsBackup ?? CaptureLiveSettings();
            if (comp.settingsCaptured && SettingsEqual(localSnap, comp.ToSettingsSnapshot()))
                return;

            var flags = new[]
            {
                localSnap.restrictResearchToTechLevel,
                localSnap.enableTechAdvancement,
                localSnap.disableVFETribalsAdvancement,
                localSnap.enableEmergence
            };
            var floats = new[]
            {
                localSnap.eraCompletionPercentage,
                localSnap.emergenceCostNeolithic,
                localSnap.emergenceCostMedieval,
                localSnap.emergenceCostIndustrial,
                localSnap.emergenceCostSpacer,
                localSnap.emergenceCostUltra,
                localSnap.emergenceCostArchotech
            };
            SyncBrmSettings(flags, localSnap.advancementTiedTo, floats);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncBrmSettings(bool[] flags, int advancementType, float[] floats)
        {
            var comp = GameComponent_BrmMultiplayer.Instance;
            if (comp == null || flags == null || flags.Length < 4 || floats == null || floats.Length < 7) return;
            var snap = new BrmSettingsSnapshot
            {
                restrictResearchToTechLevel = flags[0],
                enableTechAdvancement = flags[1],
                disableVFETribalsAdvancement = flags[2],
                enableEmergence = flags[3],
                advancementTiedTo = advancementType,
                eraCompletionPercentage = floats[0],
                emergenceCostNeolithic = floats[1],
                emergenceCostMedieval = floats[2],
                emergenceCostIndustrial = floats[3],
                emergenceCostSpacer = floats[4],
                emergenceCostUltra = floats[5],
                emergenceCostArchotech = floats[6],
            };
            comp.ApplySyncedSettings(snap);
        }

        public static bool EffectiveGodModeReveal()
        {
            if (MP.IsInMultiplayer) return false;
            return godModeRevealGetter != null && (bool)godModeRevealGetter.Invoke(null, null);
        }

        private static IEnumerable<CodeInstruction> TranspileCanStartNow(IEnumerable<CodeInstruction> instr)
        {
            var replacement = AccessTools.Method(typeof(BetterResearchMenuCompat), nameof(EffectiveGodModeReveal));
            foreach (var ci in instr)
            {
                if (godModeRevealGetter != null && ci.Calls(godModeRevealGetter))
                {
                    var repl = new CodeInstruction(OpCodes.Call, replacement);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else yield return ci;
            }
        }

        // ---- BRM-1: UI Rand isolation ----

        private static void PreUiRand(MethodBase __originalMethod, ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer) return;
            Rand.PushState(Gen.HashCombineInt(0x42524D01, (__originalMethod?.Name?.GetHashCode() ?? 0) ^ Time.frameCount));
            __state = true;
        }

        private static Exception FinalizerUiRand(bool __state, Exception __exception)
        {
            if (__state) Rand.PopState();
            return __exception;
        }

        // ---- BRM-2: Unified Era Advancement & FinishProject / ExposeData / FinalizeInit ----

        private static DefModExtension GetEmergenceExtension(ResearchProjectDef proj)
        {
            if (proj == null || emergenceExtType == null || proj.modExtensions == null) return null;
            for (int i = 0; i < proj.modExtensions.Count; i++)
            {
                if (emergenceExtType.IsInstanceOfType(proj.modExtensions[i]))
                    return proj.modExtensions[i];
            }
            return null;
        }

        private static void ApplyUnifiedEraAdvancement(Faction faction, TechLevel targetLevel, bool showPopupIfLocal)
        {
            if (faction == null || !faction.IsPlayer || IsSpectator(faction)) return;

            if (TribalsEraStore.HooksInstalled)
                TribalsEraStore.SetFactionEra(faction, targetLevel);
            else if (faction.def != null)
                faction.def.techLevel = targetLevel;

            TribalsEraStore.Ensure();
            mGrantCornerstonePoint?.Invoke(null, null);
            GameComponent_WorldTechLevelEras.Instance?.OnPlayerEraAdvanced(faction, targetLevel);

            if (showPopupIfLocal && IsLocalRealPlayer())
            {
                if (windowTechAdvanceType != null && Find.WindowStack != null)
                {
                    try
                    {
                        var win = (Window)Activator.CreateInstance(windowTechAdvanceType, targetLevel);
                        Find.WindowStack.Add(win);
                    }
                    catch { }
                }
                if (fSoundAdvancement?.GetValue(null) is SoundDef snd)
                    snd.PlayOneShotOnCamera(null);

                var brmWin = Find.WindowStack?.Windows.FirstOrDefault(w => mainTabType.IsInstanceOfType(w));
                if (brmWin != null)
                    mForceEra?.Invoke(brmWin, new object[] { TechLevel.Undefined, true });
                else
                    mRequestFastForward?.Invoke(null, null);
            }
        }

        private static bool PreFinishProjectPostfix(ResearchProjectDef __0)
        {
            if (!MP.IsInMultiplayer) return true;
            var proj = __0;
            if (proj == null) return false;

            var activeFaction = Faction.OfPlayerSilentFail;
            if (activeFaction == null || !activeFaction.IsPlayer || IsSpectator(activeFaction))
                return false;

            GameComponent_BrmMultiplayer.Instance?.EnsureFactionState(activeFaction);

            var ext = GetEmergenceExtension(proj);
            bool isEmergence = ext != null && fEmergenceTargetLevel != null;
            if (isEmergence)
            {
                TechLevel targetLevel = (TechLevel)fEmergenceTargetLevel.GetValue(ext);
                ApplyUnifiedEraAdvancement(activeFaction, targetLevel, showPopupIfLocal: true);
                if (Current.ProgramState == ProgramState.Playing)
                {
                    mQueueRemove?.Invoke(null, new object[] { proj });
                    var rm = Find.ResearchManager;
                    if (rm != null && (rm.currentProj == null || rm.currentProj == proj))
                    {
                        fStartNextPending?.SetValue(null, true);
                        GameComponent_BrmMultiplayer.Instance?.FlushActiveFactionState();
                    }
                }
            }
            else if (Current.ProgramState == ProgramState.Playing)
            {
                mQueueRemove?.Invoke(null, new object[] { proj });
                var rm = Find.ResearchManager;
                if (rm != null && (rm.currentProj == null || rm.currentProj == proj))
                {
                    fStartNextPending?.SetValue(null, true);
                    GameComponent_BrmMultiplayer.Instance?.FlushActiveFactionState();
                }

                var settings = modSettingsField?.GetValue(null);
                bool autoOpen = settings != null && fAutoOpenMenuOnFinish != null && (bool)fAutoOpenMenuOnFinish.GetValue(settings);
                if (autoOpen && Find.TickManager.TicksGame > 0 && IsLocalRealPlayer())
                {
                    LongEventHandler.ExecuteWhenFinished(() =>
                    {
                        Find.MainTabsRoot?.SetCurrentTab(MainButtonDefOf.Research, true);
                    });
                }
            }
            return false;
        }

        private static bool PreDrawAdvanceButton(object __instance, Rect inRect)
        {
            if (!MP.IsInMultiplayer) return true;
            var settings = modSettingsField?.GetValue(null);
            if (settings == null || pLeftBarVisible == null || pTopBarHeight == null || pBottomBarHeight == null || mGetAdvancementProgress == null)
                return true;

            bool leftVisible = (bool)pLeftBarVisible.GetValue(__instance);
            bool enableEmergence = fEnableEmergence != null && (bool)fEnableEmergence.GetValue(settings);
            if (!leftVisible || enableEmergence)
                return false;

            var activeFaction = Faction.OfPlayerSilentFail;
            if (activeFaction == null || activeFaction.def == null || IsSpectator(activeFaction))
                return false;

            TechLevel currentTech = TribalsEraStore.GetFactionEra(activeFaction) ?? activeFaction.def.techLevel;
            if ((int)currentTech >= (int)TechLevel.Archotech)
                return false;

            var args = new object[] { 0, 0 };
            float progress = (float)mGetAdvancementProgress.Invoke(__instance, args);
            if (progress < 1f)
                return false;

            float barW = 35f;
            float topH = (float)pTopBarHeight.GetValue(__instance);
            float botH = (float)pBottomBarHeight.GetValue(__instance);
            Rect barRect = new Rect(0f, topH, barW, inRect.height - topH - botH);
            TechLevel nextEra = (TechLevel)((byte)currentTech + 1);
            if (Widgets.ButtonText(new Rect(barRect.xMax + 15f, barRect.y + 15f, 200f, 40f),
                "BRM_AdvanceTo".Translate(nextEra.ToStringHuman().CapitalizeFirst())))
            {
                SyncAdvanceEra((int)nextEra);
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAdvanceEra(int targetTechInt)
        {
            var faction = Faction.OfPlayerSilentFail;
            if (faction == null || !faction.IsPlayer || IsSpectator(faction)) return;
            TechLevel target = (TechLevel)targetTechInt;
            TechLevel cur = TribalsEraStore.GetFactionEra(faction) ?? faction.def.techLevel;
            if (target <= cur || target > TechLevel.Archotech) return;

            ApplyUnifiedEraAdvancement(faction, target, showPopupIfLocal: true);
        }

        private static void PreStateExposeData()
        {
            exposeSavedDef = null;
            suppressStateExposeWrite = false;
            if (!MP.IsInMultiplayer) return;
            if (Scribe.mode == LoadSaveMode.PostLoadInit && Faction.OfPlayerSilentFail?.def != null)
            {
                exposeSavedDef = Faction.OfPlayerSilentFail.def;
                exposeSavedLevel = exposeSavedDef.techLevel;
                suppressStateExposeWrite = true;
            }
        }

        private static Exception FinalizerStateExposeData(Exception __exception)
        {
            if (suppressStateExposeWrite && exposeSavedDef != null)
            {
                exposeSavedDef.techLevel = exposeSavedLevel;
                exposeSavedDef = null;
                suppressStateExposeWrite = false;
            }
            return __exception;
        }

        private static bool PreGameFinalizeInitPostfix()
        {
            if (!MP.IsInMultiplayer) return true;

            var factions = GetRealPlayerFactionsSorted();
            var allDefs = DefDatabase<ResearchProjectDef>.AllDefsListForReading;
            for (int fi = 0; fi < factions.Count; fi++)
            {
                var f = factions[fi];
                FullCust3.Push(null, f);
                try
                {
                    TribalsEraStore.Ensure();
                    TechLevel maxEmergence = TechLevel.Undefined;
                    for (int i = 0; i < allDefs.Count; i++)
                    {
                        var proj = allDefs[i];
                        var ext = GetEmergenceExtension(proj);
                        if (ext != null && proj.IsFinished && fEmergenceTargetLevel != null)
                        {
                            var tl = (TechLevel)fEmergenceTargetLevel.GetValue(ext);
                            if (tl > maxEmergence) maxEmergence = tl;
                        }
                    }

                    TechLevel curEra = TribalsEraStore.GetFactionEra(f) ?? f.def.techLevel;
                    if (maxEmergence != TechLevel.Undefined && maxEmergence > curEra)
                    {
                        if (TribalsEraStore.HooksInstalled) TribalsEraStore.SetFactionEra(f, maxEmergence);
                        else f.def.techLevel = maxEmergence;
                        curEra = maxEmergence;
                    }

                    for (int j = 0; j < allDefs.Count; j++)
                    {
                        var proj = allDefs[j];
                        var ext = GetEmergenceExtension(proj);
                        if (ext != null && fEmergenceTargetLevel != null)
                        {
                            var tl = (TechLevel)fEmergenceTargetLevel.GetValue(ext);
                            if (curEra >= tl && !proj.IsFinished && Find.ResearchManager != null)
                                Find.ResearchManager.progress[proj] = proj.baseCost;
                        }
                    }
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }

            fInitialized?.SetValue(null, true);
            mEnsureDefaultAnchors?.Invoke(null, null);
            TribalsEraStore.ForceRefresh();
            return false;
        }

        private static bool PreSetCurrentProjectTip()
        {
            if (!MP.IsInMultiplayer) return true;
            return IsLocalRealPlayer();
        }

        // ---- BRM-4: Per-Faction Queue Swapping, QueueTicker, ResearchQueueGroups.Sync & Synced Queue UI ----

        private static void OnFactionContextChanged(Faction faction)
        {
            if (Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_BrmMultiplayer.Instance?.SwapToFaction(faction ?? Faction.OfPlayerSilentFail);
        }

        private static bool PreQueueTickerTick(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            var comp = GameComponent_BrmMultiplayer.Instance;
            if (comp == null || Current.ProgramState != ProgramState.Playing) return false;

            var factions = GetRealPlayerFactionsSorted();
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                FullCust3.Push(null, f);
                try
                {
                    TribalsEraStore.Ensure();
                    comp.SwapToFaction(f);
                    var rec = comp.GetOrCreateRecord(f.loadID);
                    rec.syncCounter++;
                    if (rec.syncCounter >= 60)
                    {
                        rec.syncCounter = 0;
                        inTick = true;
                        try { mQueueSync?.Invoke(null, new object[] { true }); }
                        finally { inTick = false; }
                    }
                    bool pending = fStartNextPending != null && (bool)fStartNextPending.GetValue(null);
                    if (pending)
                    {
                        fStartNextPending.SetValue(null, false);
                        rec.startNextPending = false;
                        if (Find.ResearchManager != null && (fResearchQueue?.GetValue(null) is List<string> q && q.Count > 0))
                        {
                            mQueueStartNext?.Invoke(null, null);
                        }
                    }
                    comp.FlushActiveFactionState();
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }
            return false;
        }

        private static bool PreQueueGroupsSync(ref bool force)
        {
            if (!MP.IsInMultiplayer) return true;
            if (!inTick && !MP.IsExecutingSyncCommand) return false;
            // Agent B: always bypass Time.realtimeSinceStartup - lastSyncTime < 0.4f gate in MP.
            force = true;
            return true;
        }

        private static bool PreQueueGroupsIsDiscovered(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            // Never branch simulation queue grouping on client-local UI State.openedNodes.
            __result = true;
            return false;
        }

        private static bool PreQueueProjects(ref List<ResearchProjectDef> __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            // Read-only view in UI: do not mutate State.researchQueue via Prune() on UI render!
            var list = new List<ResearchProjectDef>();
            var defNames = fResearchQueue?.GetValue(null) as List<string>;
            var cur = Find.ResearchManager?.currentProj;
            if (defNames != null)
            {
                for (int i = 0; i < defNames.Count; i++)
                {
                    var def = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(defNames[i]);
                    if (def != null && !def.IsFinished && def != cur)
                        list.Add(def);
                }
            }
            __result = list;
            return false;
        }

        private static bool IsUiIntercept() => MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand;

        private static bool PreStartEmergenceProject(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncStartEmergence(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncStartEmergence(ResearchProjectDef def)
        {
            if (def == null || Find.ResearchManager == null) return;
            TribalsEraStore.Ensure();
            GameComponent_BrmMultiplayer.Instance?.EnsureFactionState(Faction.OfPlayerSilentFail);
            if (!def.CanStartNow) return;
            Find.ResearchManager.SetCurrentProject(def);
            if (IsLocalRealPlayer())
            {
                SoundDefOf.ResearchStart.PlayOneShotOnCamera(null);
                TutorSystem.Notify_Event("StartResearchProject");
            }
        }

        private static bool PreTryResearchNow(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncResearchNow(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncResearchNow(ResearchProjectDef def)
        {
            if (def == null || Find.ResearchManager == null) return;
            TribalsEraStore.Ensure();
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);

            if (def.IsFinished || def == Find.ResearchManager.currentProj || !def.CanStartNow)
                return;

            var prev = Find.ResearchManager.currentProj;
            Find.ResearchManager.SetCurrentProject(def);
            if (Find.ResearchManager.currentProj == def)
            {
                mQueueRemove?.Invoke(null, new object[] { def });
                if (prev != null && prev != def)
                {
                    var canArgs = new object[] { prev, null };
                    if (mQueueCanQueue != null && (bool)mQueueCanQueue.Invoke(null, canArgs))
                    {
                        mQueueInsertFront?.Invoke(null, new object[] { prev });
                        if (IsLocalRealPlayer())
                            Messages.Message("BRM_ResearchNowRequeued".Translate(def.LabelCap, prev.LabelCap), MessageTypeDefOf.TaskCompletion, false);
                    }
                }
                if (IsLocalRealPlayer())
                {
                    SoundDefOf.ResearchStart.PlayOneShotOnCamera(null);
                    TutorSystem.Notify_Event("StartResearchProject");
                }
                comp?.FlushActiveFactionState();
            }
        }

        private static bool PreToggleQueueEntry(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncToggleQueue(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncToggleQueue(ResearchProjectDef def)
        {
            if (def == null) return;
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);

            bool contains = mQueueContains != null && (bool)mQueueContains.Invoke(null, new object[] { def });
            if (contains)
            {
                mQueueRemove?.Invoke(null, new object[] { def });
                if (IsLocalRealPlayer()) SoundDefOf.Tick_Low.PlayOneShotOnCamera(null);
            }
            else
            {
                var canArgs = new object[] { def, null };
                if (mQueueCanQueue != null && (bool)mQueueCanQueue.Invoke(null, canArgs))
                {
                    mQueueAdd?.Invoke(null, new object[] { def });
                    if (IsLocalRealPlayer()) SoundDefOf.Tick_High.PlayOneShotOnCamera(null);
                }
            }
            comp?.FlushActiveFactionState();
        }

        private static bool PreSnoozeProject(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncSnoozeProject(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSnoozeProject(ResearchProjectDef def)
        {
            if (def == null) return;
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);

            var snoozed = fSnoozedNodes?.GetValue(null) as HashSet<string>;
            if (snoozed == null)
            {
                snoozed = new HashSet<string>();
                fSnoozedNodes?.SetValue(null, snoozed);
            }
            snoozed.Add(def.defName);
            mQueueRemove?.Invoke(null, new object[] { def });
            (fQueueGroupOf?.GetValue(null) as Dictionary<string, string>)?.Remove(def.defName);
            comp?.FlushActiveFactionState();
        }

        private static bool InterceptSnoozedAdd(HashSet<string> set, string defName)
        {
            if (IsUiIntercept() && ReferenceEquals(set, fSnoozedNodes?.GetValue(null)))
            {
                if (!defName.NullOrEmpty() && !set.Contains(defName))
                    SyncSetSnoozed(defName, true);
                return false;
            }
            return set.Add(defName);
        }

        private static bool InterceptSnoozedRemove(HashSet<string> set, string defName)
        {
            if (IsUiIntercept() && ReferenceEquals(set, fSnoozedNodes?.GetValue(null)))
            {
                if (!defName.NullOrEmpty() && set.Contains(defName))
                    SyncSetSnoozed(defName, false);
                return false;
            }
            return set.Remove(defName);
        }

        private static IEnumerable<CodeInstruction> TranspileSnoozedNodes(IEnumerable<CodeInstruction> instructions)
        {
            var mAdd = AccessTools.Method(typeof(HashSet<string>), nameof(HashSet<string>.Add), new[] { typeof(string) });
            var mRemove = AccessTools.Method(typeof(HashSet<string>), nameof(HashSet<string>.Remove), new[] { typeof(string) });
            var replAdd = AccessTools.Method(typeof(BetterResearchMenuCompat), nameof(InterceptSnoozedAdd));
            var replRemove = AccessTools.Method(typeof(BetterResearchMenuCompat), nameof(InterceptSnoozedRemove));
            foreach (var ci in instructions)
            {
                if (mAdd != null && ci.Calls(mAdd))
                {
                    var repl = new CodeInstruction(OpCodes.Call, replAdd);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else if (mRemove != null && ci.Calls(mRemove))
                {
                    var repl = new CodeInstruction(OpCodes.Call, replRemove);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else
                {
                    yield return ci;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetSnoozed(string defName, bool snoozed)
        {
            if (defName.NullOrEmpty()) return;
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);

            var set = fSnoozedNodes?.GetValue(null) as HashSet<string>;
            if (set == null)
            {
                if (!snoozed) return;
                set = new HashSet<string>();
                fSnoozedNodes?.SetValue(null, set);
            }
            if (snoozed) set.Add(defName);
            else set.Remove(defName);
            comp?.FlushActiveFactionState();
        }

        private static void PreMoveQueueRow(ref List<string> __state)
        {
            __state = null;
            if (!IsUiIntercept()) return;
            if (fResearchQueue?.GetValue(null) is List<string> live)
                __state = new List<string>(live);
        }

        private static void PostMoveQueueRow(List<string> __state)
        {
            if (__state == null) return;
            if (fResearchQueue?.GetValue(null) is List<string> live)
            {
                string[] newOrder = live.ToArray();
                live.Clear();
                live.AddRange(__state);
                SyncReorderQueue(newOrder);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncReorderQueue(string[] newOrder)
        {
            if (newOrder == null) return;
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);
            if (fResearchQueue?.GetValue(null) is List<string> live)
            {
                live.Clear();
                for (int i = 0; i < newOrder.Length; i++)
                    if (!newOrder[i].NullOrEmpty()) live.Add(newOrder[i]);
            }
            comp?.FlushActiveFactionState();
        }

        private static bool PreStopCurrentProject(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncStopCurrent(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncStopCurrent(ResearchProjectDef def)
        {
            var rm = Find.ResearchManager;
            if (def == null || rm == null) return;
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);
            if (rm.currentProj != def) return;

            rm.StopProject(def);
            mQueueRemove?.Invoke(null, new object[] { def });
            (fQueueGroupOf?.GetValue(null) as Dictionary<string, string>)?.Remove(def.defName);
            if (fQueueActive?.GetValue(null) as string == def.defName)
                fQueueActive?.SetValue(null, null);

            if (fActiveProjectsCacheDirty != null && Find.WindowStack?.Windows != null)
            {
                var windows = Find.WindowStack.Windows;
                for (int i = 0; i < windows.Count; i++)
                {
                    if (windows[i] != null && mainTabType.IsInstanceOfType(windows[i]))
                        fActiveProjectsCacheDirty.SetValue(windows[i], true);
                }
            }

            bool startedNext = mQueueStartNext != null && (bool)mQueueStartNext.Invoke(null, null);
            if (IsLocalRealPlayer())
            {
                SoundDefOf.Tick_Low.PlayOneShotOnCamera(null);
                if (!startedNext)
                    Messages.Message("BRM_QueueStopped".Translate(def.LabelCap), MessageTypeDefOf.TaskCompletion, false);
            }
            comp?.FlushActiveFactionState();
        }

        private static bool PreQueueStartNextUi(ref bool __result)
        {
            if (!IsUiIntercept()) return true;
            __result = false;
            return false;
        }

        private static bool PreQueuePruneUi() => !IsUiIntercept();

        private static bool PreQueueRemoveUi(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncQueueRemove(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncQueueRemove(ResearchProjectDef def)
        {
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);
            mQueueRemove?.Invoke(null, new object[] { def });
            comp?.FlushActiveFactionState();
        }

        private static bool PreQueueAddUi(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncQueueAdd(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncQueueAdd(ResearchProjectDef def)
        {
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);
            mQueueAdd?.Invoke(null, new object[] { def });
            comp?.FlushActiveFactionState();
        }

        private static bool PreQueueInsertFrontUi(ResearchProjectDef def)
        {
            if (!IsUiIntercept()) return true;
            if (def != null) SyncQueueInsertFront(def);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncQueueInsertFront(ResearchProjectDef def)
        {
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);
            mQueueInsertFront?.Invoke(null, new object[] { def });
            comp?.FlushActiveFactionState();
        }

        private static bool PreGroupAddUi(ResearchProjectDef root)
        {
            if (!IsUiIntercept()) return true;
            if (root != null) SyncGroupAdd(root);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncGroupAdd(ResearchProjectDef root)
        {
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);
            mGroupAdd?.Invoke(null, new object[] { root });
            comp?.FlushActiveFactionState();
        }

        private static bool PreGroupRemoveUi(string root)
        {
            if (!IsUiIntercept()) return true;
            if (!root.NullOrEmpty()) SyncGroupRemove(root);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncGroupRemove(string root)
        {
            var comp = GameComponent_BrmMultiplayer.Instance;
            comp?.EnsureFactionState(Faction.OfPlayerSilentFail);
            mGroupRemove?.Invoke(null, new object[] { root });
            comp?.FlushActiveFactionState();
        }

        private static void PostClearAllMapsAndWorld()
        {
            inTick = false;
            inBrmSwap = false;
            emptyLiveRecord.ResetEmpty();
            try
            {
                fStartNextPending?.SetValue(null, false);
                fLastSyncTime?.SetValue(null, -99f);
            }
            catch { }
            RestoreLocalSettings();
            GameComponent_BrmMultiplayer.Instance = null;
        }

        // ---- Live State <-> Record Helpers (O(1) pointer swap on FactionContext changes; sorted copy only on Save/Load) ----

        private static readonly BrmFactionQueueRecord emptyLiveRecord = new BrmFactionQueueRecord();

        internal static void CaptureLivePointers(BrmFactionQueueRecord rec)
        {
            if (rec == null || !Active) return;
            rec.EnsureLiveCollections();
            if (fResearchQueue?.GetValue(null) is List<string> q) rec.liveResearchQueue = q;
            if (fQueueGroupRoots?.GetValue(null) is List<string> r) rec.liveQueueGroupRoots = r;
            if (fQueueGroupOf?.GetValue(null) is Dictionary<string, string> g) rec.liveQueueGroupOf = g;
            if (fQueueGroupsCollapsed?.GetValue(null) is HashSet<string> c) rec.liveQueueGroupsCollapsed = c;
            rec.queueActive = fQueueActive?.GetValue(null) as string;
            if (fSnoozedNodes?.GetValue(null) is HashSet<string> sn) rec.liveSnoozedNodes = sn;
            if (fStartNextPending != null) rec.startNextPending = (bool)fStartNextPending.GetValue(null);
        }

        internal static void InstallLivePointers(BrmFactionQueueRecord rec)
        {
            if (!Active) return;
            var target = rec ?? emptyLiveRecord;
            if (rec == null) target.ResetEmpty();
            else target.EnsureLiveCollections();

            fResearchQueue?.SetValue(null, target.liveResearchQueue);
            fQueueGroupRoots?.SetValue(null, target.liveQueueGroupRoots);
            fQueueGroupOf?.SetValue(null, target.liveQueueGroupOf);
            fQueueGroupsCollapsed?.SetValue(null, target.liveQueueGroupsCollapsed);
            fQueueActive?.SetValue(null, target.queueActive);
            fSnoozedNodes?.SetValue(null, target.liveSnoozedNodes);
            fStartNextPending?.SetValue(null, target.startNextPending);
        }

        internal static bool InBrmSwap
        {
            get => inBrmSwap;
            set => inBrmSwap = value;
        }
    }

    public sealed class BrmFactionQueueRecord : IExposable
    {
        public List<string> researchQueue = new List<string>();
        public List<string> queueGroupRoots = new List<string>();
        public List<string> queueGroupOfKeys = new List<string>();
        public List<string> queueGroupOfVals = new List<string>();
        public List<string> queueGroupsCollapsed = new List<string>();
        public string queueActive;
        public List<string> snoozedNodes = new List<string>();
        public bool startNextPending;
        public int syncCounter;

        // Live native collections swapped by reference in O(1) on FactionContext changes (no per-tick List.CopyTo / OrderBy).
        internal List<string> liveResearchQueue;
        internal List<string> liveQueueGroupRoots;
        internal Dictionary<string, string> liveQueueGroupOf;
        internal HashSet<string> liveQueueGroupsCollapsed;
        internal HashSet<string> liveSnoozedNodes;
        internal bool liveInitialized;

        internal void EnsureLiveCollections()
        {
            if (!liveInitialized)
            {
                HydrateLiveFromSerialized();
                return;
            }
            liveResearchQueue ??= new List<string>();
            liveQueueGroupRoots ??= new List<string>();
            liveQueueGroupOf ??= new Dictionary<string, string>();
            liveQueueGroupsCollapsed ??= new HashSet<string>();
            liveSnoozedNodes ??= new HashSet<string>();
        }

        internal void ResetEmpty()
        {
            // Allocate fresh collections so emptyLiveRecord can never alias or clear a real faction record.
            liveResearchQueue = new List<string>();
            liveQueueGroupRoots = new List<string>();
            liveQueueGroupOf = new Dictionary<string, string>();
            liveQueueGroupsCollapsed = new HashSet<string>();
            liveSnoozedNodes = new HashSet<string>();
            queueActive = null;
            startNextPending = false;
            liveInitialized = true;
        }

        internal void HydrateLiveFromSerialized()
        {
            liveResearchQueue = researchQueue != null ? new List<string>(researchQueue) : new List<string>();
            liveQueueGroupRoots = queueGroupRoots != null ? new List<string>(queueGroupRoots) : new List<string>();
            liveQueueGroupOf = new Dictionary<string, string>();
            if (queueGroupOfKeys != null && queueGroupOfVals != null)
            {
                int n = Math.Min(queueGroupOfKeys.Count, queueGroupOfVals.Count);
                for (int i = 0; i < n; i++)
                    if (!queueGroupOfKeys[i].NullOrEmpty()) liveQueueGroupOf[queueGroupOfKeys[i]] = queueGroupOfVals[i];
            }
            liveQueueGroupsCollapsed = new HashSet<string>();
            if (queueGroupsCollapsed != null)
            {
                for (int i = 0; i < queueGroupsCollapsed.Count; i++) liveQueueGroupsCollapsed.Add(queueGroupsCollapsed[i]);
            }
            liveSnoozedNodes = new HashSet<string>();
            if (snoozedNodes != null)
            {
                for (int i = 0; i < snoozedNodes.Count; i++) liveSnoozedNodes.Add(snoozedNodes[i]);
            }
            liveInitialized = true;
        }

        internal void SerializeFromLive()
        {
            if (!liveInitialized) return;
            researchQueue.Clear();
            if (liveResearchQueue != null) researchQueue.AddRange(liveResearchQueue);

            queueGroupRoots.Clear();
            if (liveQueueGroupRoots != null) queueGroupRoots.AddRange(liveQueueGroupRoots);

            queueGroupOfKeys.Clear();
            queueGroupOfVals.Clear();
            if (liveQueueGroupOf != null && liveQueueGroupOf.Count > 0)
            {
                var keys = new List<string>(liveQueueGroupOf.Keys);
                keys.Sort(StringComparer.Ordinal);
                for (int i = 0; i < keys.Count; i++)
                {
                    queueGroupOfKeys.Add(keys[i]);
                    queueGroupOfVals.Add(liveQueueGroupOf[keys[i]]);
                }
            }

            queueGroupsCollapsed.Clear();
            if (liveQueueGroupsCollapsed != null && liveQueueGroupsCollapsed.Count > 0)
            {
                queueGroupsCollapsed.AddRange(liveQueueGroupsCollapsed);
                queueGroupsCollapsed.Sort(StringComparer.Ordinal);
            }

            snoozedNodes.Clear();
            if (liveSnoozedNodes != null && liveSnoozedNodes.Count > 0)
            {
                snoozedNodes.AddRange(liveSnoozedNodes);
                snoozedNodes.Sort(StringComparer.Ordinal);
            }
        }

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving)
                SerializeFromLive();

            Scribe_Collections.Look(ref researchQueue, "researchQueue", LookMode.Value);
            Scribe_Collections.Look(ref queueGroupRoots, "queueGroupRoots", LookMode.Value);
            Scribe_Collections.Look(ref queueGroupOfKeys, "queueGroupOfKeys", LookMode.Value);
            Scribe_Collections.Look(ref queueGroupOfVals, "queueGroupOfVals", LookMode.Value);
            Scribe_Collections.Look(ref queueGroupsCollapsed, "queueGroupsCollapsed", LookMode.Value);
            Scribe_Values.Look(ref queueActive, "queueActive");
            Scribe_Collections.Look(ref snoozedNodes, "snoozedNodes", LookMode.Value);
            Scribe_Values.Look(ref startNextPending, "startNextPending", false);
            Scribe_Values.Look(ref syncCounter, "syncCounter", 0);

            researchQueue ??= new List<string>();
            queueGroupRoots ??= new List<string>();
            queueGroupOfKeys ??= new List<string>();
            queueGroupOfVals ??= new List<string>();
            queueGroupsCollapsed ??= new List<string>();
            snoozedNodes ??= new List<string>();

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                HydrateLiveFromSerialized();
        }
    }

    /// <summary>
    /// Persistent GameComponent storing host-synced BetterResearchMenuSettings and per-faction BRM queue/snooze/ticker state.
    /// Inert when BetterResearchMenu is not loaded.
    /// </summary>
    public class GameComponent_BrmMultiplayer : GameComponent
    {
        public static GameComponent_BrmMultiplayer Instance;

        // Host-synced settings
        public bool settingsCaptured;
        private bool restrictResearchToTechLevel = true;
        private bool enableTechAdvancement = true;
        private bool disableVFETribalsAdvancement = true;
        private bool enableEmergence = true;
        private int advancementTiedTo;
        private float eraCompletionPercentage = 1f;
        private float emergenceCostNeolithic = 500f;
        private float emergenceCostMedieval = 5000f;
        private float emergenceCostIndustrial = 10000f;
        private float emergenceCostSpacer = 20000f;
        private float emergenceCostUltra = 40000f;
        private float emergenceCostArchotech = 100000f;

        // Per-faction queue state
        private SortedDictionary<int, BrmFactionQueueRecord> factionQueues = new SortedDictionary<int, BrmFactionQueueRecord>();
        private int activeFactionId = -1;

        public GameComponent_BrmMultiplayer(Game game)
        {
            Instance = this;
        }

        internal void CaptureLocalSettings()
        {
            StoreSettings(BetterResearchMenuCompat.CaptureLiveSettings());
        }

        internal void ApplySyncedSettings(BetterResearchMenuCompat.BrmSettingsSnapshot snap)
        {
            StoreSettings(snap);
            if (MP.IsInMultiplayer)
                BetterResearchMenuCompat.ApplySettingsSnapshot(snap, isSessionApply: true);
        }

        private void StoreSettings(BetterResearchMenuCompat.BrmSettingsSnapshot snap)
        {
            settingsCaptured = true;
            restrictResearchToTechLevel = snap.restrictResearchToTechLevel;
            enableTechAdvancement = snap.enableTechAdvancement;
            disableVFETribalsAdvancement = snap.disableVFETribalsAdvancement;
            enableEmergence = snap.enableEmergence;
            advancementTiedTo = snap.advancementTiedTo;
            eraCompletionPercentage = snap.eraCompletionPercentage;
            emergenceCostNeolithic = snap.emergenceCostNeolithic;
            emergenceCostMedieval = snap.emergenceCostMedieval;
            emergenceCostIndustrial = snap.emergenceCostIndustrial;
            emergenceCostSpacer = snap.emergenceCostSpacer;
            emergenceCostUltra = snap.emergenceCostUltra;
            emergenceCostArchotech = snap.emergenceCostArchotech;
        }

        internal BetterResearchMenuCompat.BrmSettingsSnapshot ToSettingsSnapshot() => new BetterResearchMenuCompat.BrmSettingsSnapshot
        {
            restrictResearchToTechLevel = restrictResearchToTechLevel,
            enableTechAdvancement = enableTechAdvancement,
            disableVFETribalsAdvancement = disableVFETribalsAdvancement,
            enableEmergence = enableEmergence,
            advancementTiedTo = advancementTiedTo,
            eraCompletionPercentage = eraCompletionPercentage,
            emergenceCostNeolithic = emergenceCostNeolithic,
            emergenceCostMedieval = emergenceCostMedieval,
            emergenceCostIndustrial = emergenceCostIndustrial,
            emergenceCostSpacer = emergenceCostSpacer,
            emergenceCostUltra = emergenceCostUltra,
            emergenceCostArchotech = emergenceCostArchotech,
        };

        internal BrmFactionQueueRecord GetOrCreateRecord(int factionId)
        {
            if (!factionQueues.TryGetValue(factionId, out var rec) || rec == null)
            {
                rec = new BrmFactionQueueRecord();
                factionQueues[factionId] = rec;
            }
            return rec;
        }

        internal void FlushActiveFactionState()
        {
            if (!BetterResearchMenuCompat.Active || !MP.IsInMultiplayer || activeFactionId < 0) return;
            if (BetterResearchMenuCompat.IsSpectatorId(activeFactionId)) return;
            BetterResearchMenuCompat.CaptureLivePointers(GetOrCreateRecord(activeFactionId));
        }

        internal void EnsureFactionState(Faction f)
        {
            if (!BetterResearchMenuCompat.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (f == null || !f.IsPlayer || BetterResearchMenuCompat.IsSpectator(f)) return;
            if (activeFactionId != f.loadID)
                SwapToFaction(f);
        }

        internal void SwapToFaction(Faction newFaction, bool force = false)
        {
            if (!BetterResearchMenuCompat.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (BetterResearchMenuCompat.InBrmSwap) return;

            int targetId = (newFaction != null && newFaction.IsPlayer && !BetterResearchMenuCompat.IsSpectator(newFaction))
                ? newFaction.loadID
                : -1;
            if (!force && targetId == activeFactionId) return;

            BetterResearchMenuCompat.InBrmSwap = true;
            try
            {
                if (activeFactionId >= 0 && !BetterResearchMenuCompat.IsSpectatorId(activeFactionId))
                    BetterResearchMenuCompat.CaptureLivePointers(GetOrCreateRecord(activeFactionId));

                activeFactionId = targetId;
                if (targetId < 0)
                {
                    BetterResearchMenuCompat.InstallLivePointers(null);
                    return;
                }

                BetterResearchMenuCompat.InstallLivePointers(GetOrCreateRecord(targetId));
            }
            finally
            {
                BetterResearchMenuCompat.InBrmSwap = false;
            }
        }

        private void StripSpectatorQueues()
        {
            if (factionQueues == null || factionQueues.Count == 0) return;
            List<int> bad = null;
            foreach (var kv in factionQueues)
            {
                if (BetterResearchMenuCompat.IsSpectatorId(kv.Key))
                {
                    bad ??= new List<int>();
                    bad.Add(kv.Key);
                }
            }
            if (bad != null)
            {
                for (int i = 0; i < bad.Count; i++) factionQueues.Remove(bad[i]);
            }
            if (activeFactionId >= 0 && BetterResearchMenuCompat.IsSpectatorId(activeFactionId))
                activeFactionId = -1;
        }

        private void InitSession()
        {
            if (!BetterResearchMenuCompat.Active) return;
            if (!MP.IsInMultiplayer)
            {
                CaptureLocalSettings();
                return;
            }
            if (!settingsCaptured && MP.IsHosting)
                CaptureLocalSettings();
            if (settingsCaptured)
                BetterResearchMenuCompat.ApplySettingsSnapshot(ToSettingsSnapshot(), isSessionApply: true);

            StripSpectatorQueues();
            activeFactionId = -1;
            SwapToFaction(Faction.OfPlayerSilentFail, force: true);
        }

        public override void StartedNewGame()
        {
            base.StartedNewGame();
            Instance = this;
            InitSession();
        }

        public override void LoadedGame()
        {
            base.LoadedGame();
            Instance = this;
            InitSession();
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            Instance = this;
            InitSession();
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!BetterResearchMenuCompat.Active) return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                FlushActiveFactionState();
                StripSpectatorQueues();
            }

            Scribe_Values.Look(ref settingsCaptured, "brmSettingsCaptured", false, true);
            Scribe_Values.Look(ref restrictResearchToTechLevel, "brmRestrictToTech", true, true);
            Scribe_Values.Look(ref enableTechAdvancement, "brmEnableTechAdv", true, true);
            Scribe_Values.Look(ref disableVFETribalsAdvancement, "brmDisableVfetAdv", true, true);
            Scribe_Values.Look(ref enableEmergence, "brmEnableEmergence", true, true);
            Scribe_Values.Look(ref advancementTiedTo, "brmAdvancementTiedTo", 0, true);
            Scribe_Values.Look(ref eraCompletionPercentage, "brmEraCompletionPct", 1f, true);
            Scribe_Values.Look(ref emergenceCostNeolithic, "brmEmNeolithic", 500f, true);
            Scribe_Values.Look(ref emergenceCostMedieval, "brmEmMedieval", 5000f, true);
            Scribe_Values.Look(ref emergenceCostIndustrial, "brmEmIndustrial", 10000f, true);
            Scribe_Values.Look(ref emergenceCostSpacer, "brmEmSpacer", 20000f, true);
            Scribe_Values.Look(ref emergenceCostUltra, "brmEmUltra", 40000f, true);
            Scribe_Values.Look(ref emergenceCostArchotech, "brmEmArchotech", 100000f, true);

            List<int> ids = null;
            List<BrmFactionQueueRecord> recs = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                ids = new List<int>(factionQueues.Count);
                recs = new List<BrmFactionQueueRecord>(factionQueues.Count);
                foreach (var kv in factionQueues)
                {
                    if (BetterResearchMenuCompat.IsSpectatorId(kv.Key)) continue;
                    ids.Add(kv.Key);
                    recs.Add(kv.Value);
                }
            }
            Scribe_Collections.Look(ref ids, "brmQueueFactionIds", LookMode.Value);
            Scribe_Collections.Look(ref recs, "brmQueueRecords", LookMode.Deep);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var rebuilt = new SortedDictionary<int, BrmFactionQueueRecord>();
                if (ids != null && recs != null)
                {
                    int n = Math.Min(ids.Count, recs.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (recs[i] != null)
                            rebuilt[ids[i]] = recs[i];
                    }
                }
                factionQueues = rebuilt;
            }

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                factionQueues ??= new SortedDictionary<int, BrmFactionQueueRecord>();
                activeFactionId = -1;
                StripSpectatorQueues();
            }
        }
    }
}
