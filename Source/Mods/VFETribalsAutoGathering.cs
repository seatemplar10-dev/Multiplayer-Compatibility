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

        private static Type compType, modType, settingsType;
        private static FieldInfo fScheduledRitual, fScheduledTarget, fScheduledLocalDayTick, fNextExecutionAbsTick;
        private static MethodInfo mToggle, mIsTechEligible, mTargetValid, mTryExecute, mScheduleNext, mClearSchedule;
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

            mToggle = AccessTools.DeclaredMethod(compType, "Toggle");
            mIsTechEligible = AccessTools.DeclaredMethod(compType, "IsScheduledRitualTechLevelEligible");
            mTargetValid = AccessTools.DeclaredMethod(compType, "ScheduledTargetIsValid");
            mTryExecute = AccessTools.DeclaredMethod(compType, "TryExecuteScheduledGathering");
            mScheduleNext = AccessTools.DeclaredMethod(compType, "ScheduleNextExecutionAfter");
            mClearSchedule = AccessTools.DeclaredMethod(compType, "ClearSchedule");

            fExcludeForced = AccessTools.Field(settingsType, "ExcludePawnsWithPlayerForcedJobs");
            fExcludeMed = AccessTools.Field(settingsType, "ExcludePawnsNeedingMedicalRest");
            fExcludeSlaves = AccessTools.Field(settingsType, "ExcludeSlaves");

            var h = MpCompat.harmony;

            MP.RegisterSyncMethod(typeof(VFETribalsAutoGatheringCompat), nameof(SyncToggle));
            MP.RegisterSyncMethod(typeof(VFETribalsAutoGatheringCompat), nameof(SyncSettings));

            if (mToggle != null)
                h.Patch(mToggle, prefix: new HarmonyMethod(typeof(VFETribalsAutoGatheringCompat), nameof(PreToggle)));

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
            Log.Message(LogPrefix + "Per-faction schedule store, synced Toggle, Spectator-safe tick, and host-synced settings installed.");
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
        }

        private static AutoGatheringScheduleEntry SnapshotFromComp(object comp)
        {
            if (comp == null) return null;
            var ritual = fScheduledRitual?.GetValue(comp) as Precept_Ritual;
            if (ritual == null) return null;
            return new AutoGatheringScheduleEntry
            {
                scheduledRitual = ritual,
                scheduledTarget = fScheduledTarget != null ? (TargetInfo)fScheduledTarget.GetValue(comp) : TargetInfo.Invalid,
                scheduledLocalDayTick = fScheduledLocalDayTick != null ? (int)fScheduledLocalDayTick.GetValue(comp) : -1,
                nextExecutionAbsTick = fNextExecutionAbsTick != null ? (long)fNextExecutionAbsTick.GetValue(comp) : -1L,
            };
        }

        private static bool PreToggle(object __instance, Precept_Ritual ritual, TargetInfo target)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            SyncToggle(ritual, target.HasThing ? target.Thing : null, target.Cell, target.Map);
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
        public int scheduledLocalDayTick = -1;
        public long nextExecutionAbsTick = -1L;

        public void ExposeData()
        {
            Scribe_References.Look(ref scheduledRitual, "scheduledRitual");
            Scribe_TargetInfo.Look(ref scheduledTarget, "scheduledTarget");
            Scribe_Values.Look(ref scheduledLocalDayTick, "scheduledLocalDayTick", -1);
            Scribe_Values.Look(ref nextExecutionAbsTick, "nextExecutionAbsTick", -1L);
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
                        || kv.Value.scheduledLocalDayTick < 0
                        || TribalsEraStore.IsSpectatorId(kv.Key, spec))
                    .Select(kv => kv.Key).ToList();
                for (int i = 0; i < toDrop.Count; i++) schedules.Remove(toDrop[i]);
            }
        }
    }
}
