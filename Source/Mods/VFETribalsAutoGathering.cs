using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>
    /// VFE Tribals Auto Gathering (sk.tribalsautogathering, 3781460271) full multifaction &amp; MP determinism compat (AG-1).
    /// Supersedes FullTribalsAutoTech (removed from FullCust10.cs).
    /// </summary>
    [MpCompatFor("sk.tribalsautogathering")]
    public class VFETribalsAutoGatheringCompat
    {
        private const string LogPrefix = "[MPCompat - VFE Tribals Auto Gathering] ";

        internal static bool Active;

        private static Type compType, modType, settingsType, scheduleModeType;
        private static FieldInfo fScheduledRitual, fScheduledTarget, fScheduledLocalDayTick, fNextExecutionAbsTick;
        private static FieldInfo fScheduleMode, fScheduledLocalDayTickB, fObservedCooldownTicks, fObservedAgainstDefCooldownTicks;
        private static MethodInfo mToggle, mSetSchedule, mDisable, mTryGetSchedule, mIsTechEligible, mTargetValid, mTryExecute, mScheduleNext, mScheduleNextNew, mClearSchedule;
        private static bool isNewApi;
        private static FieldInfo fExcludeForced, fExcludeMed, fExcludeSlaves;

        private static bool localBackupCaptured;
        private static bool localForced, localMed = true, localSlaves;
        [ThreadStatic] private static bool inSettingsWindow;
        [ThreadStatic] private static bool inTick;

        public VFETribalsAutoGatheringCompat(ModContentPack mod)
        {
            compType = AccessTools.TypeByName("VFE_Tribals_Auto_Gathering.AutoTribalGatheringGameComponent");
            modType = AccessTools.TypeByName("VFE_Tribals_Auto_Gathering.Mod");
            settingsType = AccessTools.TypeByName("VFE_Tribals_Auto_Gathering.ModSettings");

            if (compType == null || settingsType == null)
            {
                Log.Error(LogPrefix + "core types not found, compat inactive");
                return;
            }

            fScheduledRitual = AccessTools.Field(compType, "scheduledRitual");
            fScheduledTarget = AccessTools.Field(compType, "scheduledTarget");
            fScheduledLocalDayTick = AccessTools.Field(compType, "scheduledLocalDayTick");
            fNextExecutionAbsTick = AccessTools.Field(compType, "nextExecutionAbsTick");

            fScheduleMode = AccessTools.Field(compType, "scheduleMode");
            scheduleModeType = fScheduleMode?.FieldType;
            fScheduledLocalDayTickB = AccessTools.Field(compType, "scheduledLocalDayTickB");
            fObservedCooldownTicks = AccessTools.Field(compType, "observedCooldownTicks");
            fObservedAgainstDefCooldownTicks = AccessTools.Field(compType, "observedAgainstDefCooldownTicks");

            mToggle = AccessTools.DeclaredMethod(compType, "Toggle");
            mSetSchedule = AccessTools.DeclaredMethod(compType, "SetSchedule");
            mDisable = AccessTools.DeclaredMethod(compType, "Disable");
            mTryGetSchedule = AccessTools.DeclaredMethod(compType, "TryGetSchedule");
            mIsTechEligible = AccessTools.DeclaredMethod(compType, "IsScheduledRitualTechLevelEligible");
            mTargetValid = AccessTools.DeclaredMethod(compType, "ScheduledTargetIsValid");
            mTryExecute = AccessTools.DeclaredMethod(compType, "TryExecuteScheduledGathering");
            mScheduleNext = AccessTools.DeclaredMethod(compType, "ScheduleNextExecutionAfter");
            mScheduleNextNew = AccessTools.DeclaredMethod(compType, "ScheduleNextExecution", new[] { typeof(bool) });
            mClearSchedule = AccessTools.DeclaredMethod(compType, "ClearSchedule");

            isNewApi = mToggle == null && mSetSchedule != null;
            if (mToggle == null && mSetSchedule == null)
            {
                Log.Error(LogPrefix + "neither Toggle nor SetSchedule found on AutoTribalGatheringGameComponent, compat inactive");
                return;
            }
            if (isNewApi && (scheduleModeType == null || mDisable == null || mScheduleNextNew == null))
            {
                Log.Error(LogPrefix + $"new SetSchedule API incomplete (scheduleMode={scheduleModeType != null} Disable={mDisable != null} ScheduleNextExecution={mScheduleNextNew != null}), compat inactive");
                return;
            }

            fExcludeForced = AccessTools.Field(settingsType, "ExcludePawnsWithPlayerForcedJobs");
            fExcludeMed = AccessTools.Field(settingsType, "ExcludePawnsNeedingMedicalRest");
            fExcludeSlaves = AccessTools.Field(settingsType, "ExcludeSlaves");

            var h = MpCompat.harmony;

            MP.RegisterSyncMethod(typeof(VFETribalsAutoGatheringCompat), nameof(SyncToggle));
            MP.RegisterSyncMethod(typeof(VFETribalsAutoGatheringCompat), nameof(SyncSetSchedule));
            MP.RegisterSyncMethod(typeof(VFETribalsAutoGatheringCompat), nameof(SyncDisable));
            MP.RegisterSyncMethod(typeof(VFETribalsAutoGatheringCompat), nameof(SyncSettings));

            if (mToggle != null)
                h.Patch(mToggle, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreToggle)));
            if (mSetSchedule != null)
                h.Patch(mSetSchedule, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreSetSchedule)));
            if (mDisable != null)
                h.Patch(mDisable, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreDisable)));

            var tick = AccessTools.DeclaredMethod(compType, "GameComponentTick");
            if (tick != null)
                h.Patch(tick, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreGameComponentTick)));

            var loaded = AccessTools.DeclaredMethod(compType, "LoadedGame");
            if (loaded != null)
                h.Patch(loaded, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreLoadedGame)));

            var isSched = AccessTools.DeclaredMethod(compType, "IsScheduledFor");
            if (isSched != null)
                h.Patch(isSched, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreIsScheduledFor)));

            var tryHour = AccessTools.DeclaredMethod(compType, "TryGetScheduledHour");
            if (tryHour != null)
                h.Patch(tryHour, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreTryGetScheduledHour)));
            if (mTryGetSchedule != null)
                h.Patch(mTryGetSchedule, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreTryGetSchedule)));

            // Tooltip patch (new API reads DescribeSchedule() and NextExecutionAbsTick directly from Instance).
            var descPatchType = AccessTools.TypeByName("VFE_Tribals_Auto_Gathering.Command_Ritual_DescPostfix_Patch");
            var descPost = descPatchType == null ? null : AccessTools.DeclaredMethod(descPatchType, "Postfix");
            if (descPost != null)
            {
                h.Patch(descPost,
                    prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreDescPostfix)),
                    finalizer: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(FinalizerDescPostfix)));
            }

            if (modType != null)
            {
                var doWin = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents");
                if (doWin != null)
                    h.Patch(doWin,
                        prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreDoSettingsWindow)),
                        finalizer: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(FinalizerDoSettingsWindow)));
            }

            h.Patch(AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings)),
                postfix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PostWriteSettings)));

            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, postfix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PostClearAllMapsAndWorld)));

            Active = true;
            Log.Message(LogPrefix + $"Per-faction schedule store ({(isNewApi ? "SetSchedule/Disable" : "Toggle")} API), Spectator-safe tick, and host-synced settings installed.");
        }

        private static bool IsRealPlayer(Faction f)
            => f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f, TribalsEraStore.Spectator());

        private static GameComponent GetModComp() => Current.Game?.GetComponent(compType);

        private static void LoadIntoComp(object comp, AutoGatheringScheduleEntry rec)
        {
            if (comp == null) return;
            fScheduledRitual?.SetValue(comp, rec?.scheduledRitual);
            fScheduledTarget?.SetValue(comp, rec != null ? rec.scheduledTarget : TargetInfo.Invalid);
            fScheduledLocalDayTick?.SetValue(comp, rec != null ? rec.scheduledLocalDayTick : -1);
            fNextExecutionAbsTick?.SetValue(comp, rec != null ? rec.nextExecutionAbsTick : -1L);
            if (fScheduleMode != null && scheduleModeType != null)
                fScheduleMode.SetValue(comp, Enum.ToObject(scheduleModeType, rec != null ? rec.scheduleMode : 0));
            fScheduledLocalDayTickB?.SetValue(comp, rec != null ? rec.scheduledLocalDayTickB : -1);
            fObservedCooldownTicks?.SetValue(comp, rec != null ? rec.observedCooldownTicks : -1);
            fObservedAgainstDefCooldownTicks?.SetValue(comp, rec != null ? rec.observedAgainstDefCooldownTicks : -1);
        }

        private static AutoGatheringScheduleEntry SnapshotFromComp(object comp)
        {
            if (comp == null) return null;
            var ritual = fScheduledRitual?.GetValue(comp) as Precept_Ritual;
            int mode = fScheduleMode != null ? Convert.ToInt32(fScheduleMode.GetValue(comp)) : (ritual != null ? 1 : 0);
            if (ritual == null || (fScheduleMode != null && mode == 0)) return null;
            return new AutoGatheringScheduleEntry
            {
                scheduledRitual = ritual,
                scheduledTarget = fScheduledTarget != null ? (TargetInfo)fScheduledTarget.GetValue(comp) : TargetInfo.Invalid,
                scheduleMode = mode,
                scheduledLocalDayTick = fScheduledLocalDayTick != null ? (int)fScheduledLocalDayTick.GetValue(comp) : -1,
                scheduledLocalDayTickB = fScheduledLocalDayTickB != null ? (int)fScheduledLocalDayTickB.GetValue(comp) : -1,
                nextExecutionAbsTick = fNextExecutionAbsTick != null ? (long)fNextExecutionAbsTick.GetValue(comp) : -1L,
                observedCooldownTicks = fObservedCooldownTicks != null ? (int)fObservedCooldownTicks.GetValue(comp) : -1,
                observedAgainstDefCooldownTicks = fObservedAgainstDefCooldownTicks != null ? (int)fObservedAgainstDefCooldownTicks.GetValue(comp) : -1,
            };
        }

        private static bool PreToggle(object __instance, Precept_Ritual ritual, TargetInfo target)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            SyncToggle(ritual, target.HasThing ? target.Thing : null, target.Cell, target.Map);
            return false;
        }

        private static bool PreSetSchedule(object __instance, Precept_Ritual ritual, TargetInfo target, object mode, int dayTickA, int dayTickB)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            SyncSetSchedule(ritual, target.HasThing ? target.Thing : null, target.Cell, target.Map, Convert.ToInt32(mode), dayTickA, dayTickB);
            return false;
        }

        private static bool PreDisable(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            SyncDisable();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncToggle(Precept_Ritual ritual, Thing targetThing, IntVec3 targetCell, Map targetMap)
        {
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            var modComp = GetModComp();
            var faction = Faction.OfPlayerSilentFail;
            if (mpComp == null || modComp == null || !IsRealPlayer(faction)) return;

            TargetInfo target = targetThing != null
                ? new TargetInfo(targetThing)
                : (targetMap != null ? new TargetInfo(targetCell, targetMap) : TargetInfo.Invalid);

            mpComp.schedules.TryGetValue(faction.loadID, out var existing);
            LoadIntoComp(modComp, existing);
            try
            {
                mToggle?.Invoke(modComp, new object[] { ritual, target });
                var updated = SnapshotFromComp(modComp);
                if (updated != null)
                    mpComp.schedules[faction.loadID] = updated;
                else
                    mpComp.schedules.Remove(faction.loadID);
            }
            finally
            {
                LoadIntoComp(modComp, null);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetSchedule(Precept_Ritual ritual, Thing targetThing, IntVec3 targetCell, Map targetMap, int mode, int dayTickA, int dayTickB)
        {
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            var modComp = GetModComp();
            var faction = Faction.OfPlayerSilentFail;
            if (mpComp == null || modComp == null || scheduleModeType == null || !IsRealPlayer(faction)) return;

            TargetInfo target = targetThing != null
                ? new TargetInfo(targetThing)
                : (targetMap != null ? new TargetInfo(targetCell, targetMap) : TargetInfo.Invalid);

            mpComp.schedules.TryGetValue(faction.loadID, out var existing);
            LoadIntoComp(modComp, existing);
            try
            {
                object enumMode = Enum.ToObject(scheduleModeType, mode);
                mSetSchedule?.Invoke(modComp, new object[] { ritual, target, enumMode, dayTickA, dayTickB });
                var updated = SnapshotFromComp(modComp);
                if (updated != null)
                    mpComp.schedules[faction.loadID] = updated;
                else
                    mpComp.schedules.Remove(faction.loadID);
            }
            finally
            {
                LoadIntoComp(modComp, null);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDisable()
        {
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            var modComp = GetModComp();
            var faction = Faction.OfPlayerSilentFail;
            if (mpComp == null || modComp == null || !IsRealPlayer(faction)) return;

            mpComp.schedules.TryGetValue(faction.loadID, out var existing);
            LoadIntoComp(modComp, existing);
            try
            {
                mDisable?.Invoke(modComp, null);
                mpComp.schedules.Remove(faction.loadID);
            }
            finally
            {
                LoadIntoComp(modComp, null);
            }
        }

        private static bool PreIsScheduledFor(Precept_Ritual ritual, TargetInfo target, ref bool __result)
        {
            if (!MP.IsInMultiplayer || inTick) return true;
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            var faction = Faction.OfPlayerSilentFail;
            if (mpComp == null || !IsRealPlayer(faction) || !mpComp.schedules.TryGetValue(faction.loadID, out var rec) || rec == null)
            {
                __result = false;
                return false;
            }
            if (isNewApi && rec.scheduleMode == 0)
            {
                __result = false;
                return false;
            }
            __result = rec.scheduledRitual == ritual && rec.scheduledTarget == target;
            return false;
        }

        private static bool PreTryGetScheduledHour(Precept_Ritual ritual, TargetInfo target, out int hourOfDay, ref bool __result)
        {
            hourOfDay = -1;
            if (!MP.IsInMultiplayer || inTick) return true;
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            var faction = Faction.OfPlayerSilentFail;
            if (mpComp != null && IsRealPlayer(faction) && mpComp.schedules.TryGetValue(faction.loadID, out var rec) && rec != null
                && rec.scheduledRitual == ritual && rec.scheduledTarget == target)
            {
                hourOfDay = rec.scheduledLocalDayTick / 2500;
                __result = true;
                return false;
            }
            __result = false;
            return false;
        }

        private static bool PreTryGetSchedule(Precept_Ritual ritual, TargetInfo target, object[] __args, ref bool __result)
        {
            if (!MP.IsInMultiplayer || inTick) return true;
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            var faction = Faction.OfPlayerSilentFail;
            if (mpComp != null && scheduleModeType != null && IsRealPlayer(faction)
                && mpComp.schedules.TryGetValue(faction.loadID, out var rec) && rec != null
                && rec.scheduleMode != 0 && rec.scheduledRitual == ritual && rec.scheduledTarget == target)
            {
                __args[2] = Enum.ToObject(scheduleModeType, rec.scheduleMode);
                __args[3] = rec.scheduledLocalDayTick;
                __args[4] = rec.scheduledLocalDayTickB;
                __result = true;
                return false;
            }
            if (scheduleModeType != null) __args[2] = Enum.ToObject(scheduleModeType, 0);
            __args[3] = -1;
            __args[4] = -1;
            __result = false;
            return false;
        }

        private static void PreDescPostfix(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || inTick) return;
            var modComp = GetModComp();
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            var faction = Faction.OfPlayerSilentFail;
            if (modComp == null || mpComp == null || !IsRealPlayer(faction)) return;
            mpComp.schedules.TryGetValue(faction.loadID, out var rec);
            LoadIntoComp(modComp, rec);
            __state = true;
        }

        private static Exception FinalizerDescPostfix(bool __state, Exception __exception)
        {
            if (__state)
                LoadIntoComp(GetModComp(), null);
            return __exception;
        }

        private static bool PreLoadedGame()
        {
            // Keep persisted deterministic nextExecutionAbsTick across clients in MP.
            return !MP.IsInMultiplayer;
        }

        private static bool PreGameComponentTick(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            if (mpComp == null || mpComp.schedules.Count == 0 || Find.World == null || Find.World.factionManager == null) return false;

            var factionIds = mpComp.schedules.Keys.ToList();
            factionIds.Sort();

            for (int i = 0; i < factionIds.Count; i++)
            {
                int fid = factionIds[i];
                if (!mpComp.schedules.TryGetValue(fid, out var rec) || rec == null || rec.scheduledRitual == null)
                {
                    mpComp.schedules.Remove(fid);
                    continue;
                }

                Faction f = Find.World.factionManager.AllFactionsListForReading.FirstOrDefault(x => x != null && x.loadID == fid);
                if (!IsRealPlayer(f))
                {
                    mpComp.schedules.Remove(fid);
                    continue;
                }

                Map targetMap = rec.scheduledTarget.IsValid ? rec.scheduledTarget.Map : null;
                FullCust3.Push(targetMap, f);
                inTick = true;
                try
                {
                    TribalsEraStore.Ensure();
                    LoadIntoComp(__instance, rec);

                    bool techOk = mIsTechEligible != null && (bool)mIsTechEligible.Invoke(__instance, null);
                    if (!techOk)
                    {
                        mClearSchedule?.Invoke(__instance, null);
                        Messages.Message("VFETribalsAutoGathering.ScheduleCancelledTechLevel".Translate(), MessageTypeDefOf.NeutralEvent, false);
                    }
                    else if (rec.nextExecutionAbsTick >= 0 && GenTicks.TicksAbs >= rec.nextExecutionAbsTick)
                    {
                        bool mapOwnerOk = targetMap != null && targetMap.ParentFaction == f;
                        bool targetOk = mapOwnerOk && mTargetValid != null && (bool)mTargetValid.Invoke(__instance, null);
                        if (!targetOk)
                        {
                            mClearSchedule?.Invoke(__instance, null);
                            Messages.Message("VFETribalsAutoGathering.ScheduleCancelled".Translate(), MessageTypeDefOf.NeutralEvent, false);
                        }
                        else if (isNewApi)
                        {
                            mTryExecute?.Invoke(__instance, null);
                            mScheduleNextNew?.Invoke(__instance, new object[] { true });
                        }
                        else
                        {
                            mScheduleNext?.Invoke(__instance, new object[] { (long)GenTicks.TicksAbs });
                            mTryExecute?.Invoke(__instance, null);
                        }
                    }

                    var after = SnapshotFromComp(__instance);
                    if (after != null) mpComp.schedules[fid] = after;
                    else mpComp.schedules.Remove(fid);
                }
                finally
                {
                    inTick = false;
                    LoadIntoComp(__instance, null);
                    FullCust3.Pop(targetMap);
                }
            }
            return false;
        }

        // ---- Settings Sync ----

        internal static void ReadLiveSettings(out bool forced, out bool med, out bool slaves)
        {
            forced = fExcludeForced != null && (bool)fExcludeForced.GetValue(null);
            med = fExcludeMed == null || (bool)fExcludeMed.GetValue(null);
            slaves = fExcludeSlaves != null && (bool)fExcludeSlaves.GetValue(null);
        }

        internal static void ApplySettings(bool forced, bool med, bool slaves, bool isSessionApply)
        {
            if (!Active) return;
            if (isSessionApply && !localBackupCaptured)
            {
                ReadLiveSettings(out localForced, out localMed, out localSlaves);
                localBackupCaptured = true;
            }
            fExcludeForced?.SetValue(null, forced);
            fExcludeMed?.SetValue(null, med);
            fExcludeSlaves?.SetValue(null, slaves);
        }

        private static void RestoreLocalSettings()
        {
            if (!localBackupCaptured) return;
            localBackupCaptured = false;
            ApplySettings(localForced, localMed, localSlaves, isSessionApply: false);
        }

        private static void PreDoSettingsWindow()
        {
            if (!MP.IsInMultiplayer || !localBackupCaptured || inSettingsWindow) return;
            inSettingsWindow = true;
            ApplySettings(localForced, localMed, localSlaves, isSessionApply: false);
        }

        private static Exception FinalizerDoSettingsWindow(Exception __exception)
        {
            if (inSettingsWindow)
            {
                inSettingsWindow = false;
                ReadLiveSettings(out localForced, out localMed, out localSlaves);
                var mpComp = GameComponent_AutoGatheringMp.Instance;
                if (MP.IsInMultiplayer && mpComp != null && mpComp.settingsCaptured)
                    ApplySettings(mpComp.excludeForced, mpComp.excludeMed, mpComp.excludeSlaves, isSessionApply: true);
            }
            return __exception;
        }

        private static void PostWriteSettings(Mod __instance)
        {
            if (!Active || Current.Game == null || __instance == null || __instance.GetType() != modType) return;
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            if (mpComp == null) return;

            bool forced, med, slaves;
            if (localBackupCaptured && MP.IsInMultiplayer)
            {
                forced = localForced; med = localMed; slaves = localSlaves;
            }
            else
            {
                ReadLiveSettings(out forced, out med, out slaves);
            }

            if (!MP.IsInMultiplayer)
            {
                mpComp.StoreSettings(forced, med, slaves);
                return;
            }
            if (!MP.InInterface) return;
            if (mpComp.settingsCaptured && mpComp.excludeForced == forced && mpComp.excludeMed == med && mpComp.excludeSlaves == slaves)
                return;

            SyncSettings(forced, med, slaves);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSettings(bool forced, bool med, bool slaves)
        {
            var mpComp = GameComponent_AutoGatheringMp.Instance;
            if (mpComp == null) return;
            mpComp.StoreSettings(forced, med, slaves);
            if (MP.IsInMultiplayer)
                ApplySettings(forced, med, slaves, isSessionApply: true);
        }

        private static void PostClearAllMapsAndWorld()
        {
            inTick = false;
            RestoreLocalSettings();
            GameComponent_AutoGatheringMp.Instance = null;
        }
    }

    public sealed class AutoGatheringScheduleEntry : IExposable
    {
        public Precept_Ritual scheduledRitual;
        public TargetInfo scheduledTarget = TargetInfo.Invalid;
        public int scheduleMode;
        public int scheduledLocalDayTick = -1;
        public int scheduledLocalDayTickB = -1;
        public long nextExecutionAbsTick = -1L;
        public int observedCooldownTicks = -1;
        public int observedAgainstDefCooldownTicks = -1;

        public void ExposeData()
        {
            Scribe_References.Look(ref scheduledRitual, "scheduledRitual");
            Scribe_TargetInfo.Look(ref scheduledTarget, "scheduledTarget");
            Scribe_Values.Look(ref scheduleMode, "scheduleMode", 0);
            Scribe_Values.Look(ref scheduledLocalDayTick, "scheduledLocalDayTick", -1);
            Scribe_Values.Look(ref scheduledLocalDayTickB, "scheduledLocalDayTickB", -1);
            Scribe_Values.Look(ref nextExecutionAbsTick, "nextExecutionAbsTick", -1L);
            Scribe_Values.Look(ref observedCooldownTicks, "observedCooldownTicks", -1);
            Scribe_Values.Look(ref observedAgainstDefCooldownTicks, "observedAgainstDefCooldownTicks", -1);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && scheduleMode == 0 && scheduledLocalDayTick >= 0)
                scheduleMode = 1; // migrate legacy DailyAtHour save entries
        }
    }

    public class GameComponent_AutoGatheringMp : GameComponent
    {
        public static GameComponent_AutoGatheringMp Instance;

        public SortedDictionary<int, AutoGatheringScheduleEntry> schedules = new SortedDictionary<int, AutoGatheringScheduleEntry>();
        public bool settingsCaptured;
        public bool excludeForced;
        public bool excludeMed = true;
        public bool excludeSlaves;

        public GameComponent_AutoGatheringMp(Game game)
        {
            Instance = this;
        }

        internal void StoreSettings(bool forced, bool med, bool slaves)
        {
            settingsCaptured = true;
            excludeForced = forced;
            excludeMed = med;
            excludeSlaves = slaves;
        }

        private void InitSession()
        {
            if (!VFETribalsAutoGatheringCompat.Active) return;
            if (!MP.IsInMultiplayer)
            {
                VFETribalsAutoGatheringCompat.ReadLiveSettings(out var f, out var m, out var s);
                StoreSettings(f, m, s);
                return;
            }
            if (!settingsCaptured && MP.IsHosting)
            {
                VFETribalsAutoGatheringCompat.ReadLiveSettings(out var f, out var m, out var s);
                StoreSettings(f, m, s);
            }
            if (settingsCaptured)
                VFETribalsAutoGatheringCompat.ApplySettings(excludeForced, excludeMed, excludeSlaves, isSessionApply: true);
        }

        public override void StartedNewGame() { base.StartedNewGame(); Instance = this; InitSession(); }
        public override void LoadedGame() { base.LoadedGame(); Instance = this; InitSession(); }
        public override void FinalizeInit() { base.FinalizeInit(); Instance = this; InitSession(); }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!VFETribalsAutoGatheringCompat.Active) return;

            Scribe_Values.Look(ref settingsCaptured, "agSettingsCaptured", false, true);
            Scribe_Values.Look(ref excludeForced, "agExcludeForced", false, true);
            Scribe_Values.Look(ref excludeMed, "agExcludeMed", true, true);
            Scribe_Values.Look(ref excludeSlaves, "agExcludeSlaves", false, true);

            List<int> ids = null;
            List<AutoGatheringScheduleEntry> vals = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                ids = new List<int>(schedules.Count);
                vals = new List<AutoGatheringScheduleEntry>(schedules.Count);
                foreach (var kv in schedules)
                {
                    if (kv.Value == null || kv.Value.scheduledRitual == null) continue;
                    if (TribalsEraStore.IsSpectatorId(kv.Key, TribalsEraStore.Spectator())) continue;
                    ids.Add(kv.Key);
                    vals.Add(kv.Value);
                }
            }
            Scribe_Collections.Look(ref ids, "agFactionIds", LookMode.Value);
            Scribe_Collections.Look(ref vals, "agSchedules", LookMode.Deep);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var rebuilt = new SortedDictionary<int, AutoGatheringScheduleEntry>();
                if (ids != null && vals != null)
                {
                    int n = Math.Min(ids.Count, vals.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (vals[i] != null)
                            rebuilt[ids[i]] = vals[i];
                    }
                }
                schedules = rebuilt;
            }

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                schedules ??= new SortedDictionary<int, AutoGatheringScheduleEntry>();
                var spec = TribalsEraStore.Spectator();
                var toDrop = schedules.Where(kv =>
                        kv.Value == null
                        || kv.Value.scheduledRitual == null
                        || !kv.Value.scheduledTarget.IsValid
                        || kv.Value.scheduleMode == 0
                        || (kv.Value.scheduleMode != 3 && kv.Value.scheduledLocalDayTick < 0)
                        || TribalsEraStore.IsSpectatorId(kv.Key, spec))
                    .Select(kv => kv.Key).ToList();
                for (int i = 0; i < toDrop.Count; i++) schedules.Remove(toDrop[i]);
            }
        }
    }
}
