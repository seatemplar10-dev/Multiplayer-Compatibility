using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>Achtung! by Andreas Pardeike (Brrainz)</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=730936602"/>
    /// <see href="https://github.com/pardeike/Achtung"/>
    /// <remarks>
    /// Written against the decompiled 1.6 Achtung.dll (4.1.8.0, the dll the 1.7 lab loads). Not run in game yet.
    /// Achtung had no multiplayer support. The [Force] float-menu option (ForcedMultiFloatMenuOption.ForceAction) builds
    /// the ForcedWork registry (WorldComponent: Dictionary Pawn -> ForcedJobs, the "preparing" set, ForcedJob targets
    /// and cellRadius) in UI code on the clicking machine only. Simulation code reads that registry:
    /// ForbidUtility.IsForbidden, Pawn_JobTracker.ShouldStartJobFromThinkTree, Pawn_WorkSettings.WorkIsActive,
    /// Pawn_PlayerSettings.RespectsAllowedArea, HaulAIUtility.PawnCanAutomaticallyHaulFast, EndCurrentJob (ContinueJob) and
    /// ForcedWork.WorldComponentTick. The job start itself already goes through MP's synced
    /// TryTakeOrderedJobPrioritizedWork, so after any [Force] use the clicking machine and the others disagree.
    /// What this module does (all MP only; outside a session nothing changes):
    /// 1. SYNCED: ForceAction. Its simulation half (Prepare, Tools.CancelWorkOn, AddForcedJob, ExpandJob,
    ///    GetNextNonConflictingJob, Unprepare, RemoveForcedJob on failure) now runs as ONE synced method
    ///    (pawn, WorkGiverDef, clicked cell, selected-pawn count) on every machine, so Add/Prepare/Unprepare/Remove
    ///    and the CancelWorkOn side effects (EndCurrentJob + Remove on the pawns working the item) are made inside the
    ///    command, with the command's seeded Rand (Tools.Expand draws Rand.Range). The original is replaced by a prefix
    ///    when called from the interface; the "selected pawns" count that it read from the local Selector is an argument
    ///    now. The UI half stays local: the drag ring (MouseTracker.StartDragging) and the "could not find more forced
    ///    work" message (only on the machine that issued the command).
    /// 2. SYNCED: the drag radius (ForcedJob.cellRadius, written on every ring step by the MouseTracker callback) through
    ///    a synced setter that finds the job the last synced ForceAction created for that pawn. ForcedJob.Start()
    ///    (started = true) is not replayed: nothing in the dll reads that field.
    /// 3. DISABLED in MP: the background expander, Game_UpdatePlay_Patch.Postfix. It runs per FRAME (up to 800
    ///    iterations a frame, throttled by the local fps) and adds/removes ForcedJob targets (ExpandThingTargets,
    ///    ExpandCellTargets, ContractTargets) on whichever machine draws, so targets (which feed GetSortedTargets and
    ///    so the next job) diverge at once. Replacement, deterministic: before ContinueJob looks for the next job
    ///    the current forced job is grown by up to 4 targets (ExpandJob(4), what the dll already does for the next
    ///    queued job and on InterruptForced). Loss: no continuous flood-fill and no ContractTargets cleanup in MP.
    /// 4. FIXED: ForcedWork.WorldComponentTick picks the pawn to check with a private counter that is not saved, so a
    ///    machine that reloads (join point) and one that does not walk the pawns in a different order. The counter is
    ///    set from TicksGame / 139 before each pass, so every peer picks (TicksGame / 139) % pawnCount.
    /// 5. RESTORED in MP (row 560): Achtung 4.1.15 syncs "fight fire" and "clean room" natively via
    ///    MultiplayerSupport.StartThoroughWork(List<Pawn>, IntVec3, ThoroughWorkType) without sending any JobDef over the
    ///    wire. PatchDisabledOptions() now runs only when LabOff.Row(560) is set (legacy 4.1.8 fallback). The 15-tick
    ///    ForcedJob expander (item 3 above) is independent and stays unchanged.
    /// 6. Formation drag / multi-pawn orders (Controller, Colonist, MultiActions, Tools). Colonist.OrderTo ->
    ///    Tools.OrderTo and the Achtung float-menu option actions only call Pawn_JobTracker.TryTakeOrderedJob (the job
    ///    is made in the interface, the same pattern as the vanilla right-click goto) and the vanilla TryTakeOrderedJob
    ///    wrappers: fine, MP syncs those. Two bypasses, both fixed:
    ///    a) Tools.SetDraftStatus writes pawn.drafter.draftedInt directly (DraftWithSound, ShowMenu "everyone has goto",
    ///    MultiAction.GetAction, CancelDrafting). In MP it goes through the synced Pawn_DraftController.Drafted setter
    ///    instead (the pawn is drafted when the command runs, a few ticks later; the ordered job command is queued
    ///    behind it). Exception kept local: MultiActions.AddColonist flips the draft state of a pawn for a moment and
    ///    flips it back, only to ask the vanilla menu what a drafted pawn could do; that stays a direct write.
    ///    b) Tools.CancelDrafting (Escape while dragging) called priorityWork.Clear() and EndCurrentJob(InterruptForced)
    ///    directly. It is a synced method now (pawn, original draft state), sounds stay local.
    /// 7. FIXED (all modes): the "Rescuing" work type. DynamicWorkTypes.AddWorkTypeDef puts a WorkTypeDef made at runtime
    ///    (Tools.RescuingWorkTypeDef = new WorkTypeDef) into DefDatabase on World.ExposeData, after the game handed out
    ///    short hashes, so its shortHash stays 0; MP writes a Def as its shortHash and no peer can read 0 back, so every
    ///    priority click in the Rescuing column (MP's synced Pawn_WorkSettings.SetPriority) threw on every PC (row 207).
    ///    Every work type left at hash 0 now gets the hash ShortHashGiver would give it, after every game load
    ///    (Game.FinalizeInit) and after AddWorkTypeDef (finalizer: the settings toggle mid-game); a log line per def lets
    ///    the peers be compared. Needs Achtung's "rescueEnabled" equal on every PC (a PC without the column has no such
    ///    def, so the click would run on one PC and throw on the other).
    /// 8. FIXED (row 588, MP UI probes): AchtungMod.ForcedExtensions.GetThingJob and GetCellJob probe work givers from
    ///    interface code (e.g. WorkGiver_DoBill, MedievalOverhaul.WorkGiver_DoMending) without FloatMenuMakerMap.makingFor
    ///    pinned to the probed pawn, letting UI probes consume simulation RNG or skip MP's makingFor checks. In MP
    ///    interface calls, pin FloatMenuMakerMap.makingFor to the probed pawn for the duration of the probe and restore
    ///    the previous makingFor in a finalizer (preserving PerspectiveShift's prior value).
    /// Not handled here (a lower bound of what may still desync):
    /// - Achtung settings (Achtung.Settings: ignoreForbidden, ignoreRestrictions, ignoreAssignments, buildingSmart,
    ///   maxForcedItems, breakLevel, healthLevel, forcedEndedLetter) are read by simulation code from each machine's own
    ///   mod settings; MP copies the host's mod configs at join, a change made during the session is local.
    /// - ForcedWork.WorldComponentTick walks allForcedJobs.Keys, a Dictionary whose order depends on its history; equal
    ///   on all peers after a reload from the same save, not forced to be equal otherwise.
    /// - The float menu builder temporarily Prepare()s the pawn (FloatMenuOptionProvider_WorkGivers.GetWorkGiverOption
    ///   prefix/postfix); it is undone in the same call on the interface, nothing ticks in between.
    /// - Achtung.usedThingsPerTick is a process-lifetime static reset per tick.
    /// - Per ring step the drag sends a command; per frame of a held mod key the draft command may repeat (idempotent).
    /// Version note (James runs 4.1.9.3, Sea 4.1.8.0, both.tsv:17): the lookups below throw if missing, except the
    /// drafting patches (Colonist, Tools.SetDraftStatus/CancelDrafting/GetDraftingStatus, MultiActions.AddColonist),
    /// which log an error and leave drafting unsynced when the positioning code was reshaped. What may differ in
    /// 4.1.9.3 and is unchecked: member names/signatures of ForcedWork (Instance, Prepare, Unprepare, RemoveForcedJob,
    /// GetForcedJob, GetForcedJobsInstance, AddForcedJob, GetCombinedDefs, HasJobItem, counter),
    /// ForcedJob (cellRadius, cancelled, initialized, ExpandJob, GetNextNonConflictingJob, ContinueJob), Tools.CancelWorkOn,
    /// MouseTracker.StartDragging, ForcedMultiFloatMenuOption.ForceAction (parameters are bound by position),
    /// Game_UpdatePlay_Patch.Postfix and FloatMenuOptionProvider_FightFire/CleanRoom.GetSingleOption. If 4.1.9.3 syncs
    /// or reshapes any of these itself, this module can double up.
    /// </remarks>
    [MpCompatFor("brrainz.achtung")]
    public class Achtung
    {
        private const string LogPrefix = "[MPCompat - Achtung] ";

        // The ForcedJob the last synced ForceAction created per pawn (for the drag radius). Process lifetime; a stale
        // entry (reload) points at an object that is not in the registry any more and is ignored.
        private static readonly Dictionary<Pawn, object> lastAddedJob = new();

        // True only while MultiActions.AddColonist runs (a local what-if flip of the draft state).
        private static bool inAddColonist;

        // AchtungMod.ForcedWork / ForcedJob / ForcedJobs / Tools
        private static MethodInfo instanceGetter;
        private static MethodInfo prepareMethod;
        private static MethodInfo unprepareMethod;
        private static MethodInfo removeForcedJobMethod;
        private static MethodInfo getForcedJobMethod;
        private static MethodInfo getForcedJobsInstanceMethod;
        private static MethodInfo addForcedJobMethod;
        private static MethodInfo getCombinedDefsMethod;
        private static MethodInfo hasJobItemMethod;
        private static MethodInfo cancelWorkOnMethod;
        private static MethodInfo expandJobMethod;
        private static MethodInfo allForcedJobsMethod;
        private static FieldInfo jobPawnField;
        private static MethodInfo getNextNonConflictingJobMethod;
        private static FieldInfo cellRadiusField;
        private static FieldInfo cancelledField;
        private static FieldInfo initializedField;
        // FIXES row 443 (W443D): ForcedJob.getThingJobCache / getCellJobCache (QuotaCache, kept for 10 reads, not saved).
        private static FieldInfo thingJobCacheField, cellJobCacheField, thingQuotaDictField, cellQuotaDictField;
        private static FieldInfo jobsField;
        private static FieldInfo counterField;
        private static Action<Pawn, IntVec3, Action<int>, Action> startDragging;

        // Achtung 4.1.15 native MP methods (need multifaction PushFaction on pawn.Map so DesignationManager is not Spectator's empty one)
        private static bool hasNativeMultiplayerTick;
        private static MethodInfo mpSetModeMethod;
        private static MethodInfo mpDrainMethod;
        private static MethodInfo expandThingTargetsMethod;
        private static MethodInfo expandCellTargetsMethod;
        private static MethodInfo contractTargetsMethod;
        private static MethodInfo canUseMethod;
        private static MethodInfo inAllowedAreaMethod;
        private static MethodInfo allowedJobMethod;
        private static bool loggedNativeAchtungMultifaction;
        private static bool loggedMissingFactionPush;
        private static bool loggedGrowerHarvestForce;

        // Drafting (optional part)
        private static FieldInfo colonistPawnField;
        private static FieldInfo colonistOriginalDraftField;
        private static MethodInfo getDraftingStatusMethod;

        public Achtung(ModContentPack mod)
        {
            LookUpCore();

            // Game.LoadGame prefix first: it only clears the static above, before anything of the new game exists.
            MpCompat.harmony.Patch(GetDeclaredMethod(typeof(Game), nameof(Game.LoadGame)),
                prefix: new HarmonyMethod(typeof(Achtung), nameof(PreLoadGame)));

            PatchForceAction();
            PatchTargetExpansion();
            PatchWorldTick();
            PatchAchtung4115MultifactionAndHarvest();
            if (LabOff.Row(560))
                PatchDisabledOptions();
            PatchRuntimeWorkType(mod);

            try
            {
                PatchDrafting();
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}drafting from Achtung's formation/multi-pawn orders is NOT synced (Tools.SetDraftStatus writes the drafted flag directly, Tools.CancelDrafting ends jobs directly): {e}");
            }

            try
            {
                PatchUiProbes();
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}row 588: UI work-probe makingFor pin NOT installed: {e}");
            }
        }

        #region Lookups

        private static void LookUpCore()
        {
            var forcedWorkType = FindType("AchtungMod.ForcedWork");
            var forcedJobType = FindType("AchtungMod.ForcedJob");
            var forcedJobsType = FindType("AchtungMod.ForcedJobs");
            var toolsType = FindType("AchtungMod.Tools");
            var mouseTrackerType = FindType("AchtungMod.MouseTracker");

            instanceGetter = AccessTools.PropertyGetter(forcedWorkType, "Instance")
                             ?? throw new MissingMethodException(forcedWorkType.FullName, "get_Instance");
            if (!instanceGetter.IsStatic || instanceGetter.ReturnType != forcedWorkType)
                throw new MissingMethodException($"{LogPrefix}{forcedWorkType.FullName}.Instance is not a static {forcedWorkType.Name} property");

            prepareMethod = GetDeclaredMethod(forcedWorkType, "Prepare", typeof(Pawn));
            unprepareMethod = GetDeclaredMethod(forcedWorkType, "Unprepare", typeof(Pawn));
            removeForcedJobMethod = GetDeclaredMethod(forcedWorkType, "RemoveForcedJob", typeof(Pawn));
            getForcedJobMethod = GetDeclaredMethod(forcedWorkType, "GetForcedJob", typeof(Pawn));
            getForcedJobsInstanceMethod = GetDeclaredMethod(forcedWorkType, "GetForcedJobsInstance", typeof(Pawn));
            addForcedJobMethod = GetDeclaredMethod(forcedWorkType, "AddForcedJob",
                typeof(Pawn), typeof(List<WorkGiverDef>), typeof(LocalTargetInfo), forcedJobType.MakeByRefType());
            getCombinedDefsMethod = GetDeclaredMethod(forcedWorkType, "GetCombinedDefs", typeof(WorkGiver));
            if (!getCombinedDefsMethod.IsStatic || getCombinedDefsMethod.ReturnType != typeof(List<WorkGiverDef>))
                throw new MissingMethodException($"{LogPrefix}{forcedWorkType.FullName}.GetCombinedDefs is not a static List<WorkGiverDef> method");
            hasJobItemMethod = GetDeclaredMethod(forcedWorkType, "HasJobItem",
                typeof(Pawn), typeof(WorkGiver_Scanner), typeof(IntVec3), typeof(bool));
            if (!hasJobItemMethod.IsStatic || hasJobItemMethod.ReturnType != typeof(LocalTargetInfo))
                throw new MissingMethodException($"{LogPrefix}{forcedWorkType.FullName}.HasJobItem is not a static LocalTargetInfo method");

            cancelWorkOnMethod = GetDeclaredMethod(toolsType, "CancelWorkOn", typeof(Pawn), typeof(LocalTargetInfo));
            expandJobMethod = GetDeclaredMethod(forcedJobType, "ExpandJob", typeof(int));
            allForcedJobsMethod = GetDeclaredMethod(forcedWorkType, "AllForcedJobs");
            if (allForcedJobsMethod.IsStatic || !allForcedJobsMethod.ReturnType.IsArray)
                throw new MissingMethodException($"{LogPrefix}{forcedWorkType.FullName}.AllForcedJobs is not an instance method returning an array");
            jobPawnField = GetInstanceField(forcedJobType, "pawn", typeof(Pawn));
            getNextNonConflictingJobMethod = GetDeclaredMethod(forcedJobType, "GetNextNonConflictingJob", forcedWorkType);
            if (getNextNonConflictingJobMethod.ReturnType != typeof(bool))
                throw new MissingMethodException($"{LogPrefix}{forcedJobType.FullName}.GetNextNonConflictingJob does not return bool");

            cellRadiusField = GetInstanceField(forcedJobType, "cellRadius", typeof(int));
            cancelledField = GetInstanceField(forcedJobType, "cancelled", typeof(bool));
            initializedField = GetInstanceField(forcedJobType, "initialized", typeof(bool));
            thingJobCacheField = GetInstanceField(forcedJobType, "getThingJobCache", null);
            cellJobCacheField = GetInstanceField(forcedJobType, "getCellJobCache", null);
            thingQuotaDictField = GetInstanceField(thingJobCacheField.FieldType, "cache", null);
            cellQuotaDictField = GetInstanceField(cellJobCacheField.FieldType, "cache", null);
            if (!typeof(IDictionary).IsAssignableFrom(thingQuotaDictField.FieldType) || !typeof(IDictionary).IsAssignableFrom(cellQuotaDictField.FieldType))
                throw new MissingFieldException($"{LogPrefix}ForcedJob QuotaCache.cache is not a dictionary");
            jobsField = GetInstanceField(forcedJobsType, "jobs", null);
            if (!typeof(IList).IsAssignableFrom(jobsField.FieldType))
                throw new MissingFieldException($"{LogPrefix}{forcedJobsType.FullName}.jobs is {jobsField.FieldType}, expected a list");
            counterField = GetInstanceField(forcedWorkType, "counter", typeof(int));

            var startDraggingMethod = GetDeclaredMethod(mouseTrackerType, "StartDragging",
                typeof(Pawn), typeof(IntVec3), typeof(Action<int>), typeof(Action));
            if (!startDraggingMethod.IsStatic)
                throw new MissingMethodException($"{LogPrefix}{mouseTrackerType.FullName}.StartDragging is not static");
            startDragging = (Action<Pawn, IntVec3, Action<int>, Action>)Delegate.CreateDelegate(
                typeof(Action<Pawn, IntVec3, Action<int>, Action>), startDraggingMethod);

            MP.RegisterSyncMethod(typeof(Achtung), nameof(SyncedForceAction)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(Achtung), nameof(SyncedSetCellRadius)).CancelIfAnyArgNull();
        }

        private static void PreLoadGame() => lastAddedJob.Clear();

        #endregion

        #region [Force] option (point 1 and 2)

        private static void PatchForceAction()
        {
            var forceAction = GetDeclaredMethod(FindType("AchtungMod.ForcedMultiFloatMenuOption"), "ForceAction",
                typeof(Pawn), typeof(WorkGiver_Scanner), typeof(IntVec3));
            if (forceAction.ReturnType != typeof(bool) || !forceAction.IsStatic)
                throw new MissingMethodException($"{LogPrefix}ForceAction is not a static bool method");

            MpCompat.harmony.Patch(forceAction, prefix: new HarmonyMethod(typeof(Achtung), nameof(PreForceAction)));
        }

        // Parameters by position (__0..__2): pawn, forceWorkgiver, clickedCell. Called from the float menu's extra part
        // (interface). Inside a synced command the original runs unchanged (nothing calls it there).
        private static bool PreForceAction(Pawn __0, WorkGiver_Scanner __1, IntVec3 __2, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var pawn = __0;
            var cell = __2;
            if (pawn == null || __1?.def == null)
            {
                __result = false;
                return false;
            }

            // The local Selector count was read inside ExpandJob's argument; it is an argument of the command now.
            SyncedForceAction(pawn, __1.def, cell, Find.Selector.SelectedPawns.Count);

            // The drag ring is local; every ring step sets the radius of the job the command created.
            startDragging(pawn, cell, radius => SyncedSetCellRadius(pawn, radius), () => { });

            __result = true;
            return false;
        }

        // The simulation half of ForcedMultiFloatMenuOption.ForceAction, same order of calls.
        private static void SyncedForceAction(Pawn pawn, WorkGiverDef workGiverDef, IntVec3 clickedCell, int selectedCount)
        {
            if (workGiverDef.Worker is not WorkGiver_Scanner worker)
                return;

            var instance = instanceGetter.Invoke(null, null);
            prepareMethod.Invoke(instance, new object[] { pawn });
            var combinedDefs = (List<WorkGiverDef>)getCombinedDefsMethod.Invoke(null, new object[] { worker });

            foreach (var expandSearch in new[] { false, true })
            {
                foreach (var def in combinedDefs)
                {
                    var scanner = def.giverClass == null ? null : def.Worker as WorkGiver_Scanner;
                    if (scanner == null)
                        continue;

                    var target = (LocalTargetInfo)hasJobItemMethod.Invoke(null, new object[] { pawn, scanner, clickedCell, expandSearch });
                    if (!target.IsValid)
                        continue;

                    cancelWorkOnMethod.Invoke(null, new object[] { pawn, target });
                    var addArgs = new object[] { pawn, combinedDefs, target, null };
                    var first = (bool)addForcedJobMethod.Invoke(instance, addArgs);
                    var forcedJob = addArgs[3];

                    if (first)
                    {
                        ResetJobCaches(forcedJob);
                        expandJobMethod.Invoke(forcedJob, new object[] { 1 + selectedCount * 2 });
                        if (!(bool)getNextNonConflictingJobMethod.Invoke(forcedJob, new[] { instance }))
                            continue;
                        unprepareMethod.Invoke(instance, new object[] { pawn });
                    }

                    lastAddedJob[pawn] = forcedJob;
                    return;
                }
            }

            removeForcedJobMethod.Invoke(instance, new object[] { pawn });
            if (MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message("CouldNotFindMoreForcedWork".Translate(pawn.LabelShort), MessageTypeDefOf.RejectInput);
        }

        private static void SyncedSetCellRadius(Pawn pawn, int radius)
        {
            if (!lastAddedJob.TryGetValue(pawn, out var job) || job == null || (bool)cancelledField.GetValue(job))
                return;

            // Only a job that is still in this pawn's registry list (it can finish, be cancelled or be reloaded away).
            var instance = instanceGetter.Invoke(null, null);
            var forcedJobs = getForcedJobsInstanceMethod.Invoke(instance, new object[] { pawn });
            if (forcedJobs == null || jobsField.GetValue(forcedJobs) is not IList list || !list.Contains(job))
                return;

            cellRadiusField.SetValue(job, Math.Max(0, Math.Min(radius, (int)GenRadial.MaxRadialPatternRadius)));

            // FIXES row 443 (W443E): fill the bubble at once (also while paused), same helper as the tick step.
            if (MP.IsInMultiplayer && !LabOff.Row(443) && pawn.Map != null)
                ExpandJobSeeded(job, pawn, Find.TickManager.TicksGame);
        }

        #endregion

        #region Target expansion (point 3)

        private static void PatchTargetExpansion()
        {
            // Achtung's own Harmony postfix of Game.UpdatePlay; patching the postfix method itself skips its body in MP.
            var looper = GetDeclaredMethod(FindType("AchtungMod.Game_UpdatePlay_Patch"), "Postfix");
            MpCompat.harmony.Patch(looper, prefix: new HarmonyMethod(typeof(Achtung), nameof(PreFrameExpander)));

            var continueJob = GetDeclaredMethod(FindType("AchtungMod.ForcedJob"), "ContinueJob", typeof(Pawn), typeof(JobCondition));
            if (!continueJob.IsStatic || continueJob.ReturnType != typeof(bool))
                throw new MissingMethodException($"{LogPrefix}ForcedJob.ContinueJob is not a static bool method");
            MpCompat.harmony.Patch(continueJob, prefix: new HarmonyMethod(typeof(Achtung), nameof(PreContinueJob)),
                postfix: new HarmonyMethod(typeof(Achtung), nameof(PostContinueJob)));
        }

        private static bool PreFrameExpander() => !MP.IsInMultiplayer;

        // FIXES row 443 (W443D, lab 443f4/443f6 + advisor q208): QuotaCache keeps a ThingHasJob/CellHasJob answer for 10 reads,
        // so a 'no job' read while the first thing stood was still served at the job end: nothing was added and the forced
        // job ended. The cache is also not saved, so a PC that joins mid-job reads other answers. In MP every expansion
        // computes fresh: the caches are emptied before and after each expansion the compat starts, and after ContinueJob.
        private static void ResetJobCaches(object forcedJob)
        {
            if (forcedJob == null)
                return;
            (thingQuotaDictField.GetValue(thingJobCacheField.GetValue(forcedJob)) as IDictionary)?.Clear();
            (cellQuotaDictField.GetValue(cellJobCacheField.GetValue(forcedJob)) as IDictionary)?.Clear();
        }

        // Runs inside EndCurrentJob (simulation). Same guards as ContinueJob itself; InterruptForced already expands there.
        private static void PreContinueJob(Pawn __0, JobCondition __1)
        {
            if (!MP.IsInMultiplayer || __0 == null || __0.Map == null || !PawnAttackGizmoUtility.CanOrderPlayerPawn(__0))
                return;

            var instance = instanceGetter.Invoke(null, null);
            var forcedJob = getForcedJobMethod.Invoke(instance, new object[] { __0 });
            if (forcedJob == null)
                return;

            // Before the InterruptForced return: ContinueJob expands there itself.
            ResetJobCaches(forcedJob);
            // The first call only marks the job initialized; ContinueJob returns false for it.
            if (__1 == JobCondition.InterruptForced || !(bool)initializedField.GetValue(forcedJob))
                return;

            expandJobMethod.Invoke(forcedJob, new object[] { 4 });
        }

        private static void PostContinueJob(Pawn __0)
        {
            if (!MP.IsInMultiplayer || __0 == null)
                return;

            var instance = instanceGetter.Invoke(null, null);
            var forcedJobs = getForcedJobsInstanceMethod.Invoke(instance, new object[] { __0 });
            if (forcedJobs != null && jobsField.GetValue(forcedJobs) is IList list)
                foreach (var job in list)
                    ResetJobCaches(job);
        }

        #endregion

        #region WorldComponentTick counter (point 4)

        private static void PatchWorldTick()
        {
            var tick = GetDeclaredMethod(FindType("AchtungMod.ForcedWork"), "WorldComponentTick");
            MpCompat.harmony.Patch(tick, prefix: new HarmonyMethod(typeof(Achtung), nameof(PreWorldComponentTick)),
                postfix: new HarmonyMethod(typeof(Achtung), nameof(PostWorldComponentTick)));
        }

        // The original returns unless TicksGame % 139 == 0, then picks array[++counter % num].
        private static void PreWorldComponentTick(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return;

            var ticks = Find.TickManager.TicksGame;
            if (ticks % 139 == 0)
                counterField.SetValue(__instance, ticks / 139 - 1);
        }

        // FIXES row 443: the per-frame expander is off in MP, so the ring (cellRadius) covered more things than the job held.
        // Simulation replacement: every ExpandTickInterval ticks, on every PC in the synced world tick, each forced job
        // is grown with Achtung's own ExpandJob(ExpandTickBudget). Nothing local is read (no frame time, fps, camera):
        // only TicksGame, the job list (sorted by pawn id) and the synced cellRadius/targets.
        // LabOff.Row(443) true = row off = the old behaviour (no tick step).
        private const int ExpandTickInterval = 15;
        private const int ExpandTickBudget = 4;

        private static void PostWorldComponentTick()
        {
            if (!MP.IsInMultiplayer || LabOff.Row(443) || hasNativeMultiplayerTick)
                return;

            var ticks = Find.TickManager.TicksGame;
            if (ticks % ExpandTickInterval != 0)
                return;

            ExpandForcedJobsStep(ticks);
        }

        private static void ExpandForcedJobsStep(int ticks)
        {
            var instance = instanceGetter.Invoke(null, null);
            if (instance == null || allForcedJobsMethod.Invoke(instance, null) is not Array jobs || jobs.Length == 0)
                return;

            var list = new List<(object job, Pawn pawn)>();
            foreach (var job in jobs)
            {
                var pawn = job == null ? null : (Pawn)jobPawnField.GetValue(job);
                if (pawn?.Map != null && !(bool)cancelledField.GetValue(job))
                    list.Add((job, pawn));
            }
            list.Sort((a, b) => a.pawn.thingIDNumber.CompareTo(b.pawn.thingIDNumber));

            foreach (var (job, pawn) in list)
                ExpandJobSeeded(job, pawn, ticks);
        }

        private static bool factionPushResolved;
        private static MethodInfo pushFactionMethod, popFactionMethod;

        private static void ResolveFactionPush()
        {
            if (factionPushResolved)
                return;
            factionPushResolved = true;
            try
            {
                var type = AccessTools.TypeByName("Multiplayer.Client.Factions.FactionExtensions");
                if (type == null)
                    return;
                pushFactionMethod = AccessTools.Method(type, "PushFaction", new[] { typeof(Map), typeof(Faction), typeof(bool) });
                popFactionMethod = AccessTools.Method(type, "PopFaction", new[] { typeof(Map) });
                if (pushFactionMethod == null || popFactionMethod == null)
                    pushFactionMethod = popFactionMethod = null;
            }
            catch (Exception e)
            {
                pushFactionMethod = popFactionMethod = null;
                Log.Error($"{LogPrefix}could not resolve FactionExtensions.PushFaction/PopFaction: {e}");
            }
        }

        // Shared by the tick step and SyncedSetCellRadius. In multifaction the world tick runs with the spectator faction's
        // map data (designationManager etc.), so the pawn's own faction is pushed on its map while the job is grown.
        private static void ExpandJobSeeded(object job, Pawn pawn, int ticks)
        {
            var map = pawn.Map;
            var faction = pawn.Faction;
            var pushed = false;
            // Tools.Expand draws Rand; a fixed seed per tick and pawn keeps every PC on the same numbers.
            Rand.PushState(Gen.HashCombineInt(ticks, pawn.thingIDNumber));
            try
            {
                ResolveFactionPush();
                if (pushFactionMethod != null && popFactionMethod != null && faction != null)
                {
                    pushFactionMethod.Invoke(null, new object[] { map, faction, true });
                    pushed = true;
                }
                ResetJobCaches(job);
                expandJobMethod.Invoke(job, new object[] { ExpandTickBudget });
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}expansion failed for {pawn}: {e}");
            }
            finally
            {
                if (pushed)
                {
                    try { popFactionMethod.Invoke(null, new object[] { map }); }
                    catch (Exception e) { Log.Error($"{LogPrefix}PopFaction failed: {e}"); }
                }
                Rand.PopState();
                try { ResetJobCaches(job); }
                catch (Exception e) { Log.Error($"{LogPrefix}ResetJobCaches failed: {e}"); }
            }
        }

        private struct MapFactionPushState
        {
            public bool pushed;
            public Map map;
        }

        private static void PatchAchtung4115MultifactionAndHarvest()
        {
            try
            {
                var forcedJobType = AccessTools.TypeByName("AchtungMod.ForcedJob");
                var updatePlayType = AccessTools.TypeByName("AchtungMod.Game_UpdatePlay_Patch");
                var mMpTick = updatePlayType == null ? null : AccessTools.DeclaredMethod(updatePlayType, "MultiplayerTick", Type.EmptyTypes);
                mpSetModeMethod = updatePlayType == null ? null : AccessTools.DeclaredMethod(updatePlayType, "SetMode", new[] { typeof(bool) });
                mpDrainMethod = updatePlayType == null ? null : AccessTools.DeclaredMethod(updatePlayType, "Drain", new[] { typeof(IEnumerator) });
                expandThingTargetsMethod = forcedJobType == null ? null : AccessTools.DeclaredMethod(forcedJobType, "ExpandThingTargets", new[] { typeof(Map) });
                expandCellTargetsMethod = forcedJobType == null ? null : AccessTools.DeclaredMethod(forcedJobType, "ExpandCellTargets", new[] { typeof(Map) });
                contractTargetsMethod = forcedJobType == null ? null : AccessTools.DeclaredMethod(forcedJobType, "ContractTargets", new[] { typeof(Map) });

                if (mMpTick != null && mpSetModeMethod != null && mpDrainMethod != null
                    && expandThingTargetsMethod != null && expandCellTargetsMethod != null && contractTargetsMethod != null
                    && instanceGetter != null && allForcedJobsMethod != null && cancelledField != null && jobPawnField != null)
                {
                    MpCompat.harmony.Patch(mMpTick, prefix: new HarmonyMethod(typeof(Achtung), nameof(PreMultiplayerTick)) { priority = Priority.First });
                    hasNativeMultiplayerTick = true;
                }

                bool patchedApplyForce = false;
                var mApplyForce = AccessTools.DeclaredMethod("AchtungMod.ForcedMultiFloatMenuOption:ApplyForceWork");
                if (mApplyForce != null)
                {
                    MpCompat.harmony.Patch(mApplyForce,
                        prefix: new HarmonyMethod(typeof(Achtung), nameof(PreApplyForceWork)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(Achtung), nameof(FinApplyForceWork)) { priority = Priority.Last });
                    patchedApplyForce = true;
                }

                bool patchedGrowerCell = false;
                var forcedExtType = AccessTools.TypeByName("AchtungMod.ForcedExtensions");
                var mGetCellJob = forcedExtType == null ? null : AccessTools.DeclaredMethod(forcedExtType, "GetCellJob",
                    new[] { typeof(IntVec3), typeof(Pawn), typeof(WorkGiver_Scanner), typeof(bool), typeof(Thing) });
                canUseMethod = forcedExtType == null ? null : AccessTools.DeclaredMethod(forcedExtType, "CanUse", new[] { typeof(Pawn), typeof(WorkGiver_Scanner) });
                inAllowedAreaMethod = forcedExtType == null ? null : AccessTools.DeclaredMethod(forcedExtType, "InAllowedArea", new[] { typeof(Pawn), typeof(IntVec3) });
                allowedJobMethod = forcedExtType == null ? null : AccessTools.DeclaredMethod(forcedExtType, "AllowedJob", new[] { typeof(Pawn), typeof(Job), typeof(Thing) });
                if (mGetCellJob != null && canUseMethod != null && inAllowedAreaMethod != null && allowedJobMethod != null)
                {
                    MpCompat.harmony.Patch(mGetCellJob, postfix: new HarmonyMethod(typeof(Achtung), nameof(PostGetCellJobGrowerHarvest)));
                    patchedGrowerCell = true;
                }

                Log.Message($"{LogPrefix}multifaction ForceWork/MultiplayerTick faction-push + GrowerHarvest forced-cell fix active (mpTick={hasNativeMultiplayerTick}, applyForce={patchedApplyForce}, growerCell={patchedGrowerCell}).");
            }
            catch (Exception e)
            {
                Log.Warning($"{LogPrefix}multifaction/harvest patch init failed: {e}");
            }
        }

        // Achtung 4.1.15's Game_UpdatePlay_Patch.MultiplayerTick runs from TickManager.DoSingleTick without pushing
        // forcedJob.pawn.Faction onto pawn.Map. In multifaction MP map.designationManager is Spectator's empty manager,
        // causing ContractTargets to wipe all designated harvest/chop/mine/haul targets every 15 ticks.
        private static bool PreMultiplayerTick()
        {
            bool isActive = MP.IsInMultiplayer;
            mpSetModeMethod.Invoke(null, new object[] { isActive });
            if (!isActive)
                return false;

            int ticks = Find.TickManager.TicksGame;
            if (ticks % 15 != 0)
                return false;

            var instance = instanceGetter.Invoke(null, null);
            if (instance == null || allForcedJobsMethod.Invoke(instance, null) is not Array jobs || jobs.Length == 0)
                return false;

            ResolveFactionPush();
            bool hasFactionPush = pushFactionMethod != null && popFactionMethod != null;
            foreach (var forcedJob in jobs)
            {
                if (forcedJob == null || (bool)cancelledField.GetValue(forcedJob))
                    continue;
                var pawn = (Pawn)jobPawnField.GetValue(forcedJob);
                var map = pawn?.Map;
                if (map == null)
                    continue;

                var faction = pawn.Faction;
                if (faction != null && !hasFactionPush)
                {
                    if (!loggedMissingFactionPush)
                    {
                        loggedMissingFactionPush = true;
                        Log.Error($"{LogPrefix}skipping MultiplayerTick drain because FactionExtensions.PushFaction/PopFaction could not be resolved.");
                    }
                    continue;
                }

                if (!loggedNativeAchtungMultifaction)
                {
                    loggedNativeAchtungMultifaction = true;
                    Log.Message($"{LogPrefix}MultiplayerTick multifaction faction-push verified hit for {pawn.LabelShort}.");
                }

                bool pushed = false;
                Rand.PushState(Gen.HashCombineInt(ticks, pawn.thingIDNumber));
                try
                {
                    if (faction != null)
                    {
                        pushFactionMethod.Invoke(null, new object[] { map, faction, true });
                        pushed = true;
                    }
                    ResetJobCaches(forcedJob);
                    mpDrainMethod.Invoke(null, new object[] { expandThingTargetsMethod.Invoke(forcedJob, new object[] { map }) });
                    if (!(bool)cancelledField.GetValue(forcedJob))
                        mpDrainMethod.Invoke(null, new object[] { expandCellTargetsMethod.Invoke(forcedJob, new object[] { map }) });
                    if (!(bool)cancelledField.GetValue(forcedJob))
                        mpDrainMethod.Invoke(null, new object[] { contractTargetsMethod.Invoke(forcedJob, new object[] { map }) });
                }
                catch (Exception e)
                {
                    Log.Error($"{LogPrefix}MultiplayerTick failed for {pawn}: {e}");
                }
                finally
                {
                    if (pushed)
                    {
                        try { popFactionMethod.Invoke(null, new object[] { map }); }
                        catch (Exception e) { Log.Error($"{LogPrefix}PopFaction failed: {e}"); }
                    }
                    Rand.PopState();
                    try { ResetJobCaches(forcedJob); }
                    catch (Exception e) { Log.Error($"{LogPrefix}ResetJobCaches failed: {e}"); }
                }
            }
            return false;
        }

        // MultiplayerSupport.ForceWork(List<Pawn>, ...) executes as a world command with no Map context, so
        // ApplyForceWork saw Spectator's empty DesignationManager in multifaction MP. Push pawn.Faction on pawn.Map.
        private static void PreApplyForceWork(Pawn __0, ref MapFactionPushState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0?.Map == null || __0.Faction == null)
                return;
            ResolveFactionPush();
            if (pushFactionMethod == null || popFactionMethod == null)
                return;
            pushFactionMethod.Invoke(null, new object[] { __0.Map, __0.Faction, true });
            __state = new MapFactionPushState { pushed = true, map = __0.Map };
        }

        private static Exception FinApplyForceWork(Exception __exception, MapFactionPushState __state)
        {
            if (__state.pushed && __state.map != null && popFactionMethod != null)
            {
                try { popFactionMethod.Invoke(null, new object[] { __state.map }); }
                catch (Exception e) { Log.Error($"{LogPrefix}FinApplyForceWork PopFaction failed: {e}"); }
            }
            return __exception;
        }

        // ForcedExtensions.GetCellJob calls HasJobOnCell(pawn, cell, ignoreReserve) and JobOnCell(pawn, cell) with
        // forced=false, which rejects non-autoHarvestable plants (berry bushes, ambrosia) under WorkGiver_GrowerHarvest
        // and grays out Achtung's lightning bolt. Retry with forced=true for WorkGiver_GrowerHarvest only (both SP & MP).
        private static void PostGetCellJobGrowerHarvest(IntVec3 __0, Pawn __1, WorkGiver_Scanner __2, bool __3, Thing __4, ref Job __result)
        {
            if (__result != null || __1?.Map == null || __2 is not WorkGiver_GrowerHarvest wg)
                return;
            var plant = __0.GetPlant(__1.Map);
            if (plant == null || !plant.HarvestableNow || plant.LifeStage != PlantLifeStage.Mature || !plant.CanYieldNow())
                return;
            if (!(bool)canUseMethod.Invoke(null, new object[] { __1, wg })
                || !(bool)inAllowedAreaMethod.Invoke(null, new object[] { __1, __0 }))
                return;
            if (!wg.PotentialWorkCellsGlobal(__1).Contains(__0) || !wg.HasJobOnCell(__1, __0, forced: true))
                return;
            if (!__3 && !__1.CanReserve(plant, 1, -1, null, false))
                return;
            var job = wg.JobOnCell(__1, __0, forced: true);
            if (job != null
                && !job.targetQueueA.NullOrEmpty()
                && (bool)allowedJobMethod.Invoke(null, new object[] { __1, job, __4 })
                && __1.CanReach(__0, wg.PathEndMode, Danger.Deadly))
            {
                if (!loggedGrowerHarvestForce)
                {
                    loggedGrowerHarvestForce = true;
                    Log.Message($"{LogPrefix}GrowerHarvest forced-cell fallback verified hit.");
                }
                __result = job;
            }
        }

        #endregion

        #region Disabled options (point 5)

        private static void PatchDisabledOptions()
        {
            foreach (var name in new[] { "AchtungMod.FloatMenuOptionProvider_FightFire", "AchtungMod.FloatMenuOptionProvider_CleanRoom" })
            {
                var getOption = GetDeclaredMethod(FindType(name), "GetSingleOption");
                if (getOption.ReturnType != typeof(FloatMenuOption))
                    throw new MissingMethodException($"{LogPrefix}{name}.GetSingleOption does not return FloatMenuOption");
                MpCompat.harmony.Patch(getOption, postfix: new HarmonyMethod(typeof(Achtung), nameof(PostGetSingleOption)));
            }
        }

        private static void PostGetSingleOption(ref FloatMenuOption __result)
        {
            if (MP.IsInMultiplayer)
                __result = null;
        }

        #endregion

        #region Runtime work type short hash (point 7)

        // Two triggers for one pass, so a PC never depends on Achtung's own call completing: Game.FinalizeInit (after every
        // load; Achtung adds the def in World.ExposeData during the load) and a finalizer on DynamicWorkTypes.AddWorkTypeDef
        // (the settings toggle adds it mid-game; a finalizer also runs when the original throws after DefDatabase.Add).
        private static void PatchRuntimeWorkType(ModContentPack mod)
        {
            MpCompat.harmony.Patch(GetDeclaredMethod(typeof(Game), nameof(Game.FinalizeInit)),
                postfix: new HarmonyMethod(typeof(Achtung), nameof(GiveRuntimeWorkTypesShortHashes)));

            try
            {
                // Achtung's own copy: Brrainz helper classes are shared source, other mods can carry a type of the same name
                var dynamicWorkTypes = mod.assemblies.loadedAssemblies
                                           .Select(assembly => assembly.GetType("Brrainz.DynamicWorkTypes"))
                                           .FirstOrDefault(type => type != null)
                                       ?? throw new TypeLoadException($"{LogPrefix}Brrainz.DynamicWorkTypes not found in Achtung's assemblies");
                var addWorkTypeDef = GetDeclaredMethod(dynamicWorkTypes, "AddWorkTypeDef", typeof(WorkTypeDef), typeof(WorkTypeDef), typeof(WorkGiverDef));
                MpCompat.harmony.Patch(addWorkTypeDef, finalizer: new HarmonyMethod(typeof(Achtung), nameof(GiveRuntimeWorkTypesShortHashes)));
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}a Rescuing work type turned on in Achtung's settings during a game gets its short hash only at the next load: {e}");
            }
        }

        // Every WorkTypeDef still at short hash 0 (made after startup hashing) gets the hash Verse.ShortHashGiver.GiveShortHash
        // would give it, in defName order like the game: the same work type list on every peer gives the same hashes, and no
        // def is left at 0 (InitializeShortHashDictionary adds every def, so one left at 0 would answer GetByShortHash(0)).
        private static void GiveRuntimeWorkTypesShortHashes()
        {
            var defs = DefDatabase<WorkTypeDef>.AllDefsListForReading;
            var unhashed = defs.Where(def => def.shortHash == 0).OrderBy(def => def.defName, StringComparer.Ordinal).ToList();
            if (unhashed.Count == 0)
                return;

            var taken = new HashSet<ushort>(defs.Select(def => def.shortHash).Where(hash => hash != 0));
            foreach (var def in unhashed)
            {
                var hash = (ushort)(GenText.StableStringHash(def.defName) % 65535);
                while (hash == 0 || taken.Contains(hash))
                    hash++;

                def.shortHash = hash;
                taken.Add(hash);
                Log.Message($"{LogPrefix}runtime work type {def.defName} given short hash {hash} ({defs.Count} work types); every PC must log the same");
            }

            DefDatabase<WorkTypeDef>.InitializeShortHashDictionary();
        }

        #endregion

        #region Drafting (point 6)

        private static void PatchDrafting()
        {
            // Newer Achtung syncs drafting itself (Tools.SetDraftStatus(Pawn, bool, bool localOnly) routes to
            // MultiplayerSupport.SetDraftStatus / CancelDrafting, both [SyncMethod]). Nothing to add then.
            var nativeSupport = AccessTools.TypeByName("AchtungMod.MultiplayerSupport");
            if (nativeSupport != null
                && AccessTools.DeclaredMethod(nativeSupport, "SetDraftStatus", new[] { typeof(Pawn), typeof(bool) }) != null
                && AccessTools.DeclaredMethod(nativeSupport, "CancelDrafting", new[] { typeof(List<Pawn>), typeof(List<bool>) }) != null)
            {
                Log.Message($"{LogPrefix}drafting sync is built into this Achtung (MultiplayerSupport.SetDraftStatus/CancelDrafting), compat drafting patches skipped, registered.");
                return;
            }

            var toolsType = FindType("AchtungMod.Tools");
            var colonistType = FindType("AchtungMod.Colonist");
            var multiActionsType = FindType("AchtungMod.MultiActions");

            colonistPawnField = GetInstanceField(colonistType, "pawn", typeof(Pawn));
            colonistOriginalDraftField = GetInstanceField(colonistType, "originalDraftStatus", typeof(bool));
            getDraftingStatusMethod = GetDeclaredMethod(toolsType, "GetDraftingStatus", typeof(Pawn));
            var setDraftStatus = GetDeclaredMethod(toolsType, "SetDraftStatus", typeof(Pawn), typeof(bool));
            var cancelDrafting = GetDeclaredMethod(toolsType, "CancelDrafting", typeof(List<>).MakeGenericType(colonistType));
            var addColonist = GetDeclaredMethod(multiActionsType, "AddColonist", colonistType);
            if (setDraftStatus.ReturnType != typeof(bool) || getDraftingStatusMethod.ReturnType != typeof(bool))
                throw new MissingMethodException($"{LogPrefix}Tools.SetDraftStatus/GetDraftingStatus do not return bool");

            MP.RegisterSyncMethod(typeof(Achtung), nameof(SyncedCancelDrafting)).CancelIfAnyArgNull();

            MpCompat.harmony.Patch(addColonist,
                prefix: new HarmonyMethod(typeof(Achtung), nameof(PreAddColonist)),
                finalizer: new HarmonyMethod(typeof(Achtung), nameof(FinalizeAddColonist)));
            MpCompat.harmony.Patch(setDraftStatus, prefix: new HarmonyMethod(typeof(Achtung), nameof(PreSetDraftStatus)));
            MpCompat.harmony.Patch(cancelDrafting, prefix: new HarmonyMethod(typeof(Achtung), nameof(PreCancelDrafting)));
        }

        private static void PreAddColonist() => inAddColonist = true;

        private static void FinalizeAddColonist() => inAddColonist = false;

        // Returns the previous drafted state, like the original. Interface only; the what-if flip in AddColonist and
        // everything inside a synced command keep the direct write.
        private static bool PreSetDraftStatus(Pawn __0, bool __1, ref bool __result)
        {
            if (!MP.IsInMultiplayer || inAddColonist || MP.IsExecutingSyncCommand || __0 == null)
                return true;

            var was = (bool)getDraftingStatusMethod.Invoke(null, new object[] { __0 });
            if (was != __1)
                __0.drafter.Drafted = __1; // synced by MP: sends the command, nothing is applied here yet
            __result = was;
            return false;
        }

        private static bool PreCancelDrafting(object __0)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __0 is not IEnumerable colonists)
                return true;

            var gotDrafted = false;
            var gotUndrafted = false;
            foreach (var colonist in colonists)
            {
                var pawn = (Pawn)colonistPawnField.GetValue(colonist);
                if (pawn == null)
                    continue;

                var original = (bool)colonistOriginalDraftField.GetValue(colonist);
                var was = pawn.Drafted;
                if (original && !was)
                    gotDrafted = true;
                if (!original && was)
                    gotUndrafted = true;

                SyncedCancelDrafting(pawn, original);
            }

            if (gotDrafted)
                SoundDefOf.DraftOn.PlayOneShotOnCamera();
            if (gotUndrafted)
                SoundDefOf.DraftOff.PlayOneShotOnCamera();
            return false;
        }

        // Tools.CancelDrafting for one colonist, minus the sounds.
        private static void SyncedCancelDrafting(Pawn pawn, bool originalDrafted)
        {
            if (pawn.drafter != null && pawn.drafter.Drafted != originalDrafted)
                pawn.drafter.Drafted = originalDrafted;

            pawn.mindState?.priorityWork?.Clear();
            if (pawn.jobs?.curJob != null && pawn.jobs.IsCurrentJobPlayerInterruptible())
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
        }

        #endregion

        #region UI work probes (point 8 / row 588)

        private struct MakingForPin
        {
            public bool pinned;
            public Pawn prev;
        }

        private static void PatchUiProbes()
        {
            var forcedExt = AccessTools.TypeByName("AchtungMod.ForcedExtensions");
            if (forcedExt == null)
            {
                Log.Error($"{LogPrefix}row 588: AchtungMod.ForcedExtensions not found; UI work-probe makingFor pin skipped.");
                return;
            }

            var getThingJob = AccessTools.DeclaredMethod(
                forcedExt,
                "GetThingJob",
                [typeof(Thing), typeof(Pawn), typeof(WorkGiver_Scanner), typeof(bool), typeof(Thing)]);
            var getCellJob = AccessTools.DeclaredMethod(
                forcedExt,
                "GetCellJob",
                [typeof(IntVec3), typeof(Pawn), typeof(WorkGiver_Scanner), typeof(bool), typeof(Thing)]);

            if (getThingJob == null || getCellJob == null)
            {
                Log.Error($"{LogPrefix}row 588: AchtungMod.ForcedExtensions.GetThingJob/GetCellJob missing (thing={getThingJob != null}, cell={getCellJob != null}); UI work-probe makingFor pin skipped.");
                return;
            }

            MpCompat.harmony.Patch(
                getThingJob,
                prefix: new HarmonyMethod(typeof(Achtung), nameof(PreUiWorkProbe)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(Achtung), nameof(FinUiWorkProbe)) { priority = Priority.Last });
            MpCompat.harmony.Patch(
                getCellJob,
                prefix: new HarmonyMethod(typeof(Achtung), nameof(PreUiWorkProbe)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(Achtung), nameof(FinUiWorkProbe)) { priority = Priority.Last });
        }

        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        private static void PreUiWorkProbe(Pawn __1, ref MakingForPin __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || LabOff.Row(588) || __1 == null || FloatMenuMakerMap.makingFor == __1)
                return;

            __state = new MakingForPin { pinned = true, prev = FloatMenuMakerMap.makingFor };
            FloatMenuMakerMap.makingFor = __1;
        }

        [HarmonyFinalizer, HarmonyPriority(Priority.Last)]
        private static void FinUiWorkProbe(MakingForPin __state)
        {
            if (__state.pinned)
                FloatMenuMakerMap.makingFor = __state.prev;
        }

        #endregion

        #region Helpers

        private static Type FindType(string name)
            => AccessTools.TypeByName(name) ?? throw new TypeLoadException($"{LogPrefix}type {name} not found");

        private static MethodInfo GetDeclaredMethod(Type type, string name)
            => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);

        private static MethodInfo GetDeclaredMethod(Type type, string name, params Type[] parameters)
            => AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

        private static FieldInfo GetInstanceField(Type type, string name, Type expectedType)
        {
            var field = AccessTools.DeclaredField(type, name);
            if (field == null || field.IsStatic)
                throw new MissingFieldException(type.FullName, name);
            if (expectedType != null && field.FieldType != expectedType)
                throw new MissingFieldException($"{LogPrefix}{type.FullName}.{name} is {field.FieldType}, expected {expectedType}");
            return field;
        }

        #endregion
    }
}
