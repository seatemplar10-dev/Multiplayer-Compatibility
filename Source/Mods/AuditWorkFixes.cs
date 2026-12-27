using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Profile;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Shared logging and safe-patching helpers for the 7 audit work-tick / work-tab / schedule / bill / hauling fixes.
    /// Every patch in this file is a strict no-op in single-player (<c>!MP.IsInMultiplayer</c>), guards against null
    /// reflection targets without throwing at startup, and uses only MP-serializable parameter types in synced methods.
    /// </summary>
    internal static class AuditWorkUtil
    {
        public const string Tag = "[MPCompat - AuditWork] ";

        public static bool Patch(
            MethodBase target,
            Type owner,
            string prefix = null,
            string postfix = null,
            string finalizer = null,
            int prefixPriority = Priority.Normal,
            string[] prefixBefore = null,
            string label = null)
        {
            if (target == null)
            {
                Log.Warning(Tag + (label ?? "unknown target") + ": method not found, skipped");
                return false;
            }
            try
            {
                HarmonyMethod pre = prefix == null ? null : new HarmonyMethod(owner, prefix) { priority = prefixPriority, before = prefixBefore };
                HarmonyMethod post = postfix == null ? null : new HarmonyMethod(owner, postfix);
                HarmonyMethod fin = finalizer == null ? null : new HarmonyMethod(owner, finalizer);
                MpCompat.harmony.Patch(target, prefix: pre, postfix: post, finalizer: fin);
                return true;
            }
            catch (Exception e)
            {
                Log.Error(Tag + (label ?? target.Name) + ": patch failed: " + e);
                return false;
            }
        }

        public static bool RegSync(MethodInfo mi, string label)
        {
            if (mi == null)
            {
                Log.Warning(Tag + label + ": method not found, sync skipped");
                return false;
            }
            try
            {
                MP.RegisterSyncMethod(mi);
                return true;
            }
            catch (Exception e)
            {
                Log.Error(Tag + label + ": RegisterSyncMethod failed: " + e);
                return false;
            }
        }
    }

    // =========================================================================
    // 1. mazo.schedules (Schedule Everything!)
    // =========================================================================

    /// <summary>
    /// Schedule Everything! (<c>mazo.schedules</c>):
    /// <c>MazoScheduleMod.GameComponent_MazoSchedule.GameComponentTick</c> called <c>GenLocalDate.HourOfDay(Find.CurrentMap)</c>
    /// (per-PC viewed map; NRE on world map) and <c>PawnsFinder.AllMaps_FreeColonistsSpawned</c> (empty under multifaction
    /// spectator), and kept <c>originalPriorities</c>/<c>lastHour</c> unsaved.
    /// Fix: in MP, replace <c>GameComponentTick</c> with a deterministic 60-tick loop over all maps and all real player
    /// free colonists using each pawn's own <c>GenLocalDate.HourOfDay((Thing)p)</c>, and persist <c>originalPriorities</c>,
    /// per-pawn tracked hours, and the host's <c>worktypeTargetPriority</c> map across MP save/resync in
    /// <see cref="AuditMazoSchedulesSyncComp"/>.
    /// </summary>
    [MpCompatFor("mazo.schedules")]
    internal class AuditMazoSchedules
    {
        internal static bool Active;
        internal static Type CompType;
        private static FieldInfo origPrioritiesField;
        private static FieldInfo assignmentWorkMapField;
        private static FieldInfo modSettingsField;
        private static FieldInfo targetPriorityField;

        public AuditMazoSchedules(ModContentPack mod)
        {
            try
            {
                CompType = AccessTools.TypeByName("MazoScheduleMod.GameComponent_MazoSchedule");
                var modType = AccessTools.TypeByName("MazoScheduleMod.MazoScheduleMod");
                var settingsType = AccessTools.TypeByName("MazoScheduleMod.MazoScheduleModSettings");
                if (CompType == null || modType == null || settingsType == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "mazo.schedules: core types not found");
                    return;
                }

                origPrioritiesField = AccessTools.Field(CompType, "originalPriorities");
                assignmentWorkMapField = AccessTools.Field(CompType, "AssignmentWorkMap");
                modSettingsField = AccessTools.Field(modType, "Settings");
                targetPriorityField = AccessTools.Field(settingsType, "worktypeTargetPriority");

                var tickMethod = AccessTools.Method(CompType, "GameComponentTick");
                if (origPrioritiesField == null || assignmentWorkMapField == null || tickMethod == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "mazo.schedules: required members missing");
                    return;
                }

                AuditWorkUtil.Patch(tickMethod, typeof(AuditMazoSchedules), prefix: nameof(PreGameComponentTick), label: "mazo.schedules GameComponentTick");
                AuditWorkUtil.Patch(AccessTools.Method(typeof(Game), nameof(Game.LoadGame)), typeof(AuditMazoSchedules), prefix: nameof(ResetState), label: "mazo.schedules LoadGame");
                AuditWorkUtil.Patch(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)), typeof(AuditMazoSchedules), prefix: nameof(ResetState), label: "mazo.schedules InitNewGame");
                AuditWorkUtil.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)), typeof(AuditMazoSchedules), postfix: nameof(ClearInstance), label: "mazo.schedules ClearAll");

                Active = true;
                Log.Message(AuditWorkUtil.Tag + "mazo.schedules: deterministic per-pawn tick + MP resync persistence active");
            }
            catch (Exception e)
            {
                Log.Error(AuditWorkUtil.Tag + "mazo.schedules init failed: " + e);
            }
        }

        internal static Dictionary<(Pawn, WorkTypeDef), int> GetOriginalPriorities(object mazoComp)
        {
            return mazoComp == null ? null : origPrioritiesField?.GetValue(mazoComp) as Dictionary<(Pawn, WorkTypeDef), int>;
        }

        internal static Dictionary<string, int> GetSettingsTargetPriorities()
        {
            var settings = modSettingsField?.GetValue(null);
            return settings == null ? null : targetPriorityField?.GetValue(settings) as Dictionary<string, int>;
        }

        private static void ResetState()
        {
            AuditMazoSchedulesSyncComp.Instance?.ResetRuntime();
        }

        private static void ClearInstance()
        {
            AuditMazoSchedulesSyncComp.Instance?.ResetRuntime();
            AuditMazoSchedulesSyncComp.Instance = null;
        }

        private static bool PreGameComponentTick(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (Find.TickManager == null || Find.TickManager.TicksGame % 60 != 0)
                return false;

            var maps = Find.Maps;
            if (maps == null || maps.Count == 0)
                return false;

            var orig = GetOriginalPriorities(__instance);
            var workMap = assignmentWorkMapField?.GetValue(null) as Dictionary<string, WorkTypeDef>;
            if (orig == null || workMap == null || workMap.Count == 0)
                return false;

            var syncComp = AuditMazoSchedulesSyncComp.Instance ?? Current.Game?.GetComponent<AuditMazoSchedulesSyncComp>();
            if (syncComp == null)
                return false;

            var targetPrios = syncComp.GetOrSnapshotTargetPriorities();

            for (int m = 0; m < maps.Count; m++)
            {
                var spawned = maps[m]?.mapPawns?.AllPawnsSpawned;
                if (spawned == null)
                    continue;

                for (int i = 0; i < spawned.Count; i++)
                {
                    Pawn p = spawned[i];
                    if (p == null || p.Destroyed || p.Faction == null || !p.Faction.IsPlayer || !p.IsFreeColonist)
                        continue;
                    if (p.workSettings == null || !p.workSettings.EverWork || p.timetable == null)
                        continue;

                    int hour = GenLocalDate.HourOfDay((Thing)p);
                    if (syncComp.LastPawnHour.TryGetValue(p, out int prevHour) && prevHour == hour)
                        continue;

                    syncComp.LastPawnHour[p] = hour;

                    TimeAssignmentDef currentAssignment = p.timetable.CurrentAssignment;
                    if (currentAssignment == null || string.IsNullOrEmpty(currentAssignment.defName))
                        continue;

                    string curDefName = currentAssignment.defName;
                    foreach (var kv in workMap)
                    {
                        WorkTypeDef wt = kv.Value;
                        if (wt == null)
                            continue;

                        var key = (p, wt);
                        if (curDefName == kv.Key)
                        {
                            if (!orig.ContainsKey(key))
                                orig[key] = p.workSettings.GetPriority(wt);

                            if (!p.WorkTypeIsDisabled(wt))
                            {
                                int prio = (targetPrios != null && targetPrios.TryGetValue(kv.Key, out int configured))
                                    ? configured
                                    : 1;
                                p.workSettings.SetPriority(wt, prio);
                            }
                        }
                        else if (orig.TryGetValue(key, out int savedPrio))
                        {
                            if (savedPrio == 0 || !p.WorkTypeIsDisabled(wt))
                                p.workSettings.SetPriority(wt, savedPrio);
                            orig.Remove(key);
                        }
                    }
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Persists <c>GameComponent_MazoSchedule.originalPriorities</c>, per-pawn hour latches, and host
    /// <c>worktypeTargetPriority</c> across MP saves/resyncs. Inert when <c>mazo.schedules</c> is not loaded or in SP.
    /// </summary>
    public class AuditMazoSchedulesSyncComp : GameComponent
    {
        internal static AuditMazoSchedulesSyncComp Instance;

        private readonly Game game;
        internal readonly Dictionary<Pawn, int> LastPawnHour = new Dictionary<Pawn, int>();
        private Dictionary<string, int> syncedTargetPriorities;

        private List<Pawn> origPawns;
        private List<WorkTypeDef> origWorks;
        private List<int> origPrios;
        private List<Pawn> hourPawns;
        private List<int> hourVals;

        public AuditMazoSchedulesSyncComp(Game game)
        {
            this.game = game;
            Instance = this;
        }

        internal void ResetRuntime()
        {
            LastPawnHour.Clear();
            syncedTargetPriorities = null;
        }

        internal Dictionary<string, int> GetOrSnapshotTargetPriorities()
        {
            if (syncedTargetPriorities == null)
            {
                var live = AuditMazoSchedules.GetSettingsTargetPriorities();
                syncedTargetPriorities = live != null
                    ? new Dictionary<string, int>(live)
                    : new Dictionary<string, int>();
            }
            return syncedTargetPriorities;
        }

        public override void ExposeData()
        {
            if (!AuditMazoSchedules.Active || !MP.IsInMultiplayer)
                return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                origPawns = new List<Pawn>();
                origWorks = new List<WorkTypeDef>();
                origPrios = new List<int>();

                var mazoComp = (game ?? Current.Game)?.GetComponent(AuditMazoSchedules.CompType);
                var orig = AuditMazoSchedules.GetOriginalPriorities(mazoComp);
                if (orig != null)
                {
                    foreach (var kv in orig)
                    {
                        Pawn p = kv.Key.Item1;
                        WorkTypeDef wt = kv.Key.Item2;
                        if (p != null && !p.Destroyed && !p.Discarded && wt != null)
                        {
                            origPawns.Add(p);
                            origWorks.Add(wt);
                            origPrios.Add(kv.Value);
                        }
                    }
                }

                hourPawns = new List<Pawn>();
                hourVals = new List<int>();
                foreach (var kv in LastPawnHour)
                {
                    if (kv.Key != null && !kv.Key.Destroyed && !kv.Key.Discarded)
                    {
                        hourPawns.Add(kv.Key);
                        hourVals.Add(kv.Value);
                    }
                }

                GetOrSnapshotTargetPriorities();
            }

            Scribe_Collections.Look(ref origPawns, "mpAuditMazo_origPawns", LookMode.Reference);
            Scribe_Collections.Look(ref origWorks, "mpAuditMazo_origWorks", LookMode.Def);
            Scribe_Collections.Look(ref origPrios, "mpAuditMazo_origPrios", LookMode.Value);
            Scribe_Collections.Look(ref hourPawns, "mpAuditMazo_hourPawns", LookMode.Reference);
            Scribe_Collections.Look(ref hourVals, "mpAuditMazo_hourVals", LookMode.Value);
            Scribe_Collections.Look(ref syncedTargetPriorities, "mpAuditMazo_targetPrios", LookMode.Value, LookMode.Value);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                var mazoComp = (game ?? Current.Game)?.GetComponent(AuditMazoSchedules.CompType);
                var orig = AuditMazoSchedules.GetOriginalPriorities(mazoComp);
                if (orig != null)
                {
                    orig.Clear();
                    if (origPawns != null && origWorks != null && origPrios != null)
                    {
                        int n = Math.Min(origPawns.Count, Math.Min(origWorks.Count, origPrios.Count));
                        for (int i = 0; i < n; i++)
                        {
                            Pawn p = origPawns[i];
                            WorkTypeDef wt = origWorks[i];
                            if (p != null && !p.Destroyed && wt != null)
                                orig[(p, wt)] = origPrios[i];
                        }
                    }
                }

                LastPawnHour.Clear();
                if (hourPawns != null && hourVals != null)
                {
                    int n = Math.Min(hourPawns.Count, hourVals.Count);
                    for (int i = 0; i < n; i++)
                    {
                        Pawn p = hourPawns[i];
                        if (p != null && !p.Destroyed)
                            LastPawnHour[p] = hourVals[i];
                    }
                }

                origPawns = null;
                origWorks = null;
                origPrios = null;
                hourPawns = null;
                hourVals = null;
            }
        }
    }

    // =========================================================================
    // 2. lazyfridaystudio.uirethemed.work ([LFS] UI Rethemed - Work)
    // =========================================================================

    /// <summary>
    /// [LFS] UI Rethemed - Work (<c>lazyfridaystudio.uirethemed.work</c>):
    /// <list type="bullet">
    ///   <item>Bug A (multifaction): <c>TaskPriorities.GameComponentTick</c> and <c>WorkSchedules.GameComponentTick</c>
    ///     call <c>Priorities.PlayerPawns()</c> which filters by <c>item.Faction == Faction.OfPlayer</c> (spectator in
    ///     multifaction). Fixed via a <c>[ThreadStatic]</c> depth guard around both ticks so <c>PlayerPawns()</c> returns
    ///     all real player humanlike working pawns during those ticks without affecting UI tab filtering.</item>
    ///   <item>Bug B (UI sync): Intercepts all UI-callable mutations on <c>Hours</c> (<c>Write</c>, <c>WriteDay</c>,
    ///     <c>Remove</c>, <c>Restore</c>), <c>Tasks</c> (<c>Write</c>, <c>ClearDay</c>, <c>RemoveHours</c>, <c>Restore</c>),
    ///     <c>Priorities.Rescale</c>, and <c>WorkRoles</c> (<c>SetRoles</c>, <c>Forget</c>) and routes them through
    ///     registered synced wrappers taking only serializable types. Normal whole-day <c>Hours.Write</c> with no existing
    ///     schedule passes straight through to vanilla <c>Pawn_WorkSettings.SetPriority</c> (already synced by MP) to avoid
    ///     double-syncing.</item>
    /// </list>
    /// Note: <c>WorkTab.ToggleManual</c> is already synced in <c>FullCustB2.cs</c>.
    /// </summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.work")]
    internal class AuditUIRethemedWork
    {
        [ThreadStatic] private static int allPlayerPawnsDepth;

        // Cached reflection handles
        private static MethodInfo prioritiesRawM;
        private static MethodInfo prioritiesRescaleM;

        private static MethodInfo wsOfGetter;
        private static MethodInfo wsForM;
        private static MethodInfo wsTidyM;
        private static FieldInfo pawnHoursJobsF;

        private static MethodInfo tpOfGetter;
        private static MethodInfo tpForM;
        private static FieldInfo pawnTasksDictF;

        private static FieldInfo hoursPickedF;
        private static MethodInfo hoursWholeDayGetter;
        private static MethodInfo hoursReadyM;
        private static MethodInfo hoursWriteDayM;
        private static MethodInfo hoursRemoveM;
        private static MethodInfo hoursRestoreM;

        private static MethodInfo tasksWriteM;
        private static MethodInfo tasksClearDayM;
        private static MethodInfo tasksRemoveHoursM;
        private static MethodInfo tasksRestoreM;

        private static MethodInfo workRolesOfGetter;
        private static FieldInfo workRolesScaleF;
        private static MethodInfo workRolesRolesOfM;
        private static MethodInfo workRolesSetRolesM;
        private static MethodInfo workRolesForgetM;

        private static MethodInfo workDataSetDirtyM;
        private static MethodInfo workFilterSetDirtyM;
        private static MethodInfo journalNoteM;
        private static MethodInfo undoNoteRolesM;

        public AuditUIRethemedWork(ModContentPack mod)
        {
            try
            {
                var prioritiesT = AccessTools.TypeByName("UIRethemed.Work.Priorities");
                var taskPriosT = AccessTools.TypeByName("UIRethemed.Work.TaskPriorities");
                var workSchedT = AccessTools.TypeByName("UIRethemed.Work.WorkSchedules");
                var pawnHoursT = AccessTools.TypeByName("UIRethemed.Work.PawnHours");
                var pawnTasksT = AccessTools.TypeByName("UIRethemed.Work.PawnTasks");
                var hoursT = AccessTools.TypeByName("UIRethemed.Work.Hours");
                var tasksT = AccessTools.TypeByName("UIRethemed.Work.Tasks");
                var workRolesT = AccessTools.TypeByName("UIRethemed.Work.WorkRoles");
                var workDataT = AccessTools.TypeByName("UIRethemed.Work.WorkData");
                var workFilterT = AccessTools.TypeByName("UIRethemed.Work.WorkFilter");
                var journalT = AccessTools.TypeByName("UIRethemed.Work.PriorityJournal");
                var undoT = AccessTools.TypeByName("UIRethemed.Work.UndoHistory");

                if (prioritiesT == null || taskPriosT == null || workSchedT == null || hoursT == null || tasksT == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "uirethemed.work: core types not found");
                    return;
                }

                prioritiesRawM = AccessTools.Method(prioritiesT, "Raw", new[] { typeof(Pawn_WorkSettings), typeof(WorkTypeDef) });
                prioritiesRescaleM = AccessTools.Method(prioritiesT, "Rescale", new[] { typeof(int), typeof(int) });

                wsOfGetter = AccessTools.PropertyGetter(workSchedT, "Of");
                wsForM = AccessTools.Method(workSchedT, "For", new[] { typeof(Pawn) });
                wsTidyM = AccessTools.Method(workSchedT, "Tidy", new[] { typeof(Pawn) });
                pawnHoursJobsF = pawnHoursT == null ? null : AccessTools.Field(pawnHoursT, "jobs");

                tpOfGetter = AccessTools.PropertyGetter(taskPriosT, "Of");
                tpForM = AccessTools.Method(taskPriosT, "For", new[] { typeof(Pawn) });
                pawnTasksDictF = pawnTasksT == null ? null : AccessTools.Field(pawnTasksT, "tasks");

                hoursPickedF = AccessTools.Field(hoursT, "picked");
                hoursWholeDayGetter = AccessTools.PropertyGetter(hoursT, "WholeDay");
                hoursReadyM = AccessTools.Method(hoursT, "Ready", Type.EmptyTypes);
                var hoursWriteM = AccessTools.Method(hoursT, "Write", new[] { typeof(Pawn), typeof(WorkTypeDef), typeof(int) });
                hoursWriteDayM = AccessTools.Method(hoursT, "WriteDay", new[] { typeof(Pawn), typeof(WorkTypeDef), typeof(int[]) });
                hoursRemoveM = AccessTools.Method(hoursT, "Remove", new[] { typeof(Pawn), typeof(WorkTypeDef) });
                hoursRestoreM = AccessTools.Method(hoursT, "Restore", new[] { typeof(Pawn), typeof(WorkTypeDef), typeof(int), typeof(int[]) });

                tasksWriteM = AccessTools.Method(tasksT, "Write", new[] { typeof(Pawn), typeof(WorkTypeDef), typeof(List<WorkGiverDef>), typeof(int[]), typeof(int[][]) });
                tasksClearDayM = AccessTools.Method(tasksT, "ClearDay", new[] { typeof(Pawn), typeof(WorkGiverDef) });
                tasksRemoveHoursM = AccessTools.Method(tasksT, "RemoveHours", new[] { typeof(Pawn), typeof(WorkGiverDef) });
                tasksRestoreM = AccessTools.Method(tasksT, "Restore", new[] { typeof(Pawn), typeof(WorkTypeDef), typeof(Dictionary<WorkGiverDef, int[]>) });

                if (workRolesT != null)
                {
                    workRolesOfGetter = AccessTools.PropertyGetter(workRolesT, "Of");
                    workRolesScaleF = AccessTools.Field(workRolesT, "scale");
                    workRolesRolesOfM = AccessTools.Method(workRolesT, "RolesOf", new[] { typeof(Pawn) });
                    workRolesSetRolesM = AccessTools.Method(workRolesT, "SetRoles", new[] { typeof(Pawn), typeof(IEnumerable<string>) });
                    workRolesForgetM = AccessTools.Method(workRolesT, "Forget", new[] { typeof(string) });
                }

                workDataSetDirtyM = workDataT == null ? null : AccessTools.Method(workDataT, "SetDirty", Type.EmptyTypes);
                workFilterSetDirtyM = workFilterT == null ? null : AccessTools.Method(workFilterT, "SetDirty", Type.EmptyTypes);
                journalNoteM = journalT == null ? null : AccessTools.Method(journalT, "Note", new[] { typeof(Pawn), typeof(WorkTypeDef) });
                undoNoteRolesM = undoT == null ? null : AccessTools.Method(undoT, "NoteRoles", new[] { typeof(Pawn), typeof(string[]) });

                // Bug A: multifaction PlayerPawns inside GameComponentTick
                AuditWorkUtil.Patch(AccessTools.Method(taskPriosT, "GameComponentTick"), typeof(AuditUIRethemedWork),
                    prefix: nameof(PreSimTick), finalizer: nameof(FinSimTick), label: "uirethemed.work TaskPriorities.GameComponentTick");
                AuditWorkUtil.Patch(AccessTools.Method(workSchedT, "GameComponentTick"), typeof(AuditUIRethemedWork),
                    prefix: nameof(PreSimTick), finalizer: nameof(FinSimTick), label: "uirethemed.work WorkSchedules.GameComponentTick");
                AuditWorkUtil.Patch(AccessTools.Method(prioritiesT, "PlayerPawns"), typeof(AuditUIRethemedWork),
                    prefix: nameof(PrePlayerPawns), label: "uirethemed.work Priorities.PlayerPawns");

                // Bug B: register synced static writers
                var me = typeof(AuditUIRethemedWork);
                MP.RegisterSyncMethod(me, nameof(SyncClearScheduleAndSetPriority));
                MP.RegisterSyncMethod(me, nameof(SyncWriteHourDay));
                MP.RegisterSyncMethod(me, nameof(SyncRemoveHour));
                MP.RegisterSyncMethod(me, nameof(SyncRestoreHour));
                MP.RegisterSyncMethod(me, nameof(SyncWriteTasks));
                MP.RegisterSyncMethod(me, nameof(SyncClearTaskDay));
                MP.RegisterSyncMethod(me, nameof(SyncRemoveTaskHours));
                MP.RegisterSyncMethod(me, nameof(SyncRestoreTasks));
                MP.RegisterSyncMethod(me, nameof(SyncRescale));
                MP.RegisterSyncMethod(me, nameof(SyncSetRoles));
                MP.RegisterSyncMethod(me, nameof(SyncForgetRole));

                // Bug B: intercept UI mutation entry points
                AuditWorkUtil.Patch(hoursWriteM, me, prefix: nameof(PreHoursWrite), label: "uirethemed.work Hours.Write");
                AuditWorkUtil.Patch(hoursWriteDayM, me, prefix: nameof(PreHoursWriteDay), label: "uirethemed.work Hours.WriteDay");
                AuditWorkUtil.Patch(hoursRemoveM, me, prefix: nameof(PreHoursRemove), label: "uirethemed.work Hours.Remove");
                AuditWorkUtil.Patch(hoursRestoreM, me, prefix: nameof(PreHoursRestore), label: "uirethemed.work Hours.Restore");
                AuditWorkUtil.Patch(tasksWriteM, me, prefix: nameof(PreTasksWrite), label: "uirethemed.work Tasks.Write");
                AuditWorkUtil.Patch(tasksClearDayM, me, prefix: nameof(PreTasksClearDay), label: "uirethemed.work Tasks.ClearDay");
                AuditWorkUtil.Patch(tasksRemoveHoursM, me, prefix: nameof(PreTasksRemoveHours), label: "uirethemed.work Tasks.RemoveHours");
                AuditWorkUtil.Patch(tasksRestoreM, me, prefix: nameof(PreTasksRestore), label: "uirethemed.work Tasks.Restore");
                AuditWorkUtil.Patch(prioritiesRescaleM, me, prefix: nameof(PreRescale), label: "uirethemed.work Priorities.Rescale");
                if (workRolesSetRolesM != null)
                    AuditWorkUtil.Patch(workRolesSetRolesM, me, prefix: nameof(PreWorkRolesSetRoles), label: "uirethemed.work WorkRoles.SetRoles");
                if (workRolesForgetM != null)
                    AuditWorkUtil.Patch(workRolesForgetM, me, prefix: nameof(PreWorkRolesForget), label: "uirethemed.work WorkRoles.Forget");
                if (workRolesT != null)
                {
                    var loadedGameM = AccessTools.DeclaredMethod(workRolesT, "LoadedGame", Type.EmptyTypes);
                    AuditWorkUtil.Patch(loadedGameM, me, prefix: nameof(PreWorkRolesLoadedGame), prefixPriority: Priority.First, label: "uirethemed.work WorkRoles.LoadedGame");
                }

                var workTabT = AccessTools.TypeByName("UIRethemed.Work.WorkTab");
                var toggleManualM = workTabT == null ? null : AccessTools.DeclaredMethod(workTabT, "ToggleManual", Type.EmptyTypes);
                if (toggleManualM != null)
                    AuditWorkUtil.Patch(toggleManualM, me, postfix: nameof(PostWorkTabToggleManual), label: "uirethemed.work WorkTab.ToggleManual");

                Log.Message(AuditWorkUtil.Tag + "uirethemed.work: multifaction PlayerPawns tick fix + Hours/Tasks/Rescale/WorkRoles/ToggleManual sync active");
            }
            catch (Exception e)
            {
                Log.Error(AuditWorkUtil.Tag + "uirethemed.work init failed: " + e);
            }
        }

        // ---- Bug A: Multifaction PlayerPawns during sim ticks ----

        private static void PreSimTick(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer)
                return;
            allPlayerPawnsDepth++;
            __state = true;
        }

        private static void FinSimTick(bool __state)
        {
            if (__state && allPlayerPawnsDepth > 0)
                allPlayerPawnsDepth--;
        }

        private static bool PrePlayerPawns(ref IEnumerable<Pawn> __result)
        {
            if (!MP.IsInMultiplayer || allPlayerPawnsDepth <= 0)
                return true;

            var list = new List<Pawn>();
            foreach (Pawn p in PawnsFinder.AllMapsWorldAndTemporary_Alive)
            {
                if (p != null && !p.Dead && p.Faction != null && p.Faction.IsPlayer
                    && p.RaceProps != null && p.RaceProps.Humanlike
                    && p.workSettings != null && p.workSettings.EverWork)
                {
                    list.Add(p);
                }
            }
            __result = list;
            return false;
        }

        // ---- Reflection helpers ----

        private static int[] GetExistingHourDay(Pawn pawn, WorkTypeDef work)
        {
            var ws = wsOfGetter?.Invoke(null, null);
            var ph = ws == null ? null : wsForM?.Invoke(ws, new object[] { pawn });
            var jobs = ph == null ? null : pawnHoursJobsF?.GetValue(ph) as Dictionary<WorkTypeDef, int[]>;
            return jobs != null && jobs.TryGetValue(work, out var day) ? day : null;
        }

        private static int[] GetExistingTaskDay(Pawn pawn, WorkGiverDef task)
        {
            var tp = tpOfGetter?.Invoke(null, null);
            var pt = tp == null ? null : tpForM?.Invoke(tp, new object[] { pawn });
            var dict = pt == null ? null : pawnTasksDictF?.GetValue(pt) as Dictionary<WorkGiverDef, int[]>;
            return dict != null && dict.TryGetValue(task, out var day) ? day : null;
        }

        private static bool IsUniform(int[] day)
        {
            if (day == null || day.Length == 0) return true;
            for (int i = 1; i < day.Length; i++)
                if (day[i] != day[0]) return false;
            return true;
        }

        private static bool ArraysEqual(int[] a, int[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static bool IsAllFollow(int[] day)
        {
            if (day == null) return true;
            for (int i = 0; i < day.Length; i++)
                if (day[i] >= 0) return false;
            return true;
        }

        // ---- Bug B: Hours prefixes & synced methods ----

        private static bool PreHoursWrite(Pawn pawn, WorkTypeDef work, int priority, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn?.workSettings == null || work == null || hoursReadyM == null || hoursWholeDayGetter == null || prioritiesRawM == null)
                return true;

            hoursReadyM.Invoke(null, null);
            bool wholeDay = (bool)hoursWholeDayGetter.Invoke(null, null);
            var ws = wsOfGetter?.Invoke(null, null);
            int[] existing = GetExistingHourDay(pawn, work);

            if (wholeDay || ws == null)
            {
                // Normal whole-day edit with no existing hourly schedule: let vanilla Pawn_WorkSettings.SetPriority
                // run so MP's built-in SetPriority sync handles it without double-syncing.
                if (existing == null)
                    return true;

                SyncClearScheduleAndSetPriority(pawn, work, priority);
                __result = true;
                return false;
            }

            bool[] picked = hoursPickedF?.GetValue(null) as bool[];
            if (picked == null || picked.Length < 24)
                return true;

            int[] day = existing != null ? (int[])existing.Clone() : new int[24];
            if (existing == null)
            {
                int raw = (int)prioritiesRawM.Invoke(null, new object[] { pawn.workSettings, work });
                for (int i = 0; i < 24; i++)
                    day[i] = raw;
            }

            bool changed = false;
            for (int j = 0; j < 24; j++)
            {
                if (picked[j] && day[j] != priority)
                {
                    day[j] = priority;
                    changed = true;
                }
            }
            if (!changed)
            {
                __result = false;
                return false;
            }

            if (IsUniform(day))
                SyncClearScheduleAndSetPriority(pawn, work, day[0]);
            else
                SyncWriteHourDay(pawn, work, day);

            __result = true;
            return false;
        }

        private static bool PreHoursWriteDay(Pawn pawn, WorkTypeDef work, int[] day, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn?.workSettings == null || work == null || day == null || day.Length != 24)
                return true;

            SyncWriteHourDay(pawn, work, (int[])day.Clone());
            __result = true;
            return false;
        }

        private static bool PreHoursRemove(Pawn pawn, WorkTypeDef work, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn == null || work == null)
            {
                __result = false;
                return false;
            }
            if (GetExistingHourDay(pawn, work) == null)
            {
                __result = false;
                return false;
            }

            journalNoteM?.Invoke(null, new object[] { pawn, work });
            SyncRemoveHour(pawn, work);
            __result = true;
            return false;
        }

        private static bool PreHoursRestore(Pawn pawn, WorkTypeDef work, int priority, int[] day)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn == null || work == null)
                return false;

            bool hasDay = day != null && day.Length == 24;
            SyncRestoreHour(pawn, work, priority, hasDay, hasDay ? (int[])day.Clone() : Array.Empty<int>());
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncClearScheduleAndSetPriority(Pawn pawn, WorkTypeDef work, int priority)
        {
            if (pawn?.workSettings == null || work == null)
                return;

            var ws = wsOfGetter?.Invoke(null, null);
            if (ws != null)
            {
                var ph = wsForM?.Invoke(ws, new object[] { pawn });
                var jobs = ph == null ? null : pawnHoursJobsF?.GetValue(ph) as Dictionary<WorkTypeDef, int[]>;
                if (jobs != null && jobs.Remove(work))
                    wsTidyM?.Invoke(ws, new object[] { pawn });
            }

            if (!pawn.WorkTypeIsDisabled(work) && prioritiesRawM != null)
            {
                int raw = (int)prioritiesRawM.Invoke(null, new object[] { pawn.workSettings, work });
                if (raw != priority)
                    pawn.workSettings.SetPriority(work, priority);
            }
            workDataSetDirtyM?.Invoke(null, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncWriteHourDay(Pawn pawn, WorkTypeDef work, int[] day)
        {
            if (pawn?.workSettings == null || work == null || day == null || day.Length != 24)
                return;
            hoursWriteDayM?.Invoke(null, new object[] { pawn, work, day });
            workDataSetDirtyM?.Invoke(null, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRemoveHour(Pawn pawn, WorkTypeDef work)
        {
            if (pawn?.workSettings == null || work == null)
                return;
            hoursRemoveM?.Invoke(null, new object[] { pawn, work });
            workDataSetDirtyM?.Invoke(null, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRestoreHour(Pawn pawn, WorkTypeDef work, int priority, bool hasDay, int[] day)
        {
            if (pawn?.workSettings == null || work == null)
                return;
            int[] arg = hasDay && day != null && day.Length == 24 ? (int[])day.Clone() : null;
            hoursRestoreM?.Invoke(null, new object[] { pawn, work, priority, arg });
            workDataSetDirtyM?.Invoke(null, null);
        }

        // ---- Bug B: Tasks prefixes & synced methods ----

        private static bool PreTasksWrite(Pawn pawn, WorkTypeDef work, List<WorkGiverDef> tasks, int[] job, int[][] days, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn?.workSettings == null || work == null || tasks == null || job == null || job.Length != 24 || days == null || days.Length != tasks.Count)
                return true;

            // Check if anything actually changes before dispatching a sync command.
            bool wouldChange = false;
            int[] existingJob = GetExistingHourDay(pawn, work);
            if (IsUniform(job))
            {
                if (existingJob != null)
                    wouldChange = true;
                else if (prioritiesRawM != null && (int)prioritiesRawM.Invoke(null, new object[] { pawn.workSettings, work }) != job[0])
                    wouldChange = true;
            }
            else if (existingJob == null || !ArraysEqual(existingJob, job))
            {
                wouldChange = true;
            }

            if (!wouldChange)
            {
                for (int i = 0; i < tasks.Count; i++)
                {
                    int[] cur = GetExistingTaskDay(pawn, tasks[i]);
                    if (IsAllFollow(days[i]))
                    {
                        if (cur != null) { wouldChange = true; break; }
                    }
                    else if (cur == null || !ArraysEqual(cur, days[i]))
                    {
                        wouldChange = true;
                        break;
                    }
                }
            }

            if (!wouldChange)
            {
                __result = false;
                return false;
            }

            int[] flat = new int[tasks.Count * 24];
            for (int i = 0; i < tasks.Count; i++)
            {
                int[] row = days[i];
                if (row != null && row.Length == 24)
                    Array.Copy(row, 0, flat, i * 24, 24);
                else
                    for (int h = 0; h < 24; h++) flat[i * 24 + h] = -1;
            }

            SyncWriteTasks(pawn, work, (int[])job.Clone(), flat);
            __result = true;
            return false;
        }

        private static bool PreTasksClearDay(Pawn pawn, WorkGiverDef task, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn == null || task == null || GetExistingTaskDay(pawn, task) == null)
            {
                __result = false;
                return false;
            }

            journalNoteM?.Invoke(null, new object[] { pawn, task.workType });
            SyncClearTaskDay(pawn, task);
            __result = true;
            return false;
        }

        private static bool PreTasksRemoveHours(Pawn pawn, WorkGiverDef task, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            int[] day = pawn == null || task == null ? null : GetExistingTaskDay(pawn, task);
            if (day == null || IsUniform(day))
            {
                __result = false;
                return false;
            }

            journalNoteM?.Invoke(null, new object[] { pawn, task.workType });
            SyncRemoveTaskHours(pawn, task);
            __result = true;
            return false;
        }

        private static bool PreTasksRestore(Pawn pawn, WorkTypeDef work, Dictionary<WorkGiverDef, int[]> copy)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn == null || work == null)
                return false;

            var keys = new List<WorkGiverDef>();
            var flat = new List<int>();
            if (copy != null)
            {
                foreach (var kv in copy)
                {
                    if (kv.Key == null || kv.Value == null || kv.Value.Length != 24)
                        continue;
                    keys.Add(kv.Key);
                    for (int h = 0; h < 24; h++)
                        flat.Add(kv.Value[h]);
                }
            }
            SyncRestoreTasks(pawn, work, keys, flat.ToArray());
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncWriteTasks(Pawn pawn, WorkTypeDef work, int[] job, int[] flatDays)
        {
            if (pawn?.workSettings == null || work == null || job == null || job.Length != 24 || flatDays == null)
                return;
            var tasks = work.workGiversByPriority;
            if (tasks == null || flatDays.Length != tasks.Count * 24)
                return;

            int[][] days = new int[tasks.Count][];
            for (int i = 0; i < tasks.Count; i++)
            {
                days[i] = new int[24];
                Array.Copy(flatDays, i * 24, days[i], 0, 24);
            }
            tasksWriteM?.Invoke(null, new object[] { pawn, work, tasks, job, days });
            workDataSetDirtyM?.Invoke(null, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncClearTaskDay(Pawn pawn, WorkGiverDef task)
        {
            if (pawn?.workSettings == null || task == null)
                return;
            tasksClearDayM?.Invoke(null, new object[] { pawn, task });
            workDataSetDirtyM?.Invoke(null, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRemoveTaskHours(Pawn pawn, WorkGiverDef task)
        {
            if (pawn?.workSettings == null || task == null)
                return;
            tasksRemoveHoursM?.Invoke(null, new object[] { pawn, task });
            workDataSetDirtyM?.Invoke(null, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRestoreTasks(Pawn pawn, WorkTypeDef work, List<WorkGiverDef> keys, int[] flatDays)
        {
            if (pawn?.workSettings == null || work == null)
                return;

            Dictionary<WorkGiverDef, int[]> dict = null;
            if (keys != null && flatDays != null && keys.Count > 0 && flatDays.Length == keys.Count * 24)
            {
                dict = new Dictionary<WorkGiverDef, int[]>(keys.Count);
                for (int i = 0; i < keys.Count; i++)
                {
                    if (keys[i] == null) continue;
                    int[] arr = new int[24];
                    Array.Copy(flatDays, i * 24, arr, 0, 24);
                    dict[keys[i]] = arr;
                }
            }
            tasksRestoreM?.Invoke(null, new object[] { pawn, work, dict });
            workDataSetDirtyM?.Invoke(null, null);
        }

        // ---- Bug B: Priorities.Rescale & WorkRoles ----

        private static bool PreRescale(int from, int to)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (from == to)
                return false;

            // Only dispatch from UI (SettingsPage.ChangeMax). Skip during WorkRoles.LoadedGame so a client with a
            // different local maxPriority setting does not rescale and corrupt synced priorities on join/resync.
            if (MP.InInterface)
                SyncRescale(from, to);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRescale(int from, int to)
        {
            if (from == to || prioritiesRescaleM == null)
                return;
            allPlayerPawnsDepth++;
            try
            {
                prioritiesRescaleM.Invoke(null, new object[] { from, to });
                var wr = workRolesOfGetter?.Invoke(null, null);
                if (wr != null && workRolesScaleF != null)
                    workRolesScaleF.SetValue(wr, to);
            }
            finally
            {
                if (allPlayerPawnsDepth > 0)
                    allPlayerPawnsDepth--;
            }
        }

        private static bool PreWorkRolesSetRoles(object __instance, Pawn pawn, IEnumerable<string> templateIds)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (pawn == null)
                return false;

            if (undoNoteRolesM != null && workRolesRolesOfM != null)
            {
                var prev = workRolesRolesOfM.Invoke(__instance, new object[] { pawn }) as string[];
                undoNoteRolesM.Invoke(null, new object[] { pawn, prev ?? Array.Empty<string>() });
            }

            string[] arr = templateIds == null ? Array.Empty<string>() : templateIds.ToArray();
            SyncSetRoles(pawn, arr);
            return false;
        }

        private static bool PreWorkRolesForget(string templateId)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (string.IsNullOrEmpty(templateId))
                return false;

            SyncForgetRole(templateId);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetRoles(Pawn pawn, string[] templateIds)
        {
            if (pawn == null)
                return;
            var wr = workRolesOfGetter?.Invoke(null, null);
            if (wr != null)
                workRolesSetRolesM?.Invoke(wr, new object[] { pawn, templateIds });
            workDataSetDirtyM?.Invoke(null, null);
            workFilterSetDirtyM?.Invoke(null, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncForgetRole(string templateId)
        {
            if (string.IsNullOrEmpty(templateId))
                return;
            var wr = workRolesOfGetter?.Invoke(null, null);
            if (wr != null)
                workRolesForgetM?.Invoke(wr, new object[] { templateId });
            workDataSetDirtyM?.Invoke(null, null);
            workFilterSetDirtyM?.Invoke(null, null);
        }

        private static bool PreWorkRolesLoadedGame() => !MP.IsInMultiplayer;

        private static void PostWorkTabToggleManual()
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return;

            var ofPlayer = Faction.OfPlayerSilentFail;
            foreach (Pawn p in PawnsFinder.AllMapsWorldAndTemporary_Alive)
            {
                if (p != null && p.Faction != null && p.Faction.IsPlayer && p.Faction != ofPlayer && p.workSettings != null)
                    p.workSettings.Notify_UseWorkPrioritiesChanged();
            }
        }
    }

    // =========================================================================
    // 3. matheus.mostskilledbill (Most Skilled Bill Restriction)
    // =========================================================================

    /// <summary>
    /// Most Skilled Bill Restriction (<c>matheus.mostskilledbill</c>):
    /// <list type="bullet">
    ///   <item>Syncs <c>BillExtensions.SetMostSkilledOnly</c>, <c>SetIncludeAway</c>, and <c>SetIgnoreIfDowned</c>
    ///     when invoked from UI on a live stack bill (while leaving <c>ExposeData</c>, <c>Bill.Clone</c>, and already-synced
    ///     <c>Set*Restriction</c> postfixes untouched).</item>
    ///   <item>Replaces the "Most Skilled Only" <c>FloatMenuOption</c> action injected in
    ///     <c>Patch_WindowStack_Add.Prefix</c> with a single synced <c>SyncSelectMostSkilledOnly(Bill)</c>.</item>
    ///   <item>Fixes <c>Patch_BWM_Clipboard.Postfix_DoPasteInto</c> in MP to read the 3 flags directly from BWM's synced
    ///     <c>_copiedBills[0]</c> source bill instead of the unsynced per-PC static <c>copiedMostSkilled</c> fields.</item>
    ///   <item>Clears <c>Patch_PawnAllowedToStartAnew.globalSkillCache</c> on <c>Game.LoadGame</c>, <c>Game.InitNewGame</c>,
    ///     and <c>ClearAllMapsAndWorld</c>, and prevents UI-thread <c>PawnAllowedToStartAnew</c> queries from polluting
    ///     <c>globalSkillCache</c> on one PC.</item>
    /// </list>
    /// </summary>
    [MpCompatFor("matheus.mostskilledbill")]
    internal class AuditMostSkilledBill
    {
        private static MethodInfo isMostSkilledM;
        private static MethodInfo setMostSkilledM;
        private static MethodInfo includeAwayM;
        private static MethodInfo setIncludeAwayM;
        private static MethodInfo ignoreDownedM;
        private static MethodInfo setIgnoreDownedM;

        private static MethodInfo optionLabelGetter;
        private static MethodInfo clearCacheM;
        private static MethodInfo calcMaxSkillM;

        private static FieldInfo dialogBillF;
        private static FieldInfo floatMenuOptionsF;
        private static FieldInfo billPawnRestrictionF;
        private static FieldInfo billSlavesOnlyF;
        private static FieldInfo billMechsOnlyF;
        private static FieldInfo billNonMechsOnlyF;

        // Optional Better Workbench Management reflection handles for clipboard paste fix
        private static MethodInfo bwmMainInstanceGetter;
        private static FieldInfo bwmCopyPasteHandlerF;
        private static FieldInfo bwmCopiedBillsF;

        public AuditMostSkilledBill(ModContentPack mod)
        {
            try
            {
                var extT = AccessTools.TypeByName("MostSkilledBill.BillExtensions");
                var labelsT = AccessTools.TypeByName("MostSkilledBill.MostSkilledLabels");
                var winAddT = AccessTools.TypeByName("MostSkilledBill.Patch_WindowStack_Add");
                var bwmClipT = AccessTools.TypeByName("MostSkilledBill.Patch_BWM_Clipboard");
                var allowedT = AccessTools.TypeByName("MostSkilledBill.Patch_PawnAllowedToStartAnew");

                if (extT == null || winAddT == null || allowedT == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "matheus.mostskilledbill: core types not found");
                    return;
                }

                isMostSkilledM = AccessTools.Method(extT, "IsMostSkilledOnly", new[] { typeof(Bill) });
                setMostSkilledM = AccessTools.Method(extT, "SetMostSkilledOnly", new[] { typeof(Bill), typeof(bool) });
                includeAwayM = AccessTools.Method(extT, "IncludeAway", new[] { typeof(Bill) });
                setIncludeAwayM = AccessTools.Method(extT, "SetIncludeAway", new[] { typeof(Bill), typeof(bool) });
                ignoreDownedM = AccessTools.Method(extT, "IgnoreIfDowned", new[] { typeof(Bill) });
                setIgnoreDownedM = AccessTools.Method(extT, "SetIgnoreIfDowned", new[] { typeof(Bill), typeof(bool) });

                optionLabelGetter = labelsT == null ? null : AccessTools.PropertyGetter(labelsT, "OptionLabel");
                clearCacheM = AccessTools.Method(allowedT, "ClearCacheOnGameLoad", Type.EmptyTypes);
                calcMaxSkillM = AccessTools.Method(allowedT, "CalculateMaxSkill", new[] { typeof(Bill), typeof(SkillDef) });

                dialogBillF = AccessTools.Field(typeof(Dialog_BillConfig), "bill");
                floatMenuOptionsF = AccessTools.Field(typeof(FloatMenu), "options");
                billPawnRestrictionF = AccessTools.Field(typeof(Bill), "pawnRestriction");
                billSlavesOnlyF = AccessTools.Field(typeof(Bill), "slavesOnly");
                billMechsOnlyF = AccessTools.Field(typeof(Bill), "mechsOnly");
                billNonMechsOnlyF = AccessTools.Field(typeof(Bill), "nonMechsOnly");

                var me = typeof(AuditMostSkilledBill);
                MP.RegisterSyncMethod(me, nameof(SyncSetMostSkilledOnly));
                MP.RegisterSyncMethod(me, nameof(SyncSetIncludeAway));
                MP.RegisterSyncMethod(me, nameof(SyncSetIgnoreIfDowned));
                MP.RegisterSyncMethod(me, nameof(SyncSelectMostSkilledOnly));

                AuditWorkUtil.Patch(setMostSkilledM, me, prefix: nameof(PreSetMostSkilledOnly), label: "mostskilledbill SetMostSkilledOnly");
                AuditWorkUtil.Patch(setIncludeAwayM, me, prefix: nameof(PreSetIncludeAway), label: "mostskilledbill SetIncludeAway");
                AuditWorkUtil.Patch(setIgnoreDownedM, me, prefix: nameof(PreSetIgnoreIfDowned), label: "mostskilledbill SetIgnoreIfDowned");
                AuditWorkUtil.Patch(AccessTools.Method(winAddT, "Prefix", new[] { typeof(Window) }), me,
                    postfix: nameof(PostWindowStackAddPrefix), label: "mostskilledbill Patch_WindowStack_Add.Prefix");

                if (bwmClipT != null)
                {
                    var bwmMainT = AccessTools.TypeByName("ImprovedWorkbenches.Main");
                    var bwmCopyT = AccessTools.TypeByName("ImprovedWorkbenches.BillCopyPaste");
                    if (bwmMainT != null && bwmCopyT != null)
                    {
                        bwmMainInstanceGetter = AccessTools.PropertyGetter(bwmMainT, "Instance");
                        bwmCopyPasteHandlerF = AccessTools.Field(bwmMainT, "BillCopyPasteHandler");
                        bwmCopiedBillsF = AccessTools.Field(bwmCopyT, "_copiedBills");
                        AuditWorkUtil.Patch(AccessTools.Method(bwmClipT, "Postfix_DoPasteInto", new[] { typeof(Bill_Production) }),
                            me, prefix: nameof(PreBwmPostfixDoPasteInto), label: "mostskilledbill Patch_BWM_Clipboard.Postfix_DoPasteInto");
                    }
                }

                if (clearCacheM != null)
                {
                    AuditWorkUtil.Patch(AccessTools.Method(typeof(Game), nameof(Game.LoadGame)), me, prefix: nameof(ClearSkillCache), label: "mostskilledbill LoadGame");
                    AuditWorkUtil.Patch(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)), me, prefix: nameof(ClearSkillCache), label: "mostskilledbill InitNewGame");
                    AuditWorkUtil.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)), me, postfix: nameof(ClearSkillCache), label: "mostskilledbill ClearAll");
                }

                if (calcMaxSkillM != null)
                {
                    AuditWorkUtil.Patch(AccessTools.Method(allowedT, "Prefix"), me,
                        prefix: nameof(PrePawnAllowedToStartAnewPrefix), label: "mostskilledbill Patch_PawnAllowedToStartAnew.Prefix");
                }

                Log.Message(AuditWorkUtil.Tag + "matheus.mostskilledbill: bill flags + dropdown + BWM paste + skill cache guards active");
            }
            catch (Exception e)
            {
                Log.Error(AuditWorkUtil.Tag + "matheus.mostskilledbill init failed: " + e);
            }
        }

        private static bool ShouldSyncBillCall(Bill bill)
        {
            return MP.IsInMultiplayer
                && !MP.IsExecutingSyncCommand
                && MP.InInterface
                && Scribe.mode == LoadSaveMode.Inactive
                && bill != null
                && bill.billStack != null
                && !bill.DeletedOrDereferenced;
        }

        private static bool PreSetMostSkilledOnly(Bill bill, bool value)
        {
            if (!ShouldSyncBillCall(bill))
                return true;
            SyncSetMostSkilledOnly(bill, value);
            return false;
        }

        private static bool PreSetIncludeAway(Bill bill, bool value)
        {
            if (!ShouldSyncBillCall(bill))
                return true;
            SyncSetIncludeAway(bill, value);
            return false;
        }

        private static bool PreSetIgnoreIfDowned(Bill bill, bool value)
        {
            if (!ShouldSyncBillCall(bill))
                return true;
            SyncSetIgnoreIfDowned(bill, value);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetMostSkilledOnly(Bill bill, bool value)
        {
            if (bill == null || bill.DeletedOrDereferenced)
                return;
            setMostSkilledM?.Invoke(null, new object[] { bill, value });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetIncludeAway(Bill bill, bool value)
        {
            if (bill == null || bill.DeletedOrDereferenced)
                return;
            setIncludeAwayM?.Invoke(null, new object[] { bill, value });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetIgnoreIfDowned(Bill bill, bool value)
        {
            if (bill == null || bill.DeletedOrDereferenced)
                return;
            setIgnoreDownedM?.Invoke(null, new object[] { bill, value });
        }

        private static void PostWindowStackAddPrefix(Window window)
        {
            if (!MP.IsInMultiplayer || window is not FloatMenu menu || optionLabelGetter == null)
                return;

            Dialog_BillConfig dlg = Find.WindowStack?.WindowOfType<Dialog_BillConfig>();
            if (dlg == null)
                return;

            Bill bill = dialogBillF?.GetValue(dlg) as Bill;
            if (bill == null || bill.billStack == null || bill.DeletedOrDereferenced)
                return;

            var options = floatMenuOptionsF?.GetValue(menu) as List<FloatMenuOption>;
            if (options == null)
                return;

            string targetLabel = optionLabelGetter.Invoke(null, null) as string;
            if (string.IsNullOrEmpty(targetLabel))
                return;

            for (int i = 0; i < options.Count; i++)
            {
                if (options[i] != null && options[i].Label == targetLabel)
                {
                    Bill captured = bill;
                    options[i].action = () => SyncSelectMostSkilledOnly(captured);
                    break;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSelectMostSkilledOnly(Bill bill)
        {
            if (bill == null || bill.DeletedOrDereferenced)
                return;
            setMostSkilledM?.Invoke(null, new object[] { bill, true });
            billPawnRestrictionF?.SetValue(bill, null);
            billSlavesOnlyF?.SetValue(bill, false);
            billMechsOnlyF?.SetValue(bill, false);
            billNonMechsOnlyF?.SetValue(bill, false);
        }

        private static bool PreBwmPostfixDoPasteInto(Bill_Production targetBill)
        {
            if (!MP.IsInMultiplayer || targetBill == null)
                return true;

            try
            {
                var main = bwmMainInstanceGetter?.Invoke(null, null);
                var handler = main == null ? null : bwmCopyPasteHandlerF?.GetValue(main);
                var copied = handler == null ? null : bwmCopiedBillsF?.GetValue(handler) as List<Bill_Production>;
                var source = copied?.FirstOrDefault(b => b != null);
                if (source == null)
                    return false;

                bool mostSkilled = isMostSkilledM != null && (bool)isMostSkilledM.Invoke(null, new object[] { (Bill)source });
                bool incAway = includeAwayM != null && (bool)includeAwayM.Invoke(null, new object[] { (Bill)source });
                bool ignDowned = ignoreDownedM != null && (bool)ignoreDownedM.Invoke(null, new object[] { (Bill)source });

                setMostSkilledM?.Invoke(null, new object[] { (Bill)targetBill, mostSkilled });
                setIncludeAwayM?.Invoke(null, new object[] { (Bill)targetBill, incAway });
                setIgnoreDownedM?.Invoke(null, new object[] { (Bill)targetBill, ignDowned });
                return false;
            }
            catch (Exception e)
            {
                Log.Warning(AuditWorkUtil.Tag + "mostskilledbill BWM paste sync fallback: " + e.Message);
                return true;
            }
        }

        private static void ClearSkillCache()
        {
            clearCacheM?.Invoke(null, null);
        }

        // Target is static Patch_PawnAllowedToStartAnew.Prefix(Bill __instance, Pawn p, ref bool __result).
        // Because the target's own parameters are named __instance and __result, bind them positionally (__0, __1, __2).
        private static bool PrePawnAllowedToStartAnewPrefix(Bill __0, Pawn __1, ref bool __2, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (__0 == null || __1 == null || isMostSkilledM == null || calcMaxSkillM == null)
                return true;

            if (!(bool)isMostSkilledM.Invoke(null, new object[] { __0 }))
            {
                __result = true;
                return false;
            }

            SkillDef workSkill = __0.recipe?.workSkill;
            if (workSkill == null || __0.Map == null)
            {
                __result = true;
                return false;
            }

            // Compute directly without reading or writing globalSkillCache so UI queries cannot pollute sim cache.
            int maxSkill = (int)calcMaxSkillM.Invoke(null, new object[] { __0, workSkill });
            bool isColonyMech = ModsConfig.BiotechActive && __1.IsColonyMechPlayerControlled;
            int pawnLevel = __1.skills != null
                ? __1.skills.GetSkill(workSkill).Level
                : (isColonyMech ? __1.RaceProps.mechFixedSkillLevel : 0);

            if (pawnLevel < maxSkill)
            {
                __2 = false;
                JobFailReason.Is("MostSkilledBill_NotMostSkilledReason".Translate());
                __result = false;
                return false;
            }

            __result = true;
            return false;
        }
    }

    // =========================================================================
    // 4. likeafox.haulexplicitly (Haul Explicitly Reborn)
    // =========================================================================

    /// <summary>
    /// Haul Explicitly Reborn (<c>likeafox.haulexplicitly</c>):
    /// <list type="bullet">
    ///   <item>Syncs <c>Command_AutoForbiddenAfterHaulExplicitly.ProcessInput</c> via <c>SyncSwitchAutoForbidden(Thing)</c>
    ///     using <c>thing.MapHeld</c>.</item>
    ///   <item>Syncs <c>Command_Cancel_HaulExplicitly.ProcessInput</c> via <c>SyncCancelHaul(Thing)</c> using
    ///     <c>thing.MapHeld</c>.</item>
    ///   <item>Syncs <c>Designator_HaulExplicitly.DesignateSingleCell</c> via
    ///     <c>SyncRegisterHaulExplicitly(Map, List&lt;Thing&gt;, int[], float, float, float)</c> because remote PCs have
    ///     null static <c>data</c> and different <c>UI.MouseMapPosition()</c>.</item>
    ///   <item>Replaces <c>Find.CurrentMap</c> / <c>Faction.OfPlayer</c> in <c>Utilities.RemoveCurrentHaulExplicitlyJob</c>,
    ///     <c>Designator_Unhaul.DesignateThing</c>, <c>InventoryRecord_DesignatorHaulExplicitly.GetNumBeingHauledNow</c>,
    ///     and <c>Data_DesignatorHaulExplicitly.Map</c> with deterministic <c>MapHeld</c> and player-faction checks.</item>
    /// </list>
    /// </summary>
    [MpCompatFor("likeafox.haulexplicitly")]
    internal class AuditHaulExplicitly
    {
        private static FieldInfo autoForbidThingF;
        private static FieldInfo cancelThingF;

        private static MethodInfo getManagerByMapM;
        private static MethodInfo getNewDataIdM;
        private static MethodInfo registerDataM;
        private static MethodInfo dataWithItemM;

        private static Type dataType;
        private static FieldInfo dataIdF;
        private static FieldInfo dataMapF;
        private static FieldInfo dataItemsF;
        private static FieldInfo dataInventoryF;
        private static MethodInfo dataAddItemM;
        private static MethodInfo dataSwitchAutoForbidM;
        private static MethodInfo dataTryRemoveItemM;
        private static MethodInfo dataTryMakeDestM;

        private static Type invRecordType;
        private static ConstructorInfo invRecordCtor;
        private static MethodInfo invRecordParentDataGetter;
        private static MethodInfo invRecordSelectedQtyGetter;
        private static MethodInfo invRecordSetQtyGetter;
        private static MethodInfo invRecordSetQtySetter;
        private static MethodInfo invRecordTryAddItemM;

        private static FieldInfo designatorDataF;
        private static MethodInfo designatorResetJobM;

        private static MethodInfo removeCurrentJobM;
        private static MethodInfo setDontMovedM;

        private static Type jobDriverType;
        private static MethodInfo jobDriverRecordGetter;

        public AuditHaulExplicitly(ModContentPack mod)
        {
            try
            {
                var gcT = AccessTools.TypeByName("HaulExplicitly.GameComponent_HaulExplicitly");
                var mgrT = AccessTools.TypeByName("HaulExplicitly.JobManager_DesignatorHaulExplicitly");
                dataType = AccessTools.TypeByName("HaulExplicitly.Data_DesignatorHaulExplicitly");
                invRecordType = AccessTools.TypeByName("HaulExplicitly.InventoryRecord_DesignatorHaulExplicitly");
                var utilT = AccessTools.TypeByName("HaulExplicitly.Utilities");
                var extT = AccessTools.TypeByName("HaulExplicitly.Extension.Thing_Extensions");
                var autoForbidT = AccessTools.TypeByName("HaulExplicitly.Gizmo.Command_AutoForbiddenAfterHaulExplicitly");
                var cancelT = AccessTools.TypeByName("HaulExplicitly.Gizmo.Command_Cancel_HaulExplicitly");
                var desHaulT = AccessTools.TypeByName("HaulExplicitly.Gizmo.Designator_HaulExplicitly");
                var desUnhaulT = AccessTools.TypeByName("HaulExplicitly.Gizmo.Designator_Unhaul");
                jobDriverType = AccessTools.TypeByName("HaulExplicitly.AI.JobDriver_HaulExplicitly");

                if (gcT == null || mgrT == null || dataType == null || utilT == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "likeafox.haulexplicitly: core types not found");
                    return;
                }

                getManagerByMapM = AccessTools.Method(gcT, "GetManager", new[] { typeof(Map) });
                getNewDataIdM = AccessTools.Method(gcT, "GetNewHaulExplicitlyDataID", Type.EmptyTypes);
                registerDataM = AccessTools.Method(gcT, "RegisterData", new[] { dataType });
                dataWithItemM = AccessTools.Method(mgrT, "DataWithItem", new[] { typeof(Thing) });

                dataIdF = AccessTools.Field(dataType, "_id");
                dataMapF = AccessTools.Field(dataType, "_map");
                dataItemsF = AccessTools.Field(dataType, "_items");
                dataInventoryF = AccessTools.Field(dataType, "inventory");
                dataAddItemM = AccessTools.Method(dataType, "AddItem", new[] { typeof(Thing) });
                dataSwitchAutoForbidM = AccessTools.Method(dataType, "SwitchAutoForbidden", new[] { typeof(Thing) });
                dataTryRemoveItemM = AccessTools.Method(dataType, "TryRemoveItem", new[] { typeof(Thing), typeof(bool), typeof(bool) });
                dataTryMakeDestM = AccessTools.Method(dataType, "TryMakeDestinations", new[] { typeof(Vector3), typeof(bool) });

                if (invRecordType != null)
                {
                    invRecordCtor = AccessTools.Constructor(invRecordType, new[] { typeof(Thing), dataType });
                    invRecordParentDataGetter = AccessTools.PropertyGetter(invRecordType, "ParentData");
                    invRecordSelectedQtyGetter = AccessTools.PropertyGetter(invRecordType, "SelectedQuantity");
                    invRecordSetQtyGetter = AccessTools.PropertyGetter(invRecordType, "SetQuantity");
                    invRecordSetQtySetter = AccessTools.PropertySetter(invRecordType, "SetQuantity");
                    invRecordTryAddItemM = AccessTools.Method(invRecordType, "TryAddItem", new[] { typeof(Thing), typeof(bool) });
                }

                removeCurrentJobM = AccessTools.Method(utilT, "RemoveCurrentHaulExplicitlyJob", new[] { typeof(Thing) });
                setDontMovedM = extT == null ? null : AccessTools.Method(extT, "SetDontMoved", new[] { typeof(Thing), typeof(bool) });
                jobDriverRecordGetter = jobDriverType == null ? null : AccessTools.PropertyGetter(jobDriverType, "record");

                var me = typeof(AuditHaulExplicitly);
                MP.RegisterSyncMethod(me, nameof(SyncSwitchAutoForbidden));
                MP.RegisterSyncMethod(me, nameof(SyncCancelHaul));
                MP.RegisterSyncMethod(me, nameof(SyncRegisterHaulExplicitly));

                if (autoForbidT != null)
                {
                    autoForbidThingF = AccessTools.Field(autoForbidT, "thing");
                    AuditWorkUtil.Patch(AccessTools.Method(autoForbidT, "ProcessInput", new[] { typeof(Event) }), me,
                        prefix: nameof(PreAutoForbidProcessInput), label: "haulexplicitly Command_AutoForbidden.ProcessInput");
                }

                if (cancelT != null)
                {
                    cancelThingF = AccessTools.Field(cancelT, "thing");
                    AuditWorkUtil.Patch(AccessTools.Method(cancelT, "ProcessInput", new[] { typeof(Event) }), me,
                        prefix: nameof(PreCancelProcessInput), label: "haulexplicitly Command_Cancel.ProcessInput");
                }

                if (desHaulT != null)
                {
                    designatorDataF = AccessTools.Field(desHaulT, "data");
                    designatorResetJobM = AccessTools.Method(desHaulT, "ResetJob", Type.EmptyTypes);
                    AuditWorkUtil.Patch(AccessTools.Method(desHaulT, "DesignateSingleCell", new[] { typeof(IntVec3) }), me,
                        prefix: nameof(PreDesignateHaulExplicitlyCell), prefixPriority: Priority.First,
                        prefixBefore: new[] { "multiplayer" },
                        label: "haulexplicitly Designator_HaulExplicitly.DesignateSingleCell");
                }

                if (desUnhaulT != null)
                {
                    AuditWorkUtil.Patch(AccessTools.Method(desUnhaulT, "DesignateThing", new[] { typeof(Thing) }), me,
                        prefix: nameof(PreUnhaulDesignateThing), label: "haulexplicitly Designator_Unhaul.DesignateThing");
                }

                AuditWorkUtil.Patch(removeCurrentJobM, me, prefix: nameof(PreRemoveCurrentHaulExplicitlyJob),
                    label: "haulexplicitly Utilities.RemoveCurrentHaulExplicitlyJob");

                if (invRecordType != null)
                {
                    AuditWorkUtil.Patch(AccessTools.Method(invRecordType, "GetNumBeingHauledNow", Type.EmptyTypes), me,
                        prefix: nameof(PreGetNumBeingHauledNow), label: "haulexplicitly InventoryRecord.GetNumBeingHauledNow");
                }

                AuditWorkUtil.Patch(AccessTools.PropertyGetter(dataType, "Map"), me,
                    prefix: nameof(PreDataGetMap), label: "haulexplicitly Data_DesignatorHaulExplicitly.get_Map");

                Log.Message(AuditWorkUtil.Tag + "likeafox.haulexplicitly: gizmo/designator sync + MapHeld/multifaction sim fixes active");
            }
            catch (Exception e)
            {
                Log.Error(AuditWorkUtil.Tag + "likeafox.haulexplicitly init failed: " + e);
            }
        }

        private static bool PreAutoForbidProcessInput(Command __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            __instance?.CurActivateSound?.PlayOneShotOnCamera();
            Thing t = autoForbidThingF?.GetValue(__instance) as Thing;
            if (t != null && !t.Destroyed)
                SyncSwitchAutoForbidden(t);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSwitchAutoForbidden(Thing thing)
        {
            if (thing == null || thing.Destroyed)
                return;
            Map map = thing.MapHeld;
            if (map == null || getManagerByMapM == null || dataWithItemM == null || dataSwitchAutoForbidM == null)
                return;
            var mgr = getManagerByMapM.Invoke(null, new object[] { map });
            var data = mgr == null ? null : dataWithItemM.Invoke(mgr, new object[] { thing });
            if (data != null)
                dataSwitchAutoForbidM.Invoke(data, new object[] { thing });
        }

        private static bool PreCancelProcessInput(Command __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            __instance?.CurActivateSound?.PlayOneShotOnCamera();
            Thing t = cancelThingF?.GetValue(__instance) as Thing;
            if (t != null && !t.Destroyed)
                SyncCancelHaul(t);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCancelHaul(Thing thing)
        {
            if (thing == null || thing.Destroyed)
                return;
            Map map = thing.MapHeld;
            if (map == null || getManagerByMapM == null || dataWithItemM == null || dataTryRemoveItemM == null)
                return;
            var mgr = getManagerByMapM.Invoke(null, new object[] { map });
            var data = mgr == null ? null : dataWithItemM.Invoke(mgr, new object[] { thing });
            if (data != null)
            {
                dataTryRemoveItemM.Invoke(data, new object[] { thing, true, false });
                removeCurrentJobM?.Invoke(null, new object[] { thing });
            }
        }

        private static bool PreDesignateHaulExplicitlyCell(IntVec3 c)
        {
            if (!MP.IsInMultiplayer)
                return true;

            object data = designatorDataF?.GetValue(null);
            if (MP.IsExecutingSyncCommand)
                return data != null;
            if (data == null)
                return false;

            var itemsList = dataItemsF?.GetValue(data) as List<Thing>;
            if (itemsList == null || itemsList.Count == 0)
            {
                designatorResetJobM?.Invoke(null, null);
                return false;
            }

            var validItems = itemsList.Where(t => t != null && !t.Destroyed && t.def.EverHaulable).ToList();
            Map map = (dataMapF?.GetValue(data) as Map) ?? validItems.FirstOrDefault(t => t.MapHeld != null)?.MapHeld;
            if (map == null || validItems.Count == 0)
            {
                designatorResetJobM?.Invoke(null, null);
                return false;
            }

            var inv = dataInventoryF?.GetValue(data) as IList;
            int[] quantities = inv == null ? Array.Empty<int>() : new int[inv.Count];
            if (inv != null && invRecordSetQtyGetter != null)
            {
                for (int i = 0; i < inv.Count; i++)
                    quantities[i] = (int)invRecordSetQtyGetter.Invoke(inv[i], null);
            }

            Vector3 mouse = UI.MouseMapPosition();
            SyncRegisterHaulExplicitly(map, validItems, quantities, mouse.x, mouse.y, mouse.z);
            designatorResetJobM?.Invoke(null, null);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRegisterHaulExplicitly(Map map, List<Thing> items, int[] quantities, float cx, float cy, float cz)
        {
            if (map == null || items == null || items.Count == 0)
                return;
            if (dataType == null || getNewDataIdM == null || registerDataM == null || dataAddItemM == null
                || dataInventoryF == null || dataTryMakeDestM == null || invRecordCtor == null || invRecordTryAddItemM == null)
                return;

            object data = Activator.CreateInstance(dataType);
            int newId = (int)getNewDataIdM.Invoke(null, null);
            dataIdF?.SetValue(data, newId);
            dataMapF?.SetValue(data, map);

            var inv = dataInventoryF.GetValue(data) as IList;
            if (inv == null)
                return;

            for (int i = 0; i < items.Count; i++)
            {
                Thing t = items[i];
                if (t == null || t.Destroyed || !t.def.EverHaulable)
                    continue;
                dataAddItemM.Invoke(data, new object[] { t });
                bool merged = false;
                for (int r = 0; r < inv.Count; r++)
                {
                    if ((bool)invRecordTryAddItemM.Invoke(inv[r], new object[] { t, true }))
                    {
                        merged = true;
                        break;
                    }
                }
                if (!merged)
                    inv.Add(invRecordCtor.Invoke(new object[] { t, data }));
            }

            if (inv.Count == 0)
                return;

            if (quantities != null && invRecordSelectedQtyGetter != null && invRecordSetQtySetter != null)
            {
                int n = Math.Min(inv.Count, quantities.Length);
                for (int i = 0; i < n; i++)
                {
                    int selQty = (int)invRecordSelectedQtyGetter.Invoke(inv[i], null);
                    int q = Mathf.Clamp(quantities[i], 0, selQty);
                    invRecordSetQtySetter.Invoke(inv[i], new object[] { q });
                }
            }

            bool ok = (bool)dataTryMakeDestM.Invoke(data, new object[] { new Vector3(cx, cy, cz), false });
            if (ok)
                registerDataM.Invoke(null, new object[] { data });
        }

        private static bool PreRemoveCurrentHaulExplicitlyJob(Thing t)
        {
            if (!MP.IsInMultiplayer)
                return true;

            Map map = t?.MapHeld;
            if (map?.mapPawns == null || jobDriverType == null)
                return false;

            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = pawns.Count - 1; i >= 0; i--)
            {
                Pawn p = pawns[i];
                if (p == null || p.Faction == null || !p.Faction.IsPlayer || p.jobs == null)
                    continue;

                var jobs = new List<Job>();
                if (p.jobs.jobQueue != null)
                {
                    foreach (QueuedJob qj in p.jobs.jobQueue)
                        if (qj?.job != null) jobs.Add(qj.job);
                }
                if (p.CurJob != null)
                    jobs.Add(p.CurJob);

                for (int j = 0; j < jobs.Count; j++)
                {
                    Job job = jobs[j];
                    if (job.def?.driverClass == jobDriverType && job.targetA.Thing == t)
                        p.jobs.EndCurrentOrQueuedJob(job, JobCondition.Incompletable, true, true);
                }
            }
            return false;
        }

        private static bool PreUnhaulDesignateThing(Thing t)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (t == null)
            {
                Log.Error("HaulExplicitly: The target things is null when use Unhaul command.");
                return false;
            }

            setDontMovedM?.Invoke(null, new object[] { t, true });

            Map map = t.MapHeld;
            if (map?.mapPawns == null)
                return false;

            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = pawns.Count - 1; i >= 0; i--)
            {
                Pawn p = pawns[i];
                if (p == null || p.Faction == null || !p.Faction.IsPlayer || p.jobs == null)
                    continue;

                var jobs = new List<Job>();
                if (p.jobs.jobQueue != null)
                {
                    foreach (QueuedJob qj in p.jobs.jobQueue)
                        if (qj?.job != null) jobs.Add(qj.job);
                }
                if (p.CurJob != null)
                    jobs.Add(p.CurJob);

                for (int j = 0; j < jobs.Count; j++)
                {
                    Job job = jobs[j];
                    if (job.targetA.Thing == t)
                        p.jobs.EndCurrentOrQueuedJob(job, JobCondition.Incompletable, true, true);
                }
            }
            return false;
        }

        private static bool PreGetNumBeingHauledNow(object __instance, ref int __result)
        {
            if (!MP.IsInMultiplayer || invRecordParentDataGetter == null || jobDriverType == null || jobDriverRecordGetter == null)
                return true;

            object parentData = invRecordParentDataGetter.Invoke(__instance, null);
            Map map = parentData == null ? null : dataMapF?.GetValue(parentData) as Map;
            if (map == null && parentData != null)
            {
                var items = dataItemsF?.GetValue(parentData) as List<Thing>;
                map = items?.FirstOrDefault(x => x?.MapHeld != null)?.MapHeld;
            }
            if (map?.mapPawns == null)
            {
                __result = 0;
                return false;
            }

            int total = 0;
            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn p = pawns[i];
                if (p == null || p.Faction == null || !p.Faction.IsPlayer || p.jobs?.curJob == null)
                    continue;
                if (p.jobs.curJob.def?.driverClass == jobDriverType && p.jobs.curDriver != null
                    && ReferenceEquals(jobDriverRecordGetter.Invoke(p.jobs.curDriver, null), __instance))
                {
                    total += p.jobs.curJob.count;
                }
            }
            __result = total;
            return false;
        }

        private static bool PreDataGetMap(object __instance, ref Map __result)
        {
            if (!MP.IsInMultiplayer || dataMapF == null)
                return true;

            Map m = dataMapF.GetValue(__instance) as Map;
            if (m != null)
            {
                __result = m;
                return false;
            }

            var items = dataItemsF?.GetValue(__instance) as List<Thing>;
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i]?.MapHeld != null)
                    {
                        m = items[i].MapHeld;
                        dataMapF.SetValue(__instance, m);
                        __result = m;
                        return false;
                    }
                }
            }

            return true;
        }
    }

    // =========================================================================
    // 5. kathanon.switchworker (Switch Worker)
    // =========================================================================

    /// <summary>
    /// Switch Worker (<c>kathanon.switchworker</c>):
    /// Replaces <c>SwitchWorker.Command_SwitchWorker.ProcessInput</c> in MP so each menu option dispatches a synced
    /// <c>SyncSwitchWorker(Thing uft, Pawn newWorker)</c> instead of mutating <c>thing.Creator</c>, <c>thing.workLeft</c>,
    /// and ending the previous worker's job on one PC only.
    /// </summary>
    [MpCompatFor("kathanon.switchworker")]
    internal class AuditSwitchWorker
    {
        private static FieldInfo thingField;
        private static FieldInfo optionsField;

        public AuditSwitchWorker(ModContentPack mod)
        {
            try
            {
                var cmdT = AccessTools.TypeByName("SwitchWorker.Command_SwitchWorker");
                if (cmdT == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "kathanon.switchworker: Command_SwitchWorker not found");
                    return;
                }

                thingField = AccessTools.Field(cmdT, "thing");
                optionsField = AccessTools.Field(cmdT, "options");
                var procM = AccessTools.Method(cmdT, "ProcessInput", new[] { typeof(Event) });
                if (thingField == null || optionsField == null || procM == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "kathanon.switchworker: required members missing");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditSwitchWorker), nameof(SyncSwitchWorker));
                AuditWorkUtil.Patch(procM, typeof(AuditSwitchWorker), prefix: nameof(PreProcessInput),
                    label: "switchworker Command_SwitchWorker.ProcessInput");

                Log.Message(AuditWorkUtil.Tag + "kathanon.switchworker: Command_SwitchWorker synced");
            }
            catch (Exception e)
            {
                Log.Error(AuditWorkUtil.Tag + "kathanon.switchworker init failed: " + e);
            }
        }

        private static bool PreProcessInput(Command __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __instance?.CurActivateSound?.PlayOneShotOnCamera();

            var uft = thingField?.GetValue(__instance) as UnfinishedThing;
            var opts = optionsField?.GetValue(__instance) as List<Widgets.DropdownMenuElement<Pawn>>;
            if (uft == null || uft.BoundBill == null || opts == null)
                return false;

            Pawn current = uft.Creator;
            Bill_ProductionWithUft bill = uft.BoundBill;
            WorkTypeDef work = bill.billStack?.billGiver == null ? null : BillUtility.GetWorkgiver(bill.billStack.billGiver)?.workType;

            var menuOptions = new List<FloatMenuOption>(opts.Count);
            for (int i = 0; i < opts.Count; i++)
            {
                var element = opts[i];
                FloatMenuOption option = element.option;
                if (option == null)
                    continue;

                Pawn pawn = element.payload;
                bool allowed = pawn != null
                    && current != pawn
                    && bill.PawnAllowedToStartAnew(pawn)
                    && bill.recipe.FirstSkillRequirementPawnDoesntSatisfy(pawn) == null
                    && work != null
                    && !pawn.WorkTypeIsDisabled(work)
                    && pawn.workSettings != null
                    && pawn.workSettings.WorkIsActive(work);

                if (current == pawn)
                    option.Label = GenText.ReplaceFirst(option.Label, ")", ", current worker)");

                if (allowed)
                {
                    Thing capturedUft = uft;
                    Pawn capturedPawn = pawn;
                    option.action = () => SyncSwitchWorker(capturedUft, capturedPawn);
                }
                else
                {
                    option.action = null;
                }

                menuOptions.Add(option);
            }

            Find.WindowStack.Add(new FloatMenu(menuOptions));
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSwitchWorker(Thing uft, Pawn newWorker)
        {
            if (uft is not UnfinishedThing thing || thing.Destroyed || thing.BoundBill == null || newWorker == null || newWorker.Destroyed)
                return;

            Pawn current = thing.Creator;
            thing.Creator = newWorker;
            thing.workLeft = (thing.BoundBill.GetWorkAmount(thing) + thing.workLeft) / 2f;
            current?.jobs?.EndCurrentJob(JobCondition.InterruptForced, true, true);
        }
    }

    // =========================================================================
    // 6. mrbeverage.shiftchange (Shift Change)
    // =========================================================================

    /// <summary>
    /// Shift Change (<c>mrbeverage.shiftchange</c>):
    /// Syncs all 11 <c>CompShiftStand</c> configuration setters (<c>SetServes</c> via byte-wrapped synced static to avoid
    /// exposing the internal <c>CatchmentKind</c> enum to <c>SyncValidation</c>; the other 10 directly via
    /// <c>MP.RegisterSyncMethod</c> on <c>ThingComp</c>) plus <c>Patch_ChangeBackGizmo.ChangeBack(Pawn, CompShiftStand)</c>.
    /// Note: <c>CompShiftStand.MakeServeArea</c> is already registered in <c>FullCustB3.cs</c>.
    /// </summary>
    [MpCompatFor("mrbeverage.shiftchange")]
    internal class AuditShiftChange
    {
        private static Type compStandType;
        private static Type catchmentKindType;
        private static MethodInfo setServesM;

        public AuditShiftChange(ModContentPack mod)
        {
            try
            {
                compStandType = AccessTools.TypeByName("ShiftChange.CompShiftStand");
                catchmentKindType = AccessTools.TypeByName("ShiftChange.CatchmentKind");
                var changeBackT = AccessTools.TypeByName("ShiftChange.Patch_ChangeBackGizmo");
                if (compStandType == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "mrbeverage.shiftchange: CompShiftStand not found");
                    return;
                }

                int synced = 0;

                // 1) SetServes(CatchmentKind) — wrap internal enum as byte over Thing parent
                setServesM = catchmentKindType == null ? null : AccessTools.Method(compStandType, "SetServes", new[] { catchmentKindType });
                if (setServesM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditShiftChange), nameof(SyncSetServes));
                    if (AuditWorkUtil.Patch(setServesM, typeof(AuditShiftChange), prefix: nameof(PreSetServes), label: "shiftchange CompShiftStand.SetServes"))
                        synced++;
                }

                // 2) Remaining 10 setters on CompShiftStand (ThingComp + MP-serializable args)
                var directSetters = new (string name, Type[] args)[]
                {
                    ("SetServeArea", new[] { typeof(Area) }),
                    ("SetServeRadius", new[] { typeof(int) }),
                    ("SetDepositOnly", new[] { typeof(bool) }),
                    ("SetFullChange", new[] { typeof(bool) }),
                    ("SetWithholdFromTrade", new[] { typeof(bool) }),
                    ("SetAutomatic", Type.EmptyTypes),
                    ("SetExcluded", Type.EmptyTypes),
                    ("ToggleWork", new[] { typeof(WorkTypeDef) }),
                    ("ToggleRecreation", Type.EmptyTypes),
                    ("ToggleRest", Type.EmptyTypes),
                };

                for (int i = 0; i < directSetters.Length; i++)
                {
                    var mi = AccessTools.Method(compStandType, directSetters[i].name, directSetters[i].args);
                    if (AuditWorkUtil.RegSync(mi, "shiftchange CompShiftStand." + directSetters[i].name))
                        synced++;
                }

                // 3) Patch_ChangeBackGizmo.ChangeBack(Pawn, CompShiftStand)
                if (changeBackT != null)
                {
                    var cbM = AccessTools.Method(changeBackT, "ChangeBack", new[] { typeof(Pawn), compStandType });
                    if (AuditWorkUtil.RegSync(cbM, "shiftchange Patch_ChangeBackGizmo.ChangeBack"))
                        synced++;
                }

                Log.Message(AuditWorkUtil.Tag + "mrbeverage.shiftchange: " + synced + "/12 setters + ChangeBack synced");
            }
            catch (Exception e)
            {
                Log.Error(AuditWorkUtil.Tag + "mrbeverage.shiftchange init failed: " + e);
            }
        }

        private static bool PreSetServes(ThingComp __instance, object __0)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (__instance?.parent == null || __0 == null)
                return false;

            SyncSetServes(__instance.parent, Convert.ToByte(__0));
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetServes(Thing standThing, byte kindByte)
        {
            if (standThing is not ThingWithComps twc || twc.Destroyed || compStandType == null || catchmentKindType == null || setServesM == null)
                return;

            ThingComp comp = null;
            var comps = twc.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (compStandType.IsInstanceOfType(comps[i]))
                    {
                        comp = comps[i];
                        break;
                    }
                }
            }
            if (comp == null)
                return;

            object kind = Enum.ToObject(catchmentKindType, kindByte);
            setServesM.Invoke(comp, new[] { kind });
        }
    }

    // =========================================================================
    // 7. mlie.zonetoschedule (Zone To Schedule)
    // =========================================================================

    /// <summary>
    /// Zone To Schedule (<c>mlie.zonetoschedule</c>):
    /// <c>MapZoneToSchedule.Pawn_TickRare_Patch</c> stores <c>lastManualArea</c> and <c>lastAutoArea</c> in unsaved
    /// static dictionaries that leak across loads and diverge after mid-session resyncs.
    /// Fix: clear both dictionaries on <c>Game.LoadGame</c>, <c>Game.InitNewGame</c>, and <c>ClearAllMapsAndWorld</c>,
    /// and persist both via <see cref="ZoneToScheduleSyncComp"/> during MP saves/resyncs.
    /// </summary>
    [MpCompatFor("mlie.zonetoschedule")]
    internal class AuditZoneToSchedule
    {
        internal static bool Active;
        private static FieldInfo lastManualAreaF;
        private static FieldInfo lastAutoAreaF;
        private static FieldInfo lastScheduleAssignmentF;

        public AuditZoneToSchedule(ModContentPack mod)
        {
            try
            {
                var patchT = AccessTools.TypeByName("MapZoneToSchedule.Pawn_TickRare")
                    ?? AccessTools.TypeByName("MapZoneToSchedule.Pawn_TickRare_Patch");
                if (patchT == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "mlie.zonetoschedule: Pawn_TickRare not found");
                    return;
                }

                lastManualAreaF = AccessTools.Field(patchT, "lastManualArea");
                lastAutoAreaF = AccessTools.Field(patchT, "lastAutoArea");
                lastScheduleAssignmentF = AccessTools.Field(patchT, "lastScheduleAssignment");
                if (lastManualAreaF == null || lastAutoAreaF == null)
                {
                    Log.Warning(AuditWorkUtil.Tag + "mlie.zonetoschedule: static area dictionaries not found");
                    return;
                }

                var me = typeof(AuditZoneToSchedule);
                AuditWorkUtil.Patch(AccessTools.Method(typeof(Game), nameof(Game.LoadGame)), me, prefix: nameof(ClearDictionaries), label: "zonetoschedule LoadGame");
                AuditWorkUtil.Patch(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)), me, prefix: nameof(ClearDictionaries), label: "zonetoschedule InitNewGame");
                AuditWorkUtil.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)), me, postfix: nameof(ClearDictionaries), label: "zonetoschedule ClearAll");

                Active = true;
                Log.Message(AuditWorkUtil.Tag + "mlie.zonetoschedule: static area cache clear + MP resync persistence active");
            }
            catch (Exception e)
            {
                Log.Error(AuditWorkUtil.Tag + "mlie.zonetoschedule init failed: " + e);
            }
        }

        internal static Dictionary<Pawn, string> GetLastManualArea() => lastManualAreaF?.GetValue(null) as Dictionary<Pawn, string>;
        internal static Dictionary<Pawn, string> GetLastAutoArea() => lastAutoAreaF?.GetValue(null) as Dictionary<Pawn, string>;
        internal static Dictionary<Pawn, string> GetLastScheduleAssignment() => lastScheduleAssignmentF?.GetValue(null) as Dictionary<Pawn, string>;

        private static void ClearDictionaries()
        {
            GetLastManualArea()?.Clear();
            GetLastAutoArea()?.Clear();
            GetLastScheduleAssignment()?.Clear();
        }
    }

    /// <summary>
    /// Persists <c>MapZoneToSchedule.Pawn_TickRare</c> static dictionaries across MP resyncs.
    /// Inert when <c>mlie.zonetoschedule</c> is not loaded or in single-player.
    /// </summary>
    public class ZoneToScheduleSyncComp : GameComponent
    {
        private List<Pawn> manualKeys;
        private List<string> manualVals;
        private List<Pawn> autoKeys;
        private List<string> autoVals;
        private List<Pawn> schedKeys;
        private List<string> schedVals;

        public ZoneToScheduleSyncComp(Game game)
        {
        }

        public override void ExposeData()
        {
            if (!AuditZoneToSchedule.Active || !MP.IsInMultiplayer)
                return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                SnapshotDict(AuditZoneToSchedule.GetLastManualArea(), out manualKeys, out manualVals);
                SnapshotDict(AuditZoneToSchedule.GetLastAutoArea(), out autoKeys, out autoVals);
                SnapshotDict(AuditZoneToSchedule.GetLastScheduleAssignment(), out schedKeys, out schedVals);
            }

            Scribe_Collections.Look(ref manualKeys, "mpAuditZts_manualKeys", LookMode.Reference);
            Scribe_Collections.Look(ref manualVals, "mpAuditZts_manualVals", LookMode.Value);
            Scribe_Collections.Look(ref autoKeys, "mpAuditZts_autoKeys", LookMode.Reference);
            Scribe_Collections.Look(ref autoVals, "mpAuditZts_autoVals", LookMode.Value);
            Scribe_Collections.Look(ref schedKeys, "mpAuditZts_schedKeys", LookMode.Reference);
            Scribe_Collections.Look(ref schedVals, "mpAuditZts_schedVals", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                RestoreDict(AuditZoneToSchedule.GetLastManualArea(), manualKeys, manualVals);
                RestoreDict(AuditZoneToSchedule.GetLastAutoArea(), autoKeys, autoVals);
                RestoreDict(AuditZoneToSchedule.GetLastScheduleAssignment(), schedKeys, schedVals);
                manualKeys = null;
                manualVals = null;
                autoKeys = null;
                autoVals = null;
                schedKeys = null;
                schedVals = null;
            }
        }

        private static void SnapshotDict(Dictionary<Pawn, string> src, out List<Pawn> keys, out List<string> vals)
        {
            keys = new List<Pawn>();
            vals = new List<string>();
            if (src == null)
                return;
            foreach (var kv in src)
            {
                if (kv.Key != null && !kv.Key.Destroyed && !kv.Key.Discarded && kv.Value != null)
                {
                    keys.Add(kv.Key);
                    vals.Add(kv.Value);
                }
            }
        }

        private static void RestoreDict(Dictionary<Pawn, string> dst, List<Pawn> keys, List<string> vals)
        {
            if (dst == null)
                return;
            dst.Clear();
            if (keys == null || vals == null)
                return;
            int n = Math.Min(keys.Count, vals.Count);
            for (int i = 0; i < n; i++)
            {
                Pawn p = keys[i];
                string v = vals[i];
                if (p != null && !p.Destroyed && v != null)
                    dst[p] = v;
            }
        }
    }
}
