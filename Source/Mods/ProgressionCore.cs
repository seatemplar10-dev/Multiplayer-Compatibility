using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>Progression: Core by Ferny (ferny.progressioncore, 3301868772) — Row 522 + PC-1 fixes.</summary>
    /// <remarks>
    /// - Host-syncs ProgressionCoreSettings (allPointsToSelectedProject, researchComplectionPercent) globally in MP (backed up and restored on
    ///   DoSettingsWindowContents and MemoryUtility.ClearAllMapsAndWorld), plus synced on settings window close.
    /// - Guards ProgressionCore.ResearchManager_FinishProject_Patch Prefix/Postfix against Spectator.
    /// - Scopes ProgressionCore.VFETribals_ResearchManager_FinishProject_Patch.RegisterLetter per real player faction via persisted
    ///   cultureLetterSentFactions instead of inspecting client-local Find.LetterStack.letters (prevents nextLetterID desync).
    /// </remarks>
    [MpCompatFor("ferny.progressioncore")]
    public class ProgressionCore
    {
        private const string LogPrefix = "[MPCompat - Progression Core] ";
        internal static FieldInfo percentField, allField, promptJoinersField;
        internal static Type modType;
        private static FieldInfo vfetCultureDefField;
        private static FieldInfo fSuppressJoinerLetter;
        private static MethodInfo mJoinerAccept, mJoinerReject, mClassicalPerkToggle;
        private static Type perkDefType;
        private static readonly Dictionary<int, Dialog_MessageBox> PendingJoinerDialogs = new();

        // Local settings backup restored during DoSettingsWindowContents and on ClearAllMapsAndWorld.
        private static bool localBackupCaptured;
        private static float localPercentBackup = 1f;
        private static bool localAllBackup = true;
        private static bool localPromptJoinersBackup = true;
        [ThreadStatic] private static bool inSettingsWindow;

        // Set last: until then the component and every patch method return at once.
        internal static volatile bool Active;

        public ProgressionCore(ModContentPack mod)
        {
            if (LabOff.Row(522))
            {
                Log.Message(LogPrefix + "row 522 switched off by the lab, the 2 settings stay local to each PC");
                return;
            }

            var settingsType = AccessTools.TypeByName("ProgressionCore.ProgressionCoreSettings");
            modType = AccessTools.TypeByName("ProgressionCore.ProgressionCoreMod");
            percentField = settingsType == null ? null : AccessTools.Field(settingsType, "researchComplectionPercent");
            allField = settingsType == null ? null : AccessTools.Field(settingsType, "allPointsToSelectedProject");
            promptJoinersField = settingsType == null ? null : AccessTools.Field(settingsType, "promptForGatheringJoiners");
            var gather = AccessTools.Method("ProgressionCore.RitualOutcomeEffectWorker_TribalGathering_Apply_Patch:GatheringProjects");
            var target = AccessTools.Method("ProgressionCore.RitualObligationTargetWorker_AnyGatherSpotForAdvancement_CanUseTargetInternal_Patch:NoEnoughResearchProjectsFinished");
            if (percentField == null || allField == null || percentField.FieldType != typeof(float) || allField.FieldType != typeof(bool)
                || modType == null || gather == null || target == null)
            {
                Log.Error(LogPrefix + "row 522: ProgressionCore members not found (settings fields " + (percentField != null && allField != null)
                          + ", mod type " + (modType != null) + ", GatheringProjects " + (gather != null) + ", NoEnoughResearchProjectsFinished " + (target != null)
                          + "), the 2 settings stay local to each PC");
                return;
            }

            var defsOfType = AccessTools.TypeByName("ProgressionCore.DefsOf");
            vfetCultureDefField = defsOfType == null ? null : AccessTools.Field(defsOfType, "VFET_Culture");

            var h = MpCompat.harmony;

            // Keep existing UseSyncedPrefix/RestorePostfix safety wrappers on both sim methods as defense in depth.
            var swap = new HarmonyMethod(typeof(ProgressionCore), nameof(UseSyncedPrefix));
            var restore = new HarmonyMethod(typeof(ProgressionCore), nameof(RestorePostfix));
            h.Patch(gather, prefix: swap, postfix: restore);
            h.Patch(target, prefix: swap, postfix: restore);

            // Global settings window backup/restore + WriteSettings push + ClearAllMapsAndWorld restore.
            var doSettings = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents");
            if (doSettings != null)
                h.Patch(doSettings,
                    prefix: new HarmonyMethod(typeof(ProgressionCore), nameof(PreDoSettingsWindow)),
                    finalizer: new HarmonyMethod(typeof(ProgressionCore), nameof(FinalizerDoSettingsWindow)));

            h.Patch(AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings)),
                postfix: new HarmonyMethod(typeof(ProgressionCore), nameof(WriteSettingsPostfix)));

            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, postfix: new HarmonyMethod(typeof(ProgressionCore), nameof(PostClearAllMapsAndWorld)));

            // PC-1: Spectator guard on ProgressionCore.ResearchManager_FinishProject_Patch Prefix/Postfix.
            var finPre = AccessTools.Method("ProgressionCore.ResearchManager_FinishProject_Patch:Prefix");
            var finPost = AccessTools.Method("ProgressionCore.ResearchManager_FinishProject_Patch:Postfix");
            if (finPre != null)
                h.Patch(finPre, prefix: new HarmonyMethod(typeof(ProgressionCore), nameof(PreFinishPatchPrefix)));
            if (finPost != null)
                h.Patch(finPost, prefix: new HarmonyMethod(typeof(ProgressionCore), nameof(PreFinishPatchPostfix)));

            // PC-1: Per-faction deterministic RegisterLetter (never branch on client-local Find.LetterStack.letters!).
            var regLetter = AccessTools.Method("ProgressionCore.VFETribals_ResearchManager_FinishProject_Patch:RegisterLetter");
            if (regLetter != null)
                h.Patch(regLetter, prefix: new HarmonyMethod(typeof(ProgressionCore), nameof(PreRegisterCultureLetter)));

            // #4a & #4b wrapped in try/catch so optional mod changes can never prevent Active = true
            try
            {
                var joinerT = AccessTools.TypeByName("ProgressionCore.GatheringJoinerPrompt");
                if (joinerT != null)
                {
                    fSuppressJoinerLetter = AccessTools.Field(joinerT, "suppressJoinerLetter");
                    mJoinerAccept = AccessTools.DeclaredMethod(joinerT, "Accept", new[] { typeof(Pawn), typeof(IntVec3), typeof(Map), typeof(WipeMode) });
                    mJoinerReject = AccessTools.DeclaredMethod(joinerT, "Reject", new[] { typeof(Pawn) });
                    var mSpawnJoiner = AccessTools.DeclaredMethod(joinerT, "SpawnJoiner", new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(WipeMode) });
                    if (mSpawnJoiner != null && mJoinerAccept != null && mJoinerReject != null)
                    {
                        MP.RegisterSyncMethod(typeof(ProgressionCore), nameof(SyncAcceptJoiner));
                        MP.RegisterSyncMethod(typeof(ProgressionCore), nameof(SyncRejectJoiner));
                        h.Patch(mSpawnJoiner, prefix: new HarmonyMethod(typeof(ProgressionCore), nameof(PreSpawnJoiner)) { priority = Priority.First });
                    }
                }

                var cpT = AccessTools.TypeByName("ProgressionCore.ClassicalPerks");
                perkDefType = AccessTools.TypeByName("VFEC.Perks.PerkDef");
                mClassicalPerkToggle = cpT == null ? null : AccessTools.DeclaredMethod(cpT, "Toggle", new[] { typeof(Def), typeof(bool) });
                if (mClassicalPerkToggle != null)
                {
                    MP.RegisterSyncMethod(typeof(ProgressionCore), nameof(SyncToggleClassicalPerk));
                    h.Patch(mClassicalPerkToggle, prefix: new HarmonyMethod(typeof(ProgressionCore), nameof(PreClassicalPerkToggle)) { priority = Priority.First });
                }
            }
            catch (Exception ex)
            {
                Log.Error(LogPrefix + "#4 joiner/perk patch failed: " + ex);
            }

            MP.RegisterSyncMethod(typeof(ProgressionCore), nameof(SyncedSet));
            Active = true;
            Log.Message(LogPrefix + "row 522 + PC-1 + #4: global synced settings, Spectator guards, joiner prompt, and ClassicalPerks.Toggle active.");
        }

        internal static float LocalPercent => (float)percentField.GetValue(null);
        internal static bool LocalAll => (bool)allField.GetValue(null);
        internal static bool LocalPromptJoiners => promptJoinersField == null || (bool)promptJoinersField.GetValue(null);

        internal static void ApplySessionSettingsGlobally(float percent, bool all, bool promptJoiners)
        {
            if (!Active) return;
            if (!localBackupCaptured)
            {
                localPercentBackup = LocalPercent;
                localAllBackup = LocalAll;
                localPromptJoinersBackup = LocalPromptJoiners;
                localBackupCaptured = true;
            }
            percentField.SetValue(null, percent);
            allField.SetValue(null, all);
            promptJoinersField?.SetValue(null, promptJoiners);
        }

        internal static void RestoreLocalSettings()
        {
            if (!localBackupCaptured || !Active) return;
            localBackupCaptured = false;
            percentField.SetValue(null, localPercentBackup);
            allField.SetValue(null, localAllBackup);
            promptJoinersField?.SetValue(null, localPromptJoinersBackup);
        }

        private static void PreDoSettingsWindow()
        {
            if (!MP.IsInMultiplayer || !localBackupCaptured || inSettingsWindow) return;
            inSettingsWindow = true;
            percentField.SetValue(null, localPercentBackup);
            allField.SetValue(null, localAllBackup);
            promptJoinersField?.SetValue(null, localPromptJoinersBackup);
        }

        private static Exception FinalizerDoSettingsWindow(Exception __exception)
        {
            if (inSettingsWindow)
            {
                inSettingsWindow = false;
                localPercentBackup = LocalPercent;
                localAllBackup = LocalAll;
                localPromptJoinersBackup = LocalPromptJoiners;
                var synced = ProgressionCoreSyncedSettings.Instance;
                if (MP.IsInMultiplayer && synced != null && synced.captured)
                {
                    percentField.SetValue(null, synced.percent);
                    allField.SetValue(null, synced.all);
                    promptJoinersField?.SetValue(null, synced.promptJoiners);
                }
            }
            return __exception;
        }

        private static void PostClearAllMapsAndWorld()
        {
            RestoreLocalSettings();
            PendingJoinerDialogs.Clear();
            ProgressionCoreSyncedSettings.Instance = null;
        }

        private static bool PreSpawnJoiner(Thing __0, IntVec3 __1, Map __2, WipeMode __3, ref Thing __result)
        {
            if (!MP.IsInMultiplayer) return true;
            var pawn = __0 as Pawn;
            bool prompt = LocalPromptJoiners;
            if (!prompt || pawn == null)
            {
                __result = GenSpawn.Spawn(__0, __1, __2, __3);
                return false;
            }
            fSuppressJoinerLetter?.SetValue(null, true);
            var synced = ProgressionCoreSyncedSettings.Instance;
            if (synced == null)
            {
                __result = GenSpawn.Spawn(__0, __1, __2, __3);
                return false;
            }
            var entry = new PendingGatheringJoiner { pawn = pawn, loc = __1, map = __2, wipeMode = (int)__3 };
            synced.pendingJoiners.Add(entry);
            OpenJoinerDialogIfOwner(entry);
            __result = __0;
            return false;
        }

        internal static void OpenJoinerDialogIfOwner(PendingGatheringJoiner entry)
        {
            if (entry?.pawn == null) return;
            var pawn = entry.pawn;
            int pid = pawn.thingIDNumber;
            if (PendingJoinerDialogs.ContainsKey(pid)) return;
            bool showHere = entry.map?.ParentFaction == null || entry.map.ParentFaction == MP.RealPlayerFaction;
            if (!showHere) return;
            var dlg = new Dialog_MessageBox(
                "GatheringJoinerPromptText".Translate(pawn.Named("PAWN")),
                "AcceptButton".Translate(), () => SyncAcceptJoiner(pid, entry.loc, entry.map, entry.wipeMode),
                "RejectLetter".Translate(), () => SyncRejectJoiner(pid),
                "GatheringJoinerPromptTitle".Translate())
            {
                buttonCText = "GatheringJoinerPromptViewInfo".Translate(),
                buttonCAction = () => Find.WindowStack.Add(new Dialog_InfoCard(pawn)),
                buttonCClose = false
            };
            PendingJoinerDialogs[pid] = dlg;
            Find.WindowStack.Add(dlg);
        }

        private static void ClosePendingJoinerDialog(int pawnId)
        {
            if (PendingJoinerDialogs.TryGetValue(pawnId, out var dlg))
            {
                PendingJoinerDialogs.Remove(pawnId);
                if (dlg != null) Find.WindowStack?.TryRemove(dlg, doCloseSound: false);
            }
        }

        private static PendingGatheringJoiner TakePendingJoiner(int pawnId)
        {
            var synced = ProgressionCoreSyncedSettings.Instance;
            if (synced?.pendingJoiners == null) return null;
            for (int i = 0; i < synced.pendingJoiners.Count; i++)
            {
                var e = synced.pendingJoiners[i];
                if (e?.pawn != null && e.pawn.thingIDNumber == pawnId)
                {
                    synced.pendingJoiners.RemoveAt(i);
                    return e;
                }
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncAcceptJoiner(int pawnId, IntVec3 loc, Map map, int wipeMode)
        {
            ClosePendingJoinerDialog(pawnId);
            var entry = TakePendingJoiner(pawnId);
            var pawn = entry?.pawn;
            if (pawn == null || pawn.Discarded || pawn.Spawned) return;
            mJoinerAccept.Invoke(null, new object[] { pawn, loc, map, (WipeMode)wipeMode });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRejectJoiner(int pawnId)
        {
            ClosePendingJoinerDialog(pawnId);
            var entry = TakePendingJoiner(pawnId);
            var pawn = entry?.pawn;
            if (pawn == null || pawn.Discarded || pawn.Spawned) return;
            mJoinerReject.Invoke(null, new object[] { pawn });
        }

        private static bool PreClassicalPerkToggle(Def __0, bool __1)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (__0 != null && !string.IsNullOrEmpty(__0.defName))
                SyncToggleClassicalPerk(__0.defName, __1);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncToggleClassicalPerk(string perkDefName, bool currentlyActive)
        {
            if (string.IsNullOrEmpty(perkDefName) || perkDefType == null || mClassicalPerkToggle == null) return;
            var perk = GenDefDatabase.GetDef(perkDefType, perkDefName, errorOnFail: false);
            if (perk != null)
                mClassicalPerkToggle.Invoke(null, new object[] { perk, currentlyActive });
        }

        private static bool IsSpectatorContext()
        {
            var f = Faction.OfPlayerSilentFail;
            return f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f, TribalsEraStore.Spectator());
        }

        private static bool PreFinishPatchPrefix(out bool __0)
        {
            __0 = false;
            if (MP.IsInMultiplayer && IsSpectatorContext())
                return false;
            return true;
        }

        private static bool PreFinishPatchPostfix()
        {
            if (MP.IsInMultiplayer && IsSpectatorContext())
                return false;
            return true;
        }

        private static bool PreRegisterCultureLetter(ResearchProjectDef researchProjectDef)
        {
            if (!MP.IsInMultiplayer) return true;
            if (IsSpectatorContext()) return false;

            var cultureDef = vfetCultureDefField?.GetValue(null) as ResearchProjectDef;
            if (cultureDef == null || researchProjectDef != cultureDef) return false;

            var synced = ProgressionCoreSyncedSettings.Instance;
            var activeFaction = Faction.OfPlayerSilentFail;
            if (synced == null || activeFaction == null) return false;
            if (synced.cultureLetterSentFactions.Contains(activeFaction.loadID)) return false;

            var republics = Find.FactionManager.GetFactions(allowHidden: false, allowDefeated: false, allowNonHumanlike: true, minTechLevel: TechLevel.Undefined, allowTemporary: false)
                .Where(x => x?.def != null && (x.def.defName == "VFEC_EasternRepublic" || x.def.defName == "VFEC_CentralRepublic" || x.def.defName == "VFEC_WesternRepublic"))
                .OrderBy(x => x.loadID)
                .ToList();

            if (republics.Count == 0) return false;

            synced.cultureLetterSentFactions.Add(activeFaction.loadID);
            int delayTicks = Current.ProgramState == ProgramState.Playing ? 60000 : 360000;
            string formatted = FormatFactionList(republics);
            Find.LetterStack.ReceiveLetter(
                "CultureLetterTitle".Translate(),
                "CultureLetterTitleDesc".Translate(formatted).Resolve(),
                LetterDefOf.NeutralEvent,
                null,
                delayTicks,
                true);
            return false;
        }

        private static string FormatFactionList(List<Faction> factions)
        {
            if (factions == null || factions.Count == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < factions.Count; i++)
            {
                sb.AppendTagged(factions[i].NameColored);
                if (i < factions.Count - 2) sb.Append(", ");
                else if (i == factions.Count - 2) sb.Append(" and ");
            }
            return sb.ToString();
        }

        // Prefix of both sim methods. MP off or no component: nothing changes (single player reads the local statics as before).
        internal static void UseSyncedPrefix(out (float percent, bool all)? __state)
        {
            __state = null;
            if (!Active || !MP.IsInMultiplayer)
                return;
            var synced = ProgressionCoreSyncedSettings.Instance;
            if (synced == null || !synced.captured)
                return;
            __state = (LocalPercent, LocalAll);
            percentField.SetValue(null, synced.percent);
            allField.SetValue(null, synced.all);
        }

        internal static void RestorePostfix((float percent, bool all)? __state)
        {
            if (__state == null)
                return;
            percentField.SetValue(null, __state.Value.percent);
            allField.SetValue(null, __state.Value.all);
        }

        // Any player closing the Progression: Core settings window pushes the values (last writer wins).
        internal static void WriteSettingsPostfix(Mod __instance)
        {
            try
            {
                if (!Active || Current.Game == null || __instance == null || __instance.GetType() != modType)
                    return;
                var synced = ProgressionCoreSyncedSettings.Instance;
                float pct = (MP.IsInMultiplayer && localBackupCaptured) ? localPercentBackup : LocalPercent;
                bool all = (MP.IsInMultiplayer && localBackupCaptured) ? localAllBackup : LocalAll;
                bool pj = (MP.IsInMultiplayer && localBackupCaptured) ? localPromptJoinersBackup : LocalPromptJoiners;

                if (!MP.IsInMultiplayer)
                {
                    synced?.StoreValues(pct, all, pj);
                    return;
                }
                if (!MP.InInterface || synced == null)
                    return;
                if (synced.captured && synced.percent == pct && synced.all == all && synced.promptJoiners == pj)
                    return;
                SyncedSet(pct, all, pj);
            }
            catch (Exception e)
            {
                Log.Error(LogPrefix + "row 522: settings window hook failed: " + e);
            }
        }

        // Runs on every PC from the same arguments.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncedSet(float percent, bool all, bool promptJoiners)
        {
            var synced = ProgressionCoreSyncedSettings.Instance;
            if (synced == null)
                return;
            synced.StoreValues(percent, all, promptJoiners);
            if (MP.IsInMultiplayer)
                ApplySessionSettingsGlobally(percent, all, promptJoiners);
            Messages.Message(LogPrefix + "settings changed by a player: " + GenText.ToStringPercent(percent) + " research needed, all gathering points to the selected project: " + all,
                MessageTypeDefOf.NeutralEvent, false);
        }
    }

    public class PendingGatheringJoiner : IExposable
    {
        public Pawn pawn;
        public IntVec3 loc;
        public Map map;
        public int wipeMode;

        public void ExposeData()
        {
            Scribe_Deep.Look(ref pawn, "pawn");
            Scribe_Values.Look(ref loc, "loc");
            Scribe_References.Look(ref map, "map");
            Scribe_Values.Look(ref wipeMode, "wipeMode", 0);
        }
    }

    /// <summary>The 3 Progression: Core values + per-faction Culture letter tracker + pending joiners saved with the game (row 522 + PC-1 + #4). Inert unless active.</summary>
    public class ProgressionCoreSyncedSettings : GameComponent
    {
        public static ProgressionCoreSyncedSettings Instance;
        // The mod's own defaults (ProgressionCoreSettings field initializers).
        public float percent = 1f;
        public bool all = true;
        public bool promptJoiners = true;
        public bool captured;
        public HashSet<int> cultureLetterSentFactions = new HashSet<int>();
        public List<PendingGatheringJoiner> pendingJoiners = new List<PendingGatheringJoiner>();

        public ProgressionCoreSyncedSettings(Game game) { }

        public void StoreValues(float pct, bool allPts, bool promptJ)
        {
            percent = pct;
            all = allPts;
            promptJoiners = promptJ;
            captured = true;
        }

        public void CaptureLocal()
        {
            StoreValues(ProgressionCore.LocalPercent, ProgressionCore.LocalAll, ProgressionCore.LocalPromptJoiners);
        }

        private void InitSession()
        {
            Instance = this;
            if (!ProgressionCore.Active)
                return;
            if (!MP.IsInMultiplayer)
            {
                CaptureLocal();
                return;
            }
            if (!captured && MP.IsHosting)
                CaptureLocal();
            else if (!captured)
            {
                captured = true;
                Log.Message("[MPCompat - Progression Core] row 522: no saved values in this multiplayer save, using the mod defaults on every PC. A player can push theirs by closing the settings window.");
            }
            if (captured)
                ProgressionCore.ApplySessionSettingsGlobally(percent, all, promptJoiners);
            if (pendingJoiners != null)
            {
                for (int i = 0; i < pendingJoiners.Count; i++)
                    ProgressionCore.OpenJoinerDialogIfOwner(pendingJoiners[i]);
            }
        }

        public override void StartedNewGame() { base.StartedNewGame(); InitSession(); }
        public override void LoadedGame() { base.LoadedGame(); InitSession(); }
        public override void FinalizeInit() { base.FinalizeInit(); InitSession(); }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!ProgressionCore.Active)
                return;
            Scribe_Values.Look(ref captured, "captured", false, true);
            Scribe_Values.Look(ref percent, "percent", 1f, true);
            Scribe_Values.Look(ref all, "all", true, true);
            Scribe_Values.Look(ref promptJoiners, "promptJoiners", true, true);
            Scribe_Collections.Look(ref cultureLetterSentFactions, "pcCultureLetterSentFactions", LookMode.Value);
            Scribe_Collections.Look(ref pendingJoiners, "pcPendingJoiners", LookMode.Deep);
            cultureLetterSentFactions ??= new HashSet<int>();
            pendingJoiners ??= new List<PendingGatheringJoiner>();
        }
    }
}
