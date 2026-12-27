using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Phase 3 Fix Wave 1 — Stage 0 / Stage 1 Blockers (2026-12-27)
    //   1. jongsh.weathering (3850358035) — MapComponentUpdate split to UI-only
    //      + deterministic MapComponentTick (BindChunks, fixed-budget LookAtPlaces,
    //      multifaction BenchUse.Step, all-map EffectsSwitch.Frame, disable
    //      render-cache AutoRestore), deterministic DrawnOn, sync-safe
    //      Designator_RestoreAppearance, disable EndRestoreJobs / LookBeforeSaving /
    //      Notices.Frame / NoteStripped in MP, sync ResetAll & MenuEdits, lock
    //      sim-affecting WeatheringSettings + freeze AutoDesignation.designateCancelable,
    //      and clear static caches on load/joinpoint.
    //   2. owlchemist.cherrypicker (3857514251) — block mid-session ProcessList in MP,
    //      run deferred second-pass Setup in ExecuteWhenFinished for direct-connect
    //      parity, and sort actualRemovedDefs deterministically before processing.
    //   3. m00nl1ght.geologicallandforms (2773943594) — late init via ExecuteWhenFinished,
    //      Rand.PushState(tile) on WorldTileGraphicAtlas.Draw, disable lazy unsaved
    //      edge/unroofed caches in MP, PlayerSelectingTileContext ctxDepth around
    //      SettleInEmptyTileUtility.Settle / SettleInExistingMapUtility.Settle,
    //      _rockCache reset, cancel God Mode/Debug mutations in MP UI, deterministic
    //      NodeUIMapIncidents.get_QueueIntervalsPassed.
    //   4. aruclya.rimworldloadingoptimizer (3817423183) — unpatch live runtime
    //      wall-clock/LIFO sim patches after startup completes.
    // =========================================================================

    [MpCompatFor("jongsh.weathering")]
    internal class FieldV2Weathering
    {
        private const string Tag = "[MPCompat - Weathering] ";
        private const int LookAtPlacesCellsPerTick = 256;

        // MapComponent_WeatheringUpkeep handles
        private static Type upkeepType;
        private static MethodInfo mUpkeepFor;
        private static MethodInfo mBindChunks;
        private static MethodInfo mRoomsMayHaveChanged;
        private static MethodInfo mLookAtUse;
        private static MethodInfo mResetAll;
        private static MethodInfo mRestorable;
        private static FieldInfo fZone;
        private static FieldInfo fChunksBound;
        private static FieldInfo fGeneratedHere;
        private static FieldInfo fPasts;
        private static FieldInfo fPastCursor;
        private static FieldInfo fPastEvents;
        private static FieldInfo fPastLookFrom;
        private static FieldInfo fPastLookedTick;
        private static FieldInfo fRoomsSeen;
        private static FieldInfo fUseLooked;
        private static FieldInfo fFlight;
        private static FieldInfo fUpkeepLast;
        private static FieldInfo fLooksDone;

        // RestoreZone / RestoreGizmo / AutoLook / UpkeepDefs / UpkeepSwitch
        private static MethodInfo mZoneUpdate;
        private static MethodInfo mRestoreGizmoKeep;
        private static MethodInfo mAutoLookKeep;
        private static PropertyInfo pDesignation;
        private static PropertyInfo pBridgeDesignation;
        private static PropertyInfo pAutoDesignation;
        private static PropertyInfo pAutoCellDesignation;
        private static FieldInfo fUpkeepEnabled;

        // PlacePasts / Weatherable / Tuning / Schedule / AutoRule / MapFacts / BenchUse / UseRule / CleanLedger / WeatheringModel
        private static FieldInfo fPastsSeen;
        private static FieldInfo fPastsUnsettled;
        private static MethodInfo mPastsSize;
        private static MethodInfo mPastsLook;
        private static MethodInfo mStateOf;
        private static MethodInfo mPlaceOf;
        private static MethodInfo mKindOf;
        private static FieldInfo fTuningCurrent;
        private static FieldInfo fTuningEnabled;
        private static FieldInfo fTuningFloorSeams;
        private static FieldInfo fTuningUpdateDays;
        private static FieldInfo fTuningKeepIvy;
        private static MethodInfo mPeriodTicks;
        private static MethodInfo mEpoch;
        private static MethodInfo mEpochTick;
        private static MethodInfo mAutoRuleDrawn;
        private static MethodInfo mMapFactsRead;
        private static MethodInfo mMapFactsSpawnTick;
        private static MethodInfo mMapFactsPlacedWithMap;
        private static FieldInfo fAmountTableLastMap;
        private static FieldInfo fAmountTableLast;
        private static FieldInfo fAmountTableWorking;
        private static MethodInfo mAmountTableEpochNow;
        private static MethodInfo mAmountsForBuilding;
        private static MethodInfo mEditedBuilding;
        private static MethodInfo mAmountsForBridge;
        private static MethodInfo mEditedCell;

        // BenchUse / UseRule / CleanLedger
        private static MethodInfo mBenchUseStep;
        private static FieldInfo fBenchUseEnabled;
        private static FieldInfo fBenchUseLooks;
        private static FieldInfo fBenchUseMoved;
        private static MethodInfo mUseRuleDue;
        private static MethodInfo mUseRuleCounted;
        private static MethodInfo mUseRuleAdvance;
        private static MethodInfo mCleanLedgerSet;
        private static MethodInfo mUseFactsInUse;
        private static readonly List<Building> mpBenchFound = new List<Building>();

        // UseFacts / EffectsSwitch / EffectTuning / WeatheringMod / Notices / MenuEdits / Reset targets
        private static FieldInfo fUseFactsForced;
        private static MethodInfo mUseFactsBenchOf;
        private static MethodInfo mEffectsFrame;
        private static MethodInfo mEffectsRecount;
        private static FieldInfo fEffectsHung;
        private static FieldInfo fEffectsSeenBy;
        private static PropertyInfo pEffectTuningRooms;
        private static FieldInfo fEffectBeautyStrength;
        private static FieldInfo fEffectCleanStrength;
        private static readonly Dictionary<int, (int epoch, float beauty, float clean)> mpEffectsSeenBy =
            new Dictionary<int, (int epoch, float beauty, float clean)>();
        private static FieldInfo fFloorsSeen;
        private static MethodInfo mPrepareFloors;
        private static MethodInfo mNoticesStartNow;
        private static MethodInfo mMenuEditsChange;
        private static MethodInfo mMenuEditsAge;
        private static MethodInfo mMenuEditsUndo;

        // Static cache reset targets
        private static FieldInfo fWorkGiverRuns;
        private static FieldInfo fJobDriverWorking;
        private static FieldInfo fJobDriverWorkingCells;
        private static FieldInfo fGameCompLast;
        private static FieldInfo fEditsLastMap;
        private static FieldInfo fEditsLast;
        private static FieldInfo fEditsHeld;
        private static MethodInfo mEditsMapGone;

        // Settings lock handles
        private static FieldInfo fNoticeWindowSettings;
        private static FieldInfo[] simSettingsFields;

        [ThreadStatic]
        private static object[] activeSettingsSnapshot;
        [ThreadStatic]
        private static object activeSettingsTarget;

        private static readonly string[] SimSettingsFieldNames =
        {
            "enabled", "moss", "stain", "rust", "soot", "dust",
            "mossStrength", "stainStrength", "rustStrength", "sootStrength", "dustStrength",
            "ivy", "ivyStrength", "daysToFull", "updateDays", "cap",
            "placeOutdoor", "placeIndoor", "placeSpace", "placeUnderground",
            "outdoorSpeed", "indoorSpeed", "playerOwned", "freshStart",
            "looseChunks", "looseBones", "useUpkeep", "restoreOrder",
            "autoRestore", "autoThreshold",
            "effectBench", "effectDoor", "effectBeauty", "effectClean",
            "effectBenchStrength", "effectDoorStrength", "effectBeautyStrength", "effectCleanStrength",
            "effectIvyBeauty", "effectStart", "keepIvy",
            "settlementDaysMin", "settlementDaysMax",
            "materialMoss", "materialGrime", "materialDust", "materialRust",
            "floorOwned", "floorOthers", "floorAmount"
        };

        public FieldV2Weathering(ModContentPack mod)
        {
            try
            {
                upkeepType = AccessTools.TypeByName("Weathering.Upkeep.MapComponent_WeatheringUpkeep");
                if (upkeepType == null)
                {
                    Log.Warning(Tag + "MapComponent_WeatheringUpkeep not found; skipped.");
                    return;
                }

                ResolveMembers();
                InstallPatches();

                Track2SMF.RegisterReset(ResetStaticCaches);
                Track2SMF.RegisterFinalize(FreezeCancelableInMp);

                Log.Message(Tag + "MP determinism guards installed (UI/tick split, deterministic LookAtPlaces/DrawnOn, multifaction BenchUse, synced ResetAll/MenuEdits, settings lock, static resets).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void ResolveMembers()
        {
            mUpkeepFor = AccessTools.DeclaredMethod(upkeepType, "For", new[] { typeof(Map) });
            mBindChunks = AccessTools.DeclaredMethod(upkeepType, "BindChunks", Type.EmptyTypes);
            mRoomsMayHaveChanged = AccessTools.DeclaredMethod(upkeepType, "RoomsMayHaveChanged", Type.EmptyTypes);
            mLookAtUse = AccessTools.DeclaredMethod(upkeepType, "LookAtUse", new[] { typeof(int) });
            mResetAll = AccessTools.DeclaredMethod(upkeepType, "ResetAll", new[] { typeof(bool) });
            mRestorable = AccessTools.DeclaredMethod(upkeepType, "Restorable", new[] { typeof(Map), typeof(IntVec3) });

            fZone = AccessTools.DeclaredField(upkeepType, "zone");
            fChunksBound = AccessTools.DeclaredField(upkeepType, "chunksBound");
            fGeneratedHere = AccessTools.DeclaredField(upkeepType, "generatedHere");
            fPasts = AccessTools.DeclaredField(upkeepType, "pasts");
            fPastCursor = AccessTools.DeclaredField(upkeepType, "pastCursor");
            fPastEvents = AccessTools.DeclaredField(upkeepType, "pastEvents");
            fPastLookFrom = AccessTools.DeclaredField(upkeepType, "pastLookFrom");
            fPastLookedTick = AccessTools.DeclaredField(upkeepType, "pastLookedTick");
            fRoomsSeen = AccessTools.DeclaredField(upkeepType, "roomsSeen");
            fUseLooked = AccessTools.DeclaredField(upkeepType, "useLooked");
            fFlight = AccessTools.DeclaredField(upkeepType, "flight");
            fUpkeepLast = AccessTools.DeclaredField(upkeepType, "last");
            fLooksDone = AccessTools.DeclaredField(upkeepType, "LooksDone");

            var restoreZoneT = AccessTools.TypeByName("Weathering.Upkeep.RestoreZone");
            mZoneUpdate = restoreZoneT == null ? null : AccessTools.DeclaredMethod(restoreZoneT, "Update", Type.EmptyTypes);

            var restoreGizmoT = AccessTools.TypeByName("Weathering.Upkeep.RestoreGizmo");
            mRestoreGizmoKeep = restoreGizmoT == null ? null : AccessTools.DeclaredMethod(restoreGizmoT, "Keep", Type.EmptyTypes);

            var autoLookT = AccessTools.TypeByName("Weathering.Upkeep.AutoLook");
            mAutoLookKeep = autoLookT == null ? null : AccessTools.DeclaredMethod(autoLookT, "Keep", Type.EmptyTypes);

            var upkeepDefsT = AccessTools.TypeByName("Weathering.Upkeep.UpkeepDefs");
            if (upkeepDefsT != null)
            {
                pDesignation = AccessTools.Property(upkeepDefsT, "Designation");
                pBridgeDesignation = AccessTools.Property(upkeepDefsT, "BridgeDesignation");
                pAutoDesignation = AccessTools.Property(upkeepDefsT, "AutoDesignation");
                pAutoCellDesignation = AccessTools.Property(upkeepDefsT, "AutoCellDesignation");
            }

            var upkeepSwitchT = AccessTools.TypeByName("Weathering.Upkeep.UpkeepSwitch");
            fUpkeepEnabled = upkeepSwitchT == null ? null : AccessTools.DeclaredField(upkeepSwitchT, "Enabled");

            var placePastsT = AccessTools.TypeByName("Weathering.Core.PlacePasts");
            if (placePastsT != null)
            {
                fPastsSeen = AccessTools.DeclaredField(placePastsT, "seen");
                fPastsUnsettled = AccessTools.DeclaredField(placePastsT, "Unsettled");
                mPastsSize = AccessTools.DeclaredMethod(placePastsT, "Size", new[] { typeof(int) });
                mPastsLook = AccessTools.DeclaredMethod(placePastsT, "Look", new[] { typeof(int), typeof(byte), typeof(int) });
            }

            var weatherableT = AccessTools.TypeByName("Weathering.Sources.Weatherable");
            if (weatherableT != null)
            {
                mStateOf = AccessTools.DeclaredMethod(weatherableT, "StateOf", new[] { typeof(Map), typeof(IntVec3) });
                mPlaceOf = AccessTools.DeclaredMethod(weatherableT, "PlaceOf", new[] { typeof(Map), typeof(IntVec3) });
                mKindOf = AccessTools.DeclaredMethod(weatherableT, "KindOf", new[] { typeof(ThingDef) });
            }

            var tuningT = AccessTools.TypeByName("Weathering.Core.Tuning");
            if (tuningT != null)
            {
                fTuningCurrent = AccessTools.DeclaredField(tuningT, "Current");
                fTuningEnabled = AccessTools.DeclaredField(tuningT, "enabled");
                fTuningFloorSeams = AccessTools.DeclaredField(tuningT, "floorSeams");
                fTuningUpdateDays = AccessTools.DeclaredField(tuningT, "updateDays");
                fTuningKeepIvy = AccessTools.DeclaredField(tuningT, "keepIvy");
            }

            var scheduleT = AccessTools.TypeByName("Weathering.Core.Schedule");
            if (scheduleT != null)
            {
                mPeriodTicks = AccessTools.DeclaredMethod(scheduleT, "PeriodTicks", new[] { typeof(float) });
                mEpoch = AccessTools.DeclaredMethod(scheduleT, "Epoch", new[] { typeof(int), typeof(int) });
                mEpochTick = AccessTools.DeclaredMethod(scheduleT, "EpochTick", new[] { typeof(int), typeof(int) });
            }

            var amountsT = AccessTools.TypeByName("Weathering.Core.Amounts");
            var autoRuleT = AccessTools.TypeByName("Weathering.Core.AutoRule");
            if (autoRuleT != null && amountsT != null)
                mAutoRuleDrawn = AccessTools.DeclaredMethod(autoRuleT, "Drawn", new[] { amountsT, typeof(bool) });

            var mapFactsT = AccessTools.TypeByName("Weathering.Sources.MapFacts");
            if (mapFactsT != null)
            {
                mMapFactsRead = AccessTools.DeclaredMethod(mapFactsT, "Read", new[] { typeof(Map) });
                mMapFactsSpawnTick = AccessTools.DeclaredMethod(mapFactsT, "SpawnTick", new[] { typeof(Building) });
                mMapFactsPlacedWithMap = AccessTools.DeclaredMethod(mapFactsT, "PlacedWithMap", new[] { typeof(Building), typeof(int) });
            }

            var amountTableT = AccessTools.TypeByName("Weathering.Effects.AmountTable");
            if (amountTableT != null)
            {
                fAmountTableLastMap = AccessTools.DeclaredField(amountTableT, "lastMap");
                fAmountTableLast = AccessTools.DeclaredField(amountTableT, "last");
                fAmountTableWorking = AccessTools.DeclaredField(amountTableT, "working");
                mAmountTableEpochNow = AccessTools.DeclaredMethod(amountTableT, "EpochNow", Type.EmptyTypes);
            }

            var modelT = AccessTools.TypeByName("Weathering.Model.WeatheringModel");
            var placeT = AccessTools.TypeByName("Weathering.Core.Place");
            if (modelT != null && placeT != null && mapFactsT != null)
            {
                mAmountsForBuilding = AccessTools.DeclaredMethod(modelT, "AmountsFor",
                    new[] { typeof(Building), placeT, mapFactsT, typeof(int), typeof(int) });
                if (amountsT != null)
                {
                    mEditedBuilding = AccessTools.DeclaredMethod(modelT, "Edited",
                        new[] { typeof(Building), placeT, mapFactsT, amountsT });
                    mEditedCell = AccessTools.DeclaredMethod(modelT, "EditedCell",
                        new[] { typeof(Map), typeof(IntVec3), placeT, mapFactsT, amountsT, typeof(ThingDef) });
                }
                mAmountsForBridge = AccessTools.DeclaredMethod(modelT, "AmountsForBridge",
                    new[] { typeof(Map), typeof(IntVec3), placeT, mapFactsT, typeof(int) });
            }

            var cleanLedgerT = AccessTools.TypeByName("Weathering.Core.CleanLedger");
            if (cleanLedgerT != null)
                mCleanLedgerSet = AccessTools.DeclaredMethod(cleanLedgerT, "Set", new[] { typeof(int), typeof(int) });

            var benchUseT = AccessTools.TypeByName("Weathering.Upkeep.BenchUse");
            if (benchUseT != null && cleanLedgerT != null)
            {
                mBenchUseStep = AccessTools.DeclaredMethod(benchUseT, "Step",
                    new[] { typeof(Map), cleanLedgerT, typeof(int).MakeByRefType(), typeof(int) });
                fBenchUseEnabled = AccessTools.DeclaredField(benchUseT, "Enabled");
                fBenchUseLooks = AccessTools.DeclaredField(benchUseT, "Looks");
                fBenchUseMoved = AccessTools.DeclaredField(benchUseT, "Moved");
            }

            var useRuleT = AccessTools.TypeByName("Weathering.Core.UseRule");
            if (useRuleT != null)
            {
                mUseRuleDue = AccessTools.DeclaredMethod(useRuleT, "Due", new[] { typeof(int), typeof(int) });
                mUseRuleCounted = AccessTools.DeclaredMethod(useRuleT, "Counted", new[] { typeof(int), typeof(int) });
                mUseRuleAdvance = AccessTools.DeclaredMethod(useRuleT, "Advance", new[] { typeof(int), typeof(int), typeof(int) });
            }

            var useFactsT = AccessTools.TypeByName("Weathering.Sources.UseFacts");
            if (useFactsT != null)
            {
                fUseFactsForced = AccessTools.DeclaredField(useFactsT, "Forced");
                mUseFactsInUse = AccessTools.DeclaredMethod(useFactsT, "InUse", new[] { typeof(Map), typeof(List<Building>) });
                mUseFactsBenchOf = AccessTools.DeclaredMethod(useFactsT, "BenchOf", new[] { typeof(Pawn) });
            }

            var effectsSwitchT = AccessTools.TypeByName("Weathering.Effects.EffectsSwitch");
            if (effectsSwitchT != null)
            {
                mEffectsFrame = AccessTools.DeclaredMethod(effectsSwitchT, "Frame", new[] { typeof(Map) });
                mEffectsRecount = AccessTools.DeclaredMethod(effectsSwitchT, "Recount", new[] { typeof(Map) });
                fEffectsHung = AccessTools.DeclaredField(effectsSwitchT, "Hung");
                fEffectsSeenBy = AccessTools.DeclaredField(effectsSwitchT, "seenBy");
            }

            var effectTuningT = AccessTools.TypeByName("Weathering.Core.EffectTuning");
            if (effectTuningT != null)
            {
                pEffectTuningRooms = AccessTools.Property(effectTuningT, "Rooms");
                fEffectBeautyStrength = AccessTools.DeclaredField(effectTuningT, "beautyStrength");
                fEffectCleanStrength = AccessTools.DeclaredField(effectTuningT, "cleanStrength");
            }

            var modT = AccessTools.TypeByName("Weathering.Host.WeatheringMod");
            if (modT != null)
            {
                fFloorsSeen = AccessTools.DeclaredField(modT, "floorsSeen");
                mPrepareFloors = AccessTools.DeclaredMethod(modT, "PrepareFloors", Type.EmptyTypes);
            }

            var noticeWinT = AccessTools.TypeByName("Weathering.Host.NoticeWindow");
            fNoticeWindowSettings = noticeWinT == null ? null : AccessTools.DeclaredField(noticeWinT, "settings");

            var settingsT = AccessTools.TypeByName("Weathering.Host.WeatheringSettings");
            if (settingsT != null)
            {
                var list = new List<FieldInfo>(SimSettingsFieldNames.Length);
                for (int i = 0; i < SimSettingsFieldNames.Length; i++)
                {
                    var fi = AccessTools.DeclaredField(settingsT, SimSettingsFieldNames[i]);
                    if (fi != null) list.Add(fi);
                }
                simSettingsFields = list.ToArray();
            }

            var noticesT = AccessTools.TypeByName("Weathering.Host.Notices");
            mNoticesStartNow = noticesT == null ? null : AccessTools.DeclaredMethod(noticesT, "StartNow", Type.EmptyTypes);

            var menuEditsT = AccessTools.TypeByName("Weathering.DevMenu.MenuEdits");
            if (menuEditsT != null)
            {
                mMenuEditsChange = AccessTools.DeclaredMethod(menuEditsT, "Change", new[] { typeof(Map), typeof(CellRect), typeof(int), typeof(int), typeof(string) });
                mMenuEditsAge = AccessTools.DeclaredMethod(menuEditsT, "Age", new[] { typeof(Map), typeof(CellRect), typeof(int) });
                mMenuEditsUndo = AccessTools.DeclaredMethod(menuEditsT, "Undo", new[] { typeof(Map) });
            }

            var wgT = AccessTools.TypeByName("Weathering.Upkeep.WorkGiver_RestoreAppearance");
            fWorkGiverRuns = wgT == null ? null : AccessTools.DeclaredField(wgT, "runs");

            var jdT = AccessTools.TypeByName("Weathering.Upkeep.JobDriver_RestoreAppearance");
            if (jdT != null)
            {
                fJobDriverWorking = AccessTools.DeclaredField(jdT, "working");
                fJobDriverWorkingCells = AccessTools.DeclaredField(jdT, "workingCells");
            }

            var gcT = AccessTools.TypeByName("Weathering.Upkeep.GameComponent_WeatheringUpkeep");
            fGameCompLast = gcT == null ? null : AccessTools.DeclaredField(gcT, "last");

            var editsT = AccessTools.TypeByName("Weathering.Model.Edits");
            if (editsT != null)
            {
                fEditsLastMap = AccessTools.DeclaredField(editsT, "lastMap");
                fEditsLast = AccessTools.DeclaredField(editsT, "last");
                fEditsHeld = AccessTools.DeclaredField(editsT, "held");
                mEditsMapGone = AccessTools.DeclaredMethod(editsT, "MapGone", new[] { typeof(Map) });
            }
        }

        private static void InstallPatches()
        {
            var me = typeof(FieldV2Weathering);

            // 1. SyncMethods for user/dev actions
            MP.RegisterSyncMethod(me, nameof(SyncStartNow));
            MP.RegisterSyncMethod(me, nameof(SyncResetMap)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(me, nameof(SyncMenuEditsChange)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(me, nameof(SyncMenuEditsAge)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(me, nameof(SyncMenuEditsUndo)).CancelIfAnyArgNull();

            // 2. MapComponentUpdate -> UI/visual only in MP; MapComponentUtility.MapComponentTick -> deterministic sim
            Track2SMF.Patch(AccessTools.DeclaredMethod(upkeepType, "MapComponentUpdate", Type.EmptyTypes),
                me, prefix: nameof(PreMapComponentUpdate), prefixPriority: Priority.First, label: "Weathering MapComponentUpdate");

            Track2SMF.Patch(AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick), new[] { typeof(Map) }),
                me, postfix: nameof(PostMapComponentTick), label: "Weathering MapComponentUtility.MapComponentTick");

            // Prevent render/UI-time PastAt from mutating roomsSeen or pasts when MP.InInterface is true
            if (mRoomsMayHaveChanged != null)
                Track2SMF.Patch(mRoomsMayHaveChanged, me, prefix: nameof(BlockInMpInterface), prefixPriority: Priority.First, label: "Weathering RoomsMayHaveChanged");
            if (mPastsLook != null)
                Track2SMF.Patch(mPastsLook, me, prefix: nameof(BlockInMpInterface), prefixPriority: Priority.First, label: "Weathering PlacePasts.Look");

            // 3. Disable camera/render-cache driven AutoRestore.Step & StepCells in MP
            var autoRestoreT = AccessTools.TypeByName("Weathering.Upkeep.AutoRestore");
            if (autoRestoreT != null)
            {
                Track2SMF.Patch(AccessTools.DeclaredMethod(autoRestoreT, "Step"),
                    me, prefix: nameof(BlockInMp), prefixPriority: Priority.First, label: "Weathering AutoRestore.Step");
                Track2SMF.Patch(AccessTools.DeclaredMethod(autoRestoreT, "StepCells"),
                    me, prefix: nameof(BlockInMp), prefixPriority: Priority.First, label: "Weathering AutoRestore.StepCells");
            }

            // 4. Multifaction-safe deterministic UseFacts.InUse + driver-independent BenchUse.Step
            if (mUseFactsInUse != null)
                Track2SMF.Patch(mUseFactsInUse, me, prefix: nameof(PreUseFactsInUse), prefixPriority: Priority.First, label: "Weathering UseFacts.InUse");

            if (mBenchUseStep != null)
                Track2SMF.Patch(mBenchUseStep, me, prefix: nameof(PreBenchUseStep), prefixPriority: Priority.First, label: "Weathering BenchUse.Step");

            // 4b. Sim-only EffectsSwitch.Frame in MP (ignore visual-only Tuning.Version bumps on one PC)
            if (mEffectsFrame != null)
                Track2SMF.Patch(mEffectsFrame, me, prefix: nameof(PreEffectsSwitchFrame), prefixPriority: Priority.First, label: "Weathering EffectsSwitch.Frame");

            // 4c. Scribe PlacePasts.seen/Unsettled, cursor state, roomsSeen, and useLooked on mid-session join
            Track2SMF.Patch(AccessTools.DeclaredMethod(upkeepType, "ExposeData", Type.EmptyTypes),
                me, postfix: nameof(PostUpkeepExposeData), label: "Weathering MapComponent_WeatheringUpkeep.ExposeData");

            // 5. Deterministic JobDriver_RestoreAppearance.DrawnOn (no ShownOf/FloorShownAt render cache)
            Track2SMF.Patch(AccessTools.DeclaredMethod("Weathering.Upkeep.JobDriver_RestoreAppearance:DrawnOn",
                new[] { typeof(Map), typeof(bool), typeof(IntVec3), typeof(Thing) }),
                me, prefix: nameof(PreDrawnOn), prefixPriority: Priority.First, label: "Weathering DrawnOn");

            // 6. Designator_RestoreAppearance sync-safe checks (skip render-cache Marked/MarkedCells when executing sync command)
            var desT = AccessTools.TypeByName("Weathering.Upkeep.Designator_RestoreAppearance");
            if (desT != null)
            {
                Track2SMF.Patch(AccessTools.DeclaredMethod(desT, "CanDesignateThing", new[] { typeof(Thing) }),
                    me, prefix: nameof(PreCanDesignateThing), prefixPriority: Priority.First, label: "Weathering CanDesignateThing");
                Track2SMF.Patch(AccessTools.DeclaredMethod(desT, "CanDesignateGround", new[] { typeof(Map), typeof(IntVec3) }),
                    me, prefix: nameof(PreCanDesignateGround), prefixPriority: Priority.First, label: "Weathering CanDesignateGround");
            }

            // 7. Block Host-only save mutations, Notices.Frame popup, and camera-gated NoteStripped
            Track2SMF.Patch(AccessTools.DeclaredMethod(upkeepType, "EndRestoreJobs", Type.EmptyTypes),
                me, prefix: nameof(BlockInMp), prefixPriority: Priority.First, label: "Weathering EndRestoreJobs");
            Track2SMF.Patch(AccessTools.DeclaredMethod(upkeepType, "LookBeforeSaving", Type.EmptyTypes),
                me, prefix: nameof(BlockInMp), prefixPriority: Priority.First, label: "Weathering LookBeforeSaving");
            Track2SMF.Patch(AccessTools.DeclaredMethod(upkeepType, "NoteStripped", new[] { typeof(Thing) }),
                me, prefix: nameof(BlockInMp), prefixPriority: Priority.First, label: "Weathering NoteStripped");
            Track2SMF.Patch(AccessTools.DeclaredMethod("Weathering.Host.Notices:Frame", Type.EmptyTypes),
                me, prefix: nameof(BlockInMp), prefixPriority: Priority.First, label: "Weathering Notices.Frame");

            // 8. Sync ResetAll & MenuEdits entry points
            if (mNoticesStartNow != null)
                Track2SMF.Patch(mNoticesStartNow, me, prefix: nameof(PreNoticesStartNow), prefixPriority: Priority.First, label: "Weathering Notices.StartNow");
            Track2SMF.Patch(AccessTools.DeclaredMethod("Weathering.Host.SettingsWindow:ResetMap", new[] { typeof(Map), typeof(bool) }),
                me, prefix: nameof(PreSettingsResetMap), prefixPriority: Priority.First, label: "Weathering SettingsWindow.ResetMap");
            if (mMenuEditsChange != null)
                Track2SMF.Patch(mMenuEditsChange, me, prefix: nameof(PreMenuEditsChange), prefixPriority: Priority.First, label: "Weathering MenuEdits.Change");
            if (mMenuEditsAge != null)
                Track2SMF.Patch(mMenuEditsAge, me, prefix: nameof(PreMenuEditsAge), prefixPriority: Priority.First, label: "Weathering MenuEdits.Age");
            if (mMenuEditsUndo != null)
                Track2SMF.Patch(mMenuEditsUndo, me, prefix: nameof(PreMenuEditsUndo), prefixPriority: Priority.First, label: "Weathering MenuEdits.Undo");

            // 9. Lock sim-affecting WeatheringSettings in SettingsWindow / NoticeWindow / ExcludeWindow during MP
            //    and freeze AutoDesignation/AutoCellDesignation.designateCancelable = true in MP
            Track2SMF.Patch(AccessTools.DeclaredMethod("Weathering.Host.SettingsWindow:Draw"),
                me, prefix: nameof(PreSettingsDraw), finalizer: nameof(FinSettingsRestore), label: "Weathering SettingsWindow.Draw");
            Track2SMF.Patch(AccessTools.DeclaredMethod("Weathering.Host.NoticeWindow:DoWindowContents", new[] { typeof(Rect) }),
                me, prefix: nameof(PreNoticeWindowDraw), finalizer: nameof(FinSettingsRestore), label: "Weathering NoticeWindow.DoWindowContents");
            Track2SMF.Patch(AccessTools.DeclaredMethod("Weathering.Host.WeatheringMod:Apply", new[] { typeof(string) }),
                me, prefix: nameof(PreWeatheringModApply), prefixPriority: Priority.First, label: "Weathering WeatheringMod.Apply");
            Track2SMF.Patch(AccessTools.DeclaredMethod("Weathering.Host.ExcludeWindow:Apply", Type.EmptyTypes),
                me, prefix: nameof(BlockInMp), prefixPriority: Priority.First, label: "Weathering ExcludeWindow.Apply");
            if (mAutoLookKeep != null)
                Track2SMF.Patch(mAutoLookKeep, me, postfix: nameof(PostAutoLookKeep), label: "Weathering AutoLook.Keep");
        }

        private static bool BlockInMp() => !MP.IsInMultiplayer;

        private static bool BlockInMpInterface() => !(MP.IsInMultiplayer && MP.InInterface);

        private static bool PreMapComponentUpdate(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (__instance == null || __instance.map != Find.CurrentMap)
                return false;

            try
            {
                var zone = fZone?.GetValue(__instance);
                if (zone != null)
                    mZoneUpdate?.Invoke(zone, null);
            }
            catch { }

            try { mRestoreGizmoKeep?.Invoke(null, null); } catch { }

            try
            {
                mAutoLookKeep?.Invoke(null, null);
                FreezeCancelableInMp();
            }
            catch { }

            try
            {
                if (fFloorsSeen != null && mPrepareFloors != null && fTuningCurrent != null && fTuningEnabled != null && fTuningFloorSeams != null)
                {
                    if (!(bool)fFloorsSeen.GetValue(null))
                    {
                        var cur = fTuningCurrent.GetValue(null);
                        if (cur != null && (bool)fTuningEnabled.GetValue(cur) && (bool)fTuningFloorSeams.GetValue(cur))
                            mPrepareFloors.Invoke(null, null);
                    }
                }
            }
            catch { }

            return false;
        }

        private static void PostMapComponentTick(Map map)
        {
            if (!MP.IsInMultiplayer || map == null || mUpkeepFor == null)
                return;

            var comp = mUpkeepFor.Invoke(null, new object[] { map });
            if (comp == null)
                return;

            // 1. BindChunks once deterministically
            try
            {
                if (fChunksBound != null && fGeneratedHere != null && mBindChunks != null)
                {
                    if (!(bool)fChunksBound.GetValue(comp) && !(bool)fGeneratedHere.GetValue(comp))
                        mBindChunks.Invoke(comp, null);
                }
            }
            catch (Exception ex)
            {
                fChunksBound?.SetValue(comp, true);
                Log.ErrorOnce(Tag + "BindChunks failed: " + ex, 1465390001);
            }

            // 2. Deterministic fixed-budget LookAtPlaces (zero Meter.Ms wall-clock!)
            try
            {
                StepLookAtPlacesDeterministic(comp, map);
            }
            catch (Exception ex)
            {
                var pasts = fPasts?.GetValue(comp);
                if (pasts != null) fPastsUnsettled?.SetValue(pasts, false);
                fPastLookedTick?.SetValue(comp, Find.TickManager?.TicksGame ?? 0);
                Log.ErrorOnce(Tag + "Deterministic LookAtPlaces failed: " + ex, 1465390002);
            }

            // 3. Deterministic BenchUse.Step (via LookAtUse -> UseFacts.InUse multifaction prefix)
            try
            {
                mLookAtUse?.Invoke(comp, new object[] { Find.TickManager?.TicksGame ?? 0 });
            }
            catch (Exception ex)
            {
                Log.ErrorOnce(Tag + "LookAtUse failed: " + ex, 1465390003);
            }

            // 4. EffectsSwitch.Frame on EVERY map (not just Find.CurrentMap)
            try
            {
                mEffectsFrame?.Invoke(null, new object[] { map });
            }
            catch (Exception ex)
            {
                Log.ErrorOnce(Tag + "EffectsSwitch.Frame failed: " + ex, 1465390004);
            }
        }

        private static void StepLookAtPlacesDeterministic(object comp, Map map)
        {
            if (fPasts == null || mPastsSize == null || mPastsLook == null || fPastsUnsettled == null || mStateOf == null)
                return;

            var cellIndices = map.cellIndices;
            int numGridCells = cellIndices.NumGridCells;
            if (numGridCells <= 0)
                return;

            var pasts = fPasts.GetValue(comp);
            if (pasts == null)
                return;

            mPastsSize.Invoke(pasts, new object[] { numGridCells });
            mRoomsMayHaveChanged?.Invoke(comp, null);

            int ticksGame = Find.TickManager?.TicksGame ?? 0;
            bool unsettled = (bool)fPastsUnsettled.GetValue(pasts);
            if (!unsettled)
            {
                int pastLookedTick = (int)fPastLookedTick.GetValue(comp);
                if (pastLookedTick != int.MinValue && ticksGame - pastLookedTick < 60000 && ticksGame >= pastLookedTick)
                    return;
                fPastsUnsettled.SetValue(pasts, true);
            }

            int cursor = (int)fPastCursor.GetValue(comp);
            int pastEvents = (int)fPastEvents.GetValue(comp);
            if (cursor <= 0 || cursor >= numGridCells)
            {
                cursor = 0;
                fPastLookFrom.SetValue(comp, pastEvents);
            }

            int end = Math.Min(numGridCells, cursor + LookAtPlacesCellsPerTick);
            var lookArgs = new object[3];
            var stateArgs = new object[2];
            stateArgs[0] = map;
            lookArgs[2] = ticksGame;

            while (cursor < end)
            {
                stateArgs[1] = cellIndices.IndexToCell(cursor);
                byte state = (byte)mStateOf.Invoke(null, stateArgs);
                lookArgs[0] = cursor;
                lookArgs[1] = state;
                mPastsLook.Invoke(pasts, lookArgs);
                cursor++;
            }

            if (cursor >= numGridCells)
            {
                fPastCursor.SetValue(comp, 0);
                fPastLookedTick.SetValue(comp, ticksGame);
                if (fLooksDone != null)
                    fLooksDone.SetValue(null, (int)fLooksDone.GetValue(null) + 1);
                int lookFrom = (int)fPastLookFrom.GetValue(comp);
                if ((int)fPastEvents.GetValue(comp) == lookFrom)
                    fPastsUnsettled.SetValue(pasts, false);
            }
            else
            {
                fPastCursor.SetValue(comp, cursor);
            }
        }

        private static bool PreUseFactsInUse(Map map, List<Building> into)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (into == null)
                return false;

            var forced = fUseFactsForced?.GetValue(null) as List<Building>;
            if (forced != null)
            {
                for (int i = 0; i < forced.Count; i++)
                {
                    if (forced[i] != null && forced[i].Spawned && forced[i].Map == map)
                        into.Add(forced[i]);
                }
                into.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
                return false;
            }

            if (map == null || map.mapPawns == null || mUseFactsBenchOf == null)
                return false;

            var factions = Track2SMF.RealPlayerFactions();
            var seenIds = new HashSet<int>();
            var args = new object[1];
            for (int f = 0; f < factions.Count; f++)
            {
                var pawns = map.mapPawns.SpawnedPawnsInFaction(factions[f]);
                if (pawns == null) continue;
                for (int i = 0; i < pawns.Count; i++)
                {
                    args[0] = pawns[i];
                    if (mUseFactsBenchOf.Invoke(null, args) is Building b && seenIds.Add(b.thingIDNumber))
                        into.Add(b);
                }
            }
            into.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            return false;
        }

        private static bool PreBenchUseStep(Map map, object ledger, ref int last, int now)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (fBenchUseEnabled == null || !(bool)fBenchUseEnabled.GetValue(null))
            {
                last = -1;
                return false;
            }
            if (mUseRuleDue == null || mUseRuleCounted == null || mUseRuleAdvance == null
                || mUseFactsInUse == null || mMapFactsRead == null || mMapFactsSpawnTick == null
                || mMapFactsPlacedWithMap == null || mCleanLedgerSet == null || ledger == null || map == null)
                return false;

            if (!(bool)mUseRuleDue.Invoke(null, new object[] { now, last }))
                return false;

            int counted = (int)mUseRuleCounted.Invoke(null, new object[] { now, last });
            last = now;
            if (counted <= 0)
                return false;

            mpBenchFound.Clear();
            try
            {
                mUseFactsInUse.Invoke(null, new object[] { map, mpBenchFound });
                if (fBenchUseLooks != null)
                    fBenchUseLooks.SetValue(null, (int)fBenchUseLooks.GetValue(null) + 1);
                if (mpBenchFound.Count == 0)
                    return false;

                // Read MapFacts directly instead of MapDrawLayer_WeatheringDriver.For(map)?.Now().facts so
                // unviewed maps and headless clients never skip ledger.Set or diverge on BuildCreationIndex.
                var mapFacts = mMapFactsRead.Invoke(null, new object[] { map });
                if (mapFacts == null)
                    return false;

                var spawnArgs = new object[1];
                var placedArgs = new object[2];
                var advArgs = new object[3];
                var setArgs = new object[2];
                advArgs[1] = now;
                advArgs[2] = counted;

                for (int i = 0; i < mpBenchFound.Count; i++)
                {
                    var building = mpBenchFound[i];
                    if (building == null) continue;
                    spawnArgs[0] = building;
                    int spawnTick = (int)mMapFactsSpawnTick.Invoke(mapFacts, spawnArgs);
                    placedArgs[0] = building;
                    placedArgs[1] = spawnTick;
                    if (!(bool)mMapFactsPlacedWithMap.Invoke(mapFacts, placedArgs))
                    {
                        advArgs[0] = spawnTick;
                        int nextTick = (int)mUseRuleAdvance.Invoke(null, advArgs);
                        if (nextTick > spawnTick && nextTick >= 0)
                        {
                            setArgs[0] = building.thingIDNumber;
                            setArgs[1] = nextTick;
                            mCleanLedgerSet.Invoke(ledger, setArgs);
                            if (fBenchUseMoved != null)
                                fBenchUseMoved.SetValue(null, (int)fBenchUseMoved.GetValue(null) + 1);
                        }
                    }
                }
            }
            finally
            {
                mpBenchFound.Clear();
            }
            return false;
        }

        private static bool PreEffectsSwitchFrame(Map map)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (map == null || pEffectTuningRooms == null || fEffectsHung == null
                || mAmountTableEpochNow == null || fEffectBeautyStrength == null || fEffectCleanStrength == null)
                return false;

            if (!(bool)pEffectTuningRooms.GetValue(null))
                return false;

            if (fEffectsHung.GetValue(null) is not IList hung || hung.Count == 0)
                return false;

            // Track only sim-relevant fields (epoch, beautyStrength, cleanStrength), ignoring Tuning.Version
            // so local visual tweaks or Redraw on one PC never call Room.Notify_BedTypeChanged().
            int epoch = (int)mAmountTableEpochNow.Invoke(null, null);
            float beauty = (float)fEffectBeautyStrength.GetValue(null);
            float clean = (float)fEffectCleanStrength.GetValue(null);
            var cur = (epoch, beauty, clean);

            bool hadPrev = mpEffectsSeenBy.TryGetValue(map.uniqueID, out var prev);
            if (!hadPrev || prev.epoch != cur.epoch || prev.beauty != cur.beauty || prev.clean != cur.clean)
            {
                mpEffectsSeenBy[map.uniqueID] = cur;
                if (hadPrev)
                    mEffectsRecount?.Invoke(null, new object[] { map });
            }
            return false;
        }

        private static void PostUpkeepExposeData(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;

            var pasts = fPasts?.GetValue(__instance);
            bool hasMpState = Scribe.mode == LoadSaveMode.Saving;
            byte[] seen = null;
            bool unsettled = true;

            if (pasts != null && Scribe.mode == LoadSaveMode.Saving)
            {
                seen = fPastsSeen?.GetValue(pasts) as byte[];
                if (fPastsUnsettled != null)
                    unsettled = (bool)fPastsUnsettled.GetValue(pasts);
            }

            int pastCursor = fPastCursor != null ? (int)fPastCursor.GetValue(__instance) : 0;
            int pastEvents = fPastEvents != null ? (int)fPastEvents.GetValue(__instance) : 0;
            int pastLookFrom = fPastLookFrom != null ? (int)fPastLookFrom.GetValue(__instance) : 0;
            int pastLookedTick = fPastLookedTick != null ? (int)fPastLookedTick.GetValue(__instance) : int.MinValue;
            int roomsSeen = fRoomsSeen != null ? (int)fRoomsSeen.GetValue(__instance) : -1;
            int useLooked = fUseLooked != null ? (int)fUseLooked.GetValue(__instance) : -1;

            Scribe_Values.Look(ref hasMpState, "mp_weatheringHasMpState", false);
            if (Scribe.mode != LoadSaveMode.Saving || seen != null)
                DataExposeUtility.LookByteArray(ref seen, "mp_weatheringPastsSeen");
            Scribe_Values.Look(ref unsettled, "mp_weatheringPastsUnsettled", true);
            Scribe_Values.Look(ref pastCursor, "mp_weatheringPastCursor", 0);
            Scribe_Values.Look(ref pastEvents, "mp_weatheringPastEvents", 0);
            Scribe_Values.Look(ref pastLookFrom, "mp_weatheringPastLookFrom", 0);
            Scribe_Values.Look(ref pastLookedTick, "mp_weatheringPastLookedTick", int.MinValue);
            Scribe_Values.Look(ref roomsSeen, "mp_weatheringRoomsSeen", -1);
            Scribe_Values.Look(ref useLooked, "mp_weatheringUseLooked", -1);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                if (hasMpState)
                {
                    if (pasts != null)
                    {
                        if (seen != null && __instance.map != null && seen.Length == __instance.map.cellIndices.NumGridCells)
                            fPastsSeen?.SetValue(pasts, seen);
                        fPastsUnsettled?.SetValue(pasts, unsettled);
                    }
                    fPastCursor?.SetValue(__instance, pastCursor);
                    fPastEvents?.SetValue(__instance, pastEvents);
                    fPastLookFrom?.SetValue(__instance, pastLookFrom);
                    fPastLookedTick?.SetValue(__instance, pastLookedTick);
                    fRoomsSeen?.SetValue(__instance, roomsSeen);
                    fUseLooked?.SetValue(__instance, useLooked);
                }
            }
        }

        private static byte ComputeDeterministicDrawn(Map map, bool onCell, IntVec3 cell, Thing thing)
        {
            if (map == null || mAutoRuleDrawn == null || fTuningCurrent == null || fTuningKeepIvy == null
                || fTuningUpdateDays == null || mPeriodTicks == null || mEpoch == null || mEpochTick == null
                || mMapFactsRead == null || mPlaceOf == null)
                return 0;

            var tuning = fTuningCurrent.GetValue(null);
            if (tuning == null)
                return 0;

            bool keepIvy = (bool)fTuningKeepIvy.GetValue(tuning);
            float updateDays = (float)fTuningUpdateDays.GetValue(tuning);
            int period = (int)mPeriodTicks.Invoke(null, new object[] { updateDays });
            int epoch = (int)mEpoch.Invoke(null, new object[] { Find.TickManager?.TicksGame ?? 0, period });
            int epochTick = (int)mEpochTick.Invoke(null, new object[] { epoch, period });
            var facts = mMapFactsRead.Invoke(null, new object[] { map });
            if (facts == null)
                return 0;

            if (onCell)
            {
                if (!cell.InBounds(map) || mAmountsForBridge == null)
                    return 0;

                var place = mPlaceOf.Invoke(null, new object[] { map, cell });
                var amounts = mAmountsForBridge.Invoke(null, new object[] { map, cell, place, facts, epochTick });
                if (mEditedCell != null)
                    amounts = mEditedCell.Invoke(null, new object[] { map, cell, place, facts, amounts, null });
                return (byte)mAutoRuleDrawn.Invoke(null, new object[] { amounts, keepIvy });
            }

            if (thing is Building b && b.Spawned && b.Map == map && mAmountsForBuilding != null)
            {
                if (mKindOf != null && Convert.ToInt32(mKindOf.Invoke(null, new object[] { b.def })) == 0)
                    return 0;

                // Compute directly via WeatheringModel (bypassing AmountTable UI cache completely).
                var place = mPlaceOf.Invoke(null, new object[] { map, b.Position });
                var amounts = mAmountsForBuilding.Invoke(null, new object[] { b, place, facts, epochTick, -1 });
                if (mEditedBuilding != null)
                    amounts = mEditedBuilding.Invoke(null, new object[] { b, place, facts, amounts });
                return (byte)mAutoRuleDrawn.Invoke(null, new object[] { amounts, keepIvy });
            }
            return 0;
        }

        private static bool PreDrawnOn(Map map, bool onCell, IntVec3 cell, Thing thing, ref byte __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            try
            {
                __result = ComputeDeterministicDrawn(map, onCell, cell, thing);
            }
            catch (Exception ex)
            {
                Log.ErrorOnce(Tag + "Deterministic DrawnOn fallback triggered: " + ex, 1465390005);
                __result = 0;
            }
            return false;
        }

        private static bool PreCanDesignateThing(Designator __instance, Thing t, ref AcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;

            bool enabled = fUpkeepEnabled != null && (bool)fUpkeepEnabled.GetValue(null);
            var building = t as Building;
            Map map = __instance?.Map;
            var desDef = pDesignation?.GetValue(null) as DesignationDef;

            if (!enabled || building == null || map == null || desDef == null || !building.Spawned || building.Map != map)
            {
                __result = false;
                return false;
            }
            if (building.Position.Fogged(map))
            {
                __result = false;
                return false;
            }
            if (mKindOf != null && Convert.ToInt32(mKindOf.Invoke(null, new object[] { building.def })) == 0)
            {
                __result = false;
                return false;
            }
            if (map.designationManager.DesignationOn(building, desDef) != null)
            {
                __result = false;
                return false;
            }
            // Match Weathering's visible-mark threshold (>= 4) deterministically without touching render cache.
            __result = ComputeDeterministicDrawn(map, false, building.Position, building) >= 4;
            return false;
        }

        private static bool PreCanDesignateGround(Map map, IntVec3 c, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;

            bool enabled = fUpkeepEnabled != null && (bool)fUpkeepEnabled.GetValue(null);
            var bridgeDef = pBridgeDesignation?.GetValue(null) as DesignationDef;
            if (!enabled || bridgeDef == null || map == null || !c.InBounds(map) || c.Fogged(map))
            {
                __result = false;
                return false;
            }
            if (mRestorable == null || !(bool)mRestorable.Invoke(null, new object[] { map, c }))
            {
                __result = false;
                return false;
            }
            if (map.designationManager.DesignationAt(c, bridgeDef) != null)
            {
                __result = false;
                return false;
            }
            __result = ComputeDeterministicDrawn(map, true, c, null) >= 4;
            return false;
        }

        private static bool PreNoticesStartNow()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            SyncStartNow();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncStartNow()
        {
            mNoticesStartNow?.Invoke(null, null);
        }

        private static bool PreSettingsResetMap(Map map, bool ownedOnly)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (map != null)
                SyncResetMap(map, ownedOnly);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncResetMap(Map map, bool ownedOnly)
        {
            if (map == null || mUpkeepFor == null || mResetAll == null)
                return;
            var comp = mUpkeepFor.Invoke(null, new object[] { map });
            if (comp == null)
                return;
            int count = (int)mResetAll.Invoke(comp, new object[] { ownedOnly });
            Messages.Message("WX_ResetMapDone".Translate(count.ToString()), MessageTypeDefOf.TaskCompletion, historical: false);
        }

        private static bool PreMenuEditsChange(Map map, CellRect area, int channel, int step, string what)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (map != null)
                SyncMenuEditsChange(map, area.minX, area.minZ, area.maxX, area.maxZ, channel, step, what ?? string.Empty);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncMenuEditsChange(Map map, int minX, int minZ, int maxX, int maxZ, int channel, int step, string what)
        {
            if (map == null || mMenuEditsChange == null)
                return;
            var rect = new CellRect(minX, minZ, maxX - minX + 1, maxZ - minZ + 1);
            mMenuEditsChange.Invoke(null, new object[] { map, rect, channel, step, what });
        }

        private static bool PreMenuEditsAge(Map map, CellRect area, int ticks)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (map != null)
                SyncMenuEditsAge(map, area.minX, area.minZ, area.maxX, area.maxZ, ticks);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncMenuEditsAge(Map map, int minX, int minZ, int maxX, int maxZ, int ticks)
        {
            if (map == null || mMenuEditsAge == null)
                return;
            var rect = new CellRect(minX, minZ, maxX - minX + 1, maxZ - minZ + 1);
            mMenuEditsAge.Invoke(null, new object[] { map, rect, ticks });
        }

        private static bool PreMenuEditsUndo(Map map, ref int __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (map != null)
                SyncMenuEditsUndo(map);
            __result = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncMenuEditsUndo(Map map)
        {
            if (map == null || mMenuEditsUndo == null)
                return;
            mMenuEditsUndo.Invoke(null, new object[] { map });
        }

        private static void SnapshotSettings(object settingsObj)
        {
            if (settingsObj == null || simSettingsFields == null || simSettingsFields.Length == 0)
                return;
            var snap = new object[simSettingsFields.Length];
            for (int i = 0; i < simSettingsFields.Length; i++)
            {
                var v = simSettingsFields[i].GetValue(settingsObj);
                snap[i] = v is float[] arr ? (float[])arr.Clone() : v;
            }
            activeSettingsTarget = settingsObj;
            activeSettingsSnapshot = snap;
        }

        private static void RestoreSettingsSnapshot()
        {
            var settingsObj = activeSettingsTarget;
            var snap = activeSettingsSnapshot;
            if (settingsObj == null || snap == null || simSettingsFields == null)
                return;
            for (int i = 0; i < simSettingsFields.Length && i < snap.Length; i++)
            {
                var v = snap[i];
                simSettingsFields[i].SetValue(settingsObj, v is float[] arr ? (float[])arr.Clone() : v);
            }
        }

        private static void PreSettingsDraw(object s, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || s == null || activeSettingsSnapshot != null)
                return;
            SnapshotSettings(s);
            __state = true;
        }

        private static void PreNoticeWindowDraw(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null || activeSettingsSnapshot != null || fNoticeWindowSettings == null)
                return;
            var s = fNoticeWindowSettings.GetValue(__instance);
            if (s == null)
                return;
            SnapshotSettings(s);
            __state = true;
        }

        private static void PreWeatheringModApply(object __instance)
        {
            if (!MP.IsInMultiplayer || activeSettingsSnapshot == null)
                return;
            RestoreSettingsSnapshot();
        }

        private static Exception FinSettingsRestore(bool __state, Exception __exception)
        {
            if (__state)
            {
                try { RestoreSettingsSnapshot(); }
                finally
                {
                    activeSettingsSnapshot = null;
                    activeSettingsTarget = null;
                }
            }
            return __exception;
        }

        private static void PostAutoLookKeep() => FreezeCancelableInMp();

        private static void FreezeCancelableInMp()
        {
            if (!MP.IsInMultiplayer)
                return;
            if (pAutoDesignation?.GetValue(null) is DesignationDef autoDes)
                autoDes.designateCancelable = true;
            if (pAutoCellDesignation?.GetValue(null) is DesignationDef autoCellDes)
                autoCellDes.designateCancelable = true;
        }

        private static void ResetStaticCaches()
        {
            Track2SMF.ClearFieldCollection(fWorkGiverRuns);
            Track2SMF.ClearFieldCollection(fJobDriverWorking);
            Track2SMF.ClearFieldCollection(fJobDriverWorkingCells);
            Track2SMF.ClearFieldCollection(fEffectsSeenBy);
            mpEffectsSeenBy.Clear();
            mpBenchFound.Clear();

            try { fFlight?.SetValue(null, null); } catch { }
            try { fUpkeepLast?.SetValue(null, null); } catch { }
            try { fGameCompLast?.SetValue(null, null); } catch { }
            try { fAmountTableLastMap?.SetValue(null, null); } catch { }
            try { fAmountTableLast?.SetValue(null, null); } catch { }
            try { fAmountTableWorking?.SetValue(null, false); } catch { }

            try
            {
                if (mEditsMapGone != null && Find.Maps != null)
                {
                    for (int i = 0; i < Find.Maps.Count; i++)
                    {
                        if (Find.Maps[i] != null)
                            mEditsMapGone.Invoke(null, new object[] { Find.Maps[i] });
                    }
                }
            }
            catch { }
            try { fEditsLastMap?.SetValue(null, null); } catch { }
            try { fEditsLast?.SetValue(null, null); } catch { }
            try { fEditsHeld?.SetValue(null, 0); } catch { }
        }
    }

    [MpCompatFor("owlchemist.cherrypicker")]
    internal class FieldV2CherryPicker
    {
        private const string Tag = "[MPCompat - CherryPicker] ";
        private const string CherryPickerHarmonyId = "Owlchemist.CherryPicker";

        private static MethodInfo mSetup;
        private static FieldInfo fActualRemovedDefs;
        private static FieldInfo fAllRemovedDefs;

        public FieldV2CherryPicker(ModContentPack mod)
        {
            try
            {
                var utilT = AccessTools.TypeByName("CherryPicker.CherryPickerUtility");
                var settingsT = AccessTools.TypeByName("CherryPicker.ModSettings_CherryPicker");
                if (utilT == null)
                {
                    Log.Warning(Tag + "CherryPicker.CherryPickerUtility not found; skipped.");
                    return;
                }

                mSetup = AccessTools.DeclaredMethod(utilT, "Setup", new[] { typeof(bool) });
                fActualRemovedDefs = AccessTools.DeclaredField(utilT, "actualRemovedDefs");
                fAllRemovedDefs = settingsT == null ? null : AccessTools.DeclaredField(settingsT, "allRemovedDefs");

                var processList = AccessTools.DeclaredMethod(utilT, "ProcessList", Type.EmptyTypes);
                if (processList != null)
                {
                    MpCompat.harmony.Patch(
                        processList,
                        prefix: new HarmonyMethod(typeof(FieldV2CherryPicker), nameof(PreProcessList)) { priority = Priority.First });
                }
                else
                {
                    Log.Warning(Tag + "CherryPickerUtility.ProcessList not found.");
                }

                // Double-nest ExecuteWhenFinished so second pass runs AFTER StaticConstructorOnStartupUtility.CallAll() & atlas baking.
                LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.ExecuteWhenFinished(EnsureSecondPassDeterministic));
                Log.Message(Tag + "MP guards installed (block mid-session ProcessList, deterministic order, direct-connect second pass).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreProcessList()
        {
            if (MP.IsInMultiplayer)
            {
                Log.Warning(Tag + "Blocked CherryPickerUtility.ProcessList() during active multiplayer session to prevent DefDatabase divergence.");
                return false;
            }

            SortHashSetDeterministic(fActualRemovedDefs);
            SortHashSetDeterministic(fAllRemovedDefs);
            return true;
        }

        private static void SortHashSetDeterministic(FieldInfo field)
        {
            if (field?.GetValue(null) is not HashSet<string> set || set.Count <= 1)
                return;

            var sorted = set.OrderBy(s => s, StringComparer.Ordinal).ToList();
            set.Clear();
            for (int i = 0; i < sorted.Count; i++)
                set.Add(sorted[i]);
        }

        private static void EnsureSecondPassDeterministic()
        {
            try
            {
                if (mSetup == null)
                    return;

                var mainMenuOnGui = AccessTools.Method(typeof(MainMenuDrawer), nameof(MainMenuDrawer.MainMenuOnGUI));
                var patchInfo = mainMenuOnGui != null ? Harmony.GetPatchInfo(mainMenuOnGui) : null;
                bool pendingSecondPass = patchInfo?.Postfixes != null
                    && patchInfo.Postfixes.Any(p => string.Equals(p.owner, CherryPickerHarmonyId, StringComparison.Ordinal));

                if (!pendingSecondPass)
                    return;

                mSetup.Invoke(null, new object[] { true });
                MpCompat.harmony.Unpatch(mainMenuOnGui, HarmonyPatchType.Postfix, CherryPickerHarmonyId);
                Log.Message(Tag + "Executed second-pass CherryPickerUtility.Setup(true) before MainMenu for direct-connect parity.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "EnsureSecondPassDeterministic failed: " + ex);
            }
        }
    }

    // ReplaceLib (3417393194): Startup calls Utils.ProcessReplacerDefs() at boot, while Game_FinalizeInit_Patch
    // additionally runs Utils.ProcessRecipes() removing duplicate RecipeDefs only after a game starts/loads.
    // A client joining from MainMenu therefore has +10 RecipeDefs compared to an in-game host (RecipeDef: Count_Diff).
    // Run the idempotent, Game-independent ProcessReplacerDefs + ProcessRecipes pass once before MainMenu on every PC.
    [MpCompatFor("ferny.ReplaceLib")]
    internal class FieldV2ReplaceLib
    {
        private const string Tag = "[MPCompat - ReplaceLib] ";
        private static MethodInfo mProcessReplacerDefs;
        private static MethodInfo mProcessRecipes;

        public FieldV2ReplaceLib(ModContentPack mod)
        {
            try
            {
                var utilsT = AccessTools.TypeByName("ReplaceLib.Utils");
                if (utilsT == null)
                {
                    Log.Warning(Tag + "ReplaceLib.Utils not found; skipped.");
                    return;
                }

                mProcessReplacerDefs = AccessTools.DeclaredMethod(utilsT, "ProcessReplacerDefs", Type.EmptyTypes);
                mProcessRecipes = AccessTools.DeclaredMethod(utilsT, "ProcessRecipes", Type.EmptyTypes);
                if (mProcessRecipes == null)
                {
                    Log.Warning(Tag + "ReplaceLib.Utils.ProcessRecipes not found; skipped.");
                    return;
                }

                // Double-nest ExecuteWhenFinished so it runs after StaticConstructorOnStartup & CherryPicker second pass, before MainMenu.
                LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.ExecuteWhenFinished(RunPreMenuRecipeDedup));
                Log.Message(Tag + "Scheduled pre-MainMenu ReplaceLib.Utils.ProcessRecipes() for RecipeDef handshake parity.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void RunPreMenuRecipeDedup()
        {
            try
            {
                int before = DefDatabase<RecipeDef>.DefCount;
                mProcessReplacerDefs?.Invoke(null, null);
                mProcessRecipes?.Invoke(null, null);
                int after = DefDatabase<RecipeDef>.DefCount;
                Log.Message($"{Tag}Pre-MainMenu ProcessRecipes complete: RecipeDef count {before} -> {after} (removed {before - after}).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "RunPreMenuRecipeDedup failed: " + ex);
            }
        }
    }

    [MpCompatFor("m00nl1ght.geologicallandforms")]
    internal class FieldV2GeologicalLandforms
    {
        private const string Tag = "[MPCompat - GeologicalLandforms] ";

        private static FieldInfo fCtxDepth;
        private static FieldInfo fRockCacheTile;
        private static FieldInfo fRockCacheValue;

        public FieldV2GeologicalLandforms(ModContentPack mod)
        {
            // LunarLoader loads GeologicalLandforms.dll & GeologicalLandformsMod.dll dynamically; defer patching.
            LongEventHandler.ExecuteWhenFinished(InitLate);
        }

        private static void InitLate()
        {
            try
            {
                var atlasT = AccessTools.TypeByName("GeologicalLandforms.WorldTileGraphicAtlas");
                if (atlasT == null)
                {
                    Log.Warning(Tag + "GeologicalLandforms.WorldTileGraphicAtlas not found (Lunar component not loaded); skipped.");
                    return;
                }

                var me = typeof(FieldV2GeologicalLandforms);
                int patched = 0;

                // 1. WorldTileGraphicAtlas.Draw -> deterministic Rand.PushState(tile) / PopState()
                var atlasDraw = AccessTools.DeclaredMethod(atlasT, "Draw");
                if (Track2SMF.Patch(atlasDraw, me, prefix: nameof(PreAtlasDraw), finalizer: nameof(FinAtlasDraw),
                    prefixPriority: Priority.First, label: "GL WorldTileGraphicAtlas.Draw"))
                    patched++;

                // 2. Patch_RimWorld_CellFinder lazy unsaved caches -> empty in MP
                var cellFinderPatchT = AccessTools.TypeByName("GeologicalLandforms.Patches.Patch_RimWorld_CellFinder");
                if (cellFinderPatchT != null)
                {
                    if (Track2SMF.Patch(AccessTools.DeclaredMethod(cellFinderPatchT, "GetOrBuildEdgeCacheForMap", new[] { typeof(Map) }),
                        me, prefix: nameof(PreEdgeCache), prefixPriority: Priority.First, label: "GL GetOrBuildEdgeCacheForMap"))
                        patched++;
                    if (Track2SMF.Patch(AccessTools.DeclaredMethod(cellFinderPatchT, "GetOrBuildUnroofedCacheForMap", new[] { typeof(Map) }),
                        me, prefix: nameof(PreUnroofedCache), prefixPriority: Priority.First, label: "GL GetOrBuildUnroofedCacheForMap"))
                        patched++;
                }

                // 3. PlayerSelectingTileContext.ctxDepth around SettleInEmptyTileUtility.Settle & SettleInExistingMapUtility.Settle
                var ctxT = AccessTools.TypeByName("GeologicalLandforms.Patches.Patch_RimWorld_TileFinder+PlayerSelectingTileContext");
                fCtxDepth = ctxT == null ? null : AccessTools.DeclaredField(ctxT, "ctxDepth");
                if (fCtxDepth != null)
                {
                    if (Track2SMF.Patch(AccessTools.DeclaredMethod(typeof(SettleInEmptyTileUtility), nameof(SettleInEmptyTileUtility.Settle), new[] { typeof(Caravan) }),
                        me, prefix: nameof(PreSettleCtx), finalizer: nameof(FinSettleCtx), prefixPriority: Priority.First, label: "GL SettleInEmptyTileUtility.Settle"))
                        patched++;

                    var settleExisting = AccessTools.DeclaredMethod(typeof(SettleInExistingMapUtility), nameof(SettleInExistingMapUtility.Settle), new[] { typeof(Map) });
                    if (settleExisting != null && Track2SMF.Patch(settleExisting, me, prefix: nameof(PreSettleCtx), finalizer: nameof(FinSettleCtx),
                        prefixPriority: Priority.First, label: "GL SettleInExistingMapUtility.Settle"))
                        patched++;
                }
                else
                {
                    Log.Warning(Tag + "PlayerSelectingTileContext.ctxDepth not found.");
                }

                // 4. Patch_RimWorld_World rock cache reset on load/joinpoint and LandformData mutations
                var worldPatchT = AccessTools.TypeByName("GeologicalLandforms.Patches.Patch_RimWorld_World");
                if (worldPatchT != null)
                {
                    fRockCacheTile = AccessTools.DeclaredField(worldPatchT, "_rockCacheTile");
                    fRockCacheValue = AccessTools.DeclaredField(worldPatchT, "_rockCacheValue");
                    Track2SMF.RegisterReset(ClearRockCache);
                }

                // 5. Block unsynced God Mode / Debug UI mutations in MP + invalidate rock cache on Commit/Reset
                var landformDataT = AccessTools.TypeByName("GeologicalLandforms.LandformData");
                if (landformDataT != null)
                {
                    var commitM = AccessTools.DeclaredMethod(landformDataT, "Commit");
                    var resetM = AccessTools.DeclaredMethod(landformDataT, "Reset", new[] { typeof(int) });
                    var resetAllM = AccessTools.DeclaredMethod(landformDataT, "ResetAll", Type.EmptyTypes);
                    var clearPost = new HarmonyMethod(me, nameof(ClearRockCache));
                    foreach (var m in new[] { commitM, resetM, resetAllM })
                    {
                        if (m != null)
                        {
                            PatchingUtilities.PatchCancelInInterface(m);
                            MpCompat.harmony.Patch(m, postfix: clearPost);
                            patched++;
                        }
                    }
                }

                var terrainTabUiT = AccessTools.TypeByName("GeologicalLandforms.TerrainTabUI");
                var coerceM = terrainTabUiT == null ? null : AccessTools.DeclaredMethod(terrainTabUiT, "CoerceTileToRequirements");
                if (coerceM != null)
                {
                    PatchingUtilities.PatchCancelInInterface(coerceM);
                    patched++;
                }

                var debugActionsT = AccessTools.TypeByName("GeologicalLandforms.DebugActions");
                if (debugActionsT != null)
                {
                    foreach (var mName in new[] { "ReplaceNaturalRock", "RefreshWorldTileInfo", "RemoveBiomeGridEntry" })
                    {
                        var dm = AccessTools.DeclaredMethod(debugActionsT, mName);
                        if (dm != null)
                        {
                            PatchingUtilities.PatchCancelInInterface(dm);
                            patched++;
                        }
                    }
                }

                // 6. Deterministic NodeUIMapIncidents.get_QueueIntervalsPassed in MP
                var incidentsT = AccessTools.TypeByName("GeologicalLandforms.GraphEditor.NodeUIMapIncidents");
                var qGetter = incidentsT == null ? null : AccessTools.DeclaredPropertyGetter(incidentsT, "QueueIntervalsPassed");
                if (Track2SMF.Patch(qGetter, me, prefix: nameof(PreQueueIntervalsPassed), prefixPriority: Priority.First,
                    label: "GL NodeUIMapIncidents.get_QueueIntervalsPassed"))
                    patched++;

                Log.Message($"{Tag}late init complete ({patched} patches installed, rock cache reset registered).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "InitLate failed: " + ex);
            }
        }

        private static void PreAtlasDraw(int tile, out bool __state)
        {
            if (!MP.IsInMultiplayer || !UnityData.IsInMainThread)
            {
                __state = false;
                return;
            }
            Rand.PushState(tile);
            __state = true;
        }

        private static void FinAtlasDraw(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static bool PreEdgeCache(ref ushort[] __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = Array.Empty<ushort>();
            return false;
        }

        private static bool PreUnroofedCache(ref IntVec3[] __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = Array.Empty<IntVec3>();
            return false;
        }

        private static void PreSettleCtx(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || fCtxDepth == null)
                return;
            int cur = (int)fCtxDepth.GetValue(null);
            fCtxDepth.SetValue(null, cur + 1);
            __state = true;
        }

        private static void FinSettleCtx(bool __state)
        {
            if (!__state || fCtxDepth == null)
                return;
            int cur = (int)fCtxDepth.GetValue(null);
            if (cur > 0)
                fCtxDepth.SetValue(null, cur - 1);
        }

        private static void ClearRockCache()
        {
            try { fRockCacheTile?.SetValue(null, null); } catch { }
            try { fRockCacheValue?.SetValue(null, null); } catch { }
        }

        private static bool PreQueueIntervalsPassed(ref int __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            int ticksGame = Find.TickManager?.TicksGame ?? 0;
            int settleTick = Current.Game?.tickManager?.SettleTick ?? 0;
            __result = Math.Max(0, ticksGame - settleTick) / 1000;
            return false;
        }
    }

    [MpCompatFor("aruclya.rimworldloadingoptimizer")]
    internal class FieldV2Rlo
    {
        private const string Tag = "[MPCompat - RLO] ";

        public FieldV2Rlo(ModContentPack mod)
        {
            // Keep RLO active during startup, then unpatch live runtime wall-clock/LIFO sim patches AFTER
            // StaticConstructorOnStartupUtility.CallAll() and atlas baking complete (double-nested ExecuteWhenFinished).
            LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.ExecuteWhenFinished(UnpatchRuntimeSimPatches));
        }

        private static void UnpatchRuntimeSimPatches()
        {
            try
            {
                var rloModT = AccessTools.TypeByName("RimWorldLoadingOptimizer.RLOMod");
                if (rloModT == null)
                {
                    Log.Warning(Tag + "RimWorldLoadingOptimizer.RLOMod not found; skipped.");
                    return;
                }

                string harmonyId = AccessTools.PropertyGetter(rloModT, "HarmonyId")?.Invoke(null, null) as string;
                if (string.IsNullOrEmpty(harmonyId))
                {
                    Log.Warning(Tag + "RLOMod.HarmonyId is null/empty; skipped.");
                    return;
                }

                var targets = new (string name, MethodBase method)[]
                {
                    ("ThingFilter.SetAllow(4-arg)", AccessTools.DeclaredMethod(typeof(ThingFilter), nameof(ThingFilter.SetAllow),
                        new[] { typeof(ThingCategoryDef), typeof(bool), typeof(IEnumerable<ThingDef>), typeof(IEnumerable<SpecialThingFilterDef>) })),
                    ("ThingCategoryDef.get_DescendantThingDefs", AccessTools.DeclaredPropertyGetter(typeof(ThingCategoryDef), nameof(ThingCategoryDef.DescendantThingDefs))),
                    ("ThingDef.get_AllRecipes", AccessTools.DeclaredPropertyGetter(typeof(ThingDef), nameof(ThingDef.AllRecipes))),
                    ("ThingFilter.ResolveReferences", AccessTools.DeclaredMethod(typeof(ThingFilter), nameof(ThingFilter.ResolveReferences), Type.EmptyTypes))
                };

                int methodsUnpatched = 0;
                int patchesRemoved = 0;
                var details = new List<string>(targets.Length);

                for (int i = 0; i < targets.Length; i++)
                {
                    var (name, method) = targets[i];
                    if (method == null)
                    {
                        details.Add(name + "=missing");
                        continue;
                    }

                    var info = Harmony.GetPatchInfo(method);
                    int ownedCount = CountOwnedPatches(info, harmonyId);
                    if (ownedCount > 0)
                    {
                        MpCompat.harmony.Unpatch(method, HarmonyPatchType.All, harmonyId);
                        methodsUnpatched++;
                        patchesRemoved += ownedCount;
                    }
                    details.Add($"{name}:{ownedCount}");
                }

                Log.Message($"{Tag}post-startup runtime unpatch (id='{harmonyId}'): unpatched {methodsUnpatched}/4 methods, removed {patchesRemoved} patches [{string.Join(", ", details)}].");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "UnpatchRuntimeSimPatches failed: " + ex);
            }
        }

        private static int CountOwnedPatches(Patches info, string owner)
        {
            if (info == null)
                return 0;
            int n = 0;
            if (info.Prefixes != null) n += info.Prefixes.Count(p => string.Equals(p.owner, owner, StringComparison.Ordinal));
            if (info.Postfixes != null) n += info.Postfixes.Count(p => string.Equals(p.owner, owner, StringComparison.Ordinal));
            if (info.Transpilers != null) n += info.Transpilers.Count(p => string.Equals(p.owner, owner, StringComparison.Ordinal));
            if (info.Finalizers != null) n += info.Finalizers.Count(p => string.Equals(p.owner, owner, StringComparison.Ordinal));
            return n;
        }
    }
}
