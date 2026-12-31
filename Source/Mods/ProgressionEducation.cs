using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Progression: Education by Ferny</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3590863552"/>
    /// <remarks>
    /// FIXES row 532 (27 Nov 2026). Three reads of Faction.OfPlayer decide things about a player's learning board and classroom, and in
    /// multifaction OfPlayer is the spectator faction in the world tick (and the local faction on a PC in the interface):
    /// 1. EducationManager.TryInitiateClassForStudyGroup (called from the WorldComponentTick, spectator 69) makes the class lord with
    ///    LordMaker.MakeNewLord(Faction.OfPlayer, ...). Fix, multifaction only: the faction is PlayerFactionForTick.ForMap(classroom map).
    /// 2. Thing_SetFaction_Patch.Postfix compares the new faction with OfPlayer twice: when it differs from OfPlayer (another player faction
    ///    claims or owns the board) the else branch removes the classroom. Fix: a player faction newFaction counts as the player (helper below).
    /// 3. CompLearningBoard.InitializeClassroom returns when parent.Faction != OfPlayer, so a board of the other player faction gets no classroom.
    ///    Same helper. Single player and non-player factions read exactly as before (the helper returns OfPlayer then).
    /// </remarks>
    [MpCompatFor("ferny.progressioneducation")]
    public class ProgressionEducationCompat
    {
        private const string LogPrefix = "[MPCompat - Progression Education] ";
        private static readonly MethodInfo factionOrPlayerMethod = AccessTools.Method(typeof(ProgressionEducationCompat), nameof(PlayerFactionOr));

        public ProgressionEducationCompat(ModContentPack mod)
        {
            if (LabOff.Row(532))
                Log.Message(LogPrefix + "row 532 switched off by the lab, class lord and learning board checks stay on OfPlayer");
            else
                PatchRow532();

            if (LabOff.Row(533))
                Log.Message("[MPCompat - Progression: Education] row 533 switched off by the lab, the class dialogs stay local to the clicking PC");
            else
                PatchRow533();

            if (LabOff.Row(534))
                Log.Message(LogPrefix + "row 534 switched off by the lab, the research proficiency settings and dialog stay local to each PC");
            else
                PatchRow534();

            if (LabOff.Row(559))
                Log.Message(LogPrefix + "row 559 switched off by the lab, UI draw may apply proficiency traits locally");
            else
                PatchingUtilities.PatchCancelInInterface("ProgressionEducation.ProficiencyUtility:ApplyProficiencyTraitToPawn");

            PatchField1pFixes();
        }

        // ---- Row 534 (27 Nov 2026) ----
        // ResearchManager_FinishProject_Patch.Postfix reads EducationMod.settings.enableProficiencySystem and bestowProficiencyToAll (per-PC
        // mod settings, not synced), then either grants the trait to every player pawn (sim) or opens Dialog_BestowProficiency (forcePause) on
        // every PC; its button calls ProficiencyUtility.GrantProficiencyTrait and a letter locally (unsynced trait add).
        // Fix, multiplayer only: both settings live in a saved GameComponent and are synced when a settings window closes; the Postfix runs with
        // the synced values; the dialog opens only on PCs whose own faction is the finishing faction (Faction.OfPlayer in that call);
        // the button grant and letter go through one synced method that also closes the open dialogs everywhere.
        internal static FieldInfo enableField, bestowField, modSettingsField, dialogExtensionField;
        internal static System.Type modType, dialogType;
        internal static MethodInfo grantMethod;
        internal static volatile bool SettingsActive;
        internal static bool inDialogDraw;
        internal static string dialogTitle, dialogDesc;

        private static void PatchRow534()
        {
            modType = AccessTools.TypeByName("ProgressionEducation.EducationMod");
            var settingsType = AccessTools.TypeByName("ProgressionEducation.EducationSettings");
            dialogType = AccessTools.TypeByName("ProgressionEducation.Dialog_BestowProficiency");
            modSettingsField = modType == null ? null : AccessTools.Field(modType, "settings");
            enableField = settingsType == null ? null : AccessTools.Field(settingsType, "enableProficiencySystem");
            bestowField = settingsType == null ? null : AccessTools.Field(settingsType, "bestowProficiencyToAll");
            dialogExtensionField = dialogType == null ? null : AccessTools.Field(dialogType, "extension");
            var postfix = AccessTools.Method("ProgressionEducation.ResearchManager_FinishProject_Patch:Postfix");
            grantMethod = AccessTools.Method("ProgressionEducation.ProficiencyUtility:GrantProficiencyTrait");
            var draw = dialogType == null ? null : AccessTools.Method(dialogType, "DoWindowContents");
            var letters = AccessTools.GetDeclaredMethods(typeof(LetterStack)).Where(m => m.Name == nameof(LetterStack.ReceiveLetter)).Where(m =>
            {
                var p = m.GetParameters();
                return p.Length >= 3 && p[0].ParameterType == typeof(TaggedString) && p[1].ParameterType == typeof(TaggedString) && p[2].ParameterType == typeof(LetterDef);
            }).ToList();
            if (modType == null || modSettingsField == null || enableField == null || bestowField == null || enableField.FieldType != typeof(bool)
                || bestowField.FieldType != typeof(bool) || dialogExtensionField == null || postfix == null || grantMethod == null || draw == null || letters.Count == 0)
            {
                Log.Error(LogPrefix + "row 534: members not found (mod " + (modType != null) + ", settings fields " + (enableField != null && bestowField != null)
                          + ", dialog " + (dialogType != null && dialogExtensionField != null) + ", FinishProject postfix " + (postfix != null) + ", GrantProficiencyTrait "
                          + (grantMethod != null) + ", DoWindowContents " + (draw != null) + ", ReceiveLetter overloads " + letters.Count + "), settings and dialog stay local");
                return;
            }
            MpCompat.harmony.Patch(postfix, prefix: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(FinishPrefix)),
                postfix: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(FinishRestore)));
            MpCompat.harmony.Patch(draw, prefix: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(DrawPrefix)),
                finalizer: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(DrawFinalizer)));
            MpCompat.harmony.Patch(grantMethod, prefix: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(GrantPrefix)));
            foreach (var m in letters)
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(LetterPrefix)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings)),
                postfix: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(WriteSettingsPostfix)));
            MP.RegisterSyncMethod(typeof(ProgressionEducationCompat), nameof(SyncedSet));
            MP.RegisterSyncMethod(typeof(ProgressionEducationCompat), nameof(SyncedGrant));
            SettingsActive = true;
            Log.Message(LogPrefix + "row 534: enableProficiencySystem and bestowProficiencyToAll are saved with the game and synced, the trait dialog opens for the finishing faction's PC and its choice is synced");
        }

        private static object LocalSettings => modSettingsField.GetValue(null);
        internal static bool LocalEnable => (bool)enableField.GetValue(LocalSettings);
        internal static bool LocalBestow => (bool)bestowField.GetValue(LocalSettings);

        // Prefix of the mod's FinishProject postfix. Not multiplayer or no component: nothing changes.
        internal static bool FinishPrefix(out (bool enable, bool bestow)? __state)
        {
            __state = null;
            if (!SettingsActive || !MP.IsInMultiplayer)
                return true;
            var synced = ProgressionEducationSyncedSettings.Instance;
            if (synced == null || !synced.captured)
                return true;
            // The dialog branch (bestow to all is off, past the start of the game) belongs to the PC of the finishing faction only; the
            // trait grant loop (the other branch) is simulation and runs everywhere.
            var s = LocalSettings;
            if (synced.enable && !synced.bestow && Find.TickManager.TicksGame >= 60 && Faction.OfPlayer != MP.RealPlayerFaction)
                return false;
            __state = (LocalEnable, LocalBestow);
            enableField.SetValue(s, synced.enable);
            bestowField.SetValue(s, synced.bestow);
            return true;
        }

        internal static void FinishRestore((bool enable, bool bestow)? __state)
        {
            if (__state == null)
                return;
            var s = LocalSettings;
            enableField.SetValue(s, __state.Value.enable);
            bestowField.SetValue(s, __state.Value.bestow);
        }

        internal static void DrawPrefix(Window __instance)
        {
            inDialogDraw = true;
            var ext = dialogExtensionField.GetValue(__instance);
            dialogTitle = ext == null ? "" : (string)AccessTools.Field(ext.GetType(), "title").GetValue(ext);
            dialogDesc = ext == null ? "" : (string)AccessTools.Field(ext.GetType(), "desc").GetValue(ext);
        }

        internal static void DrawFinalizer() => inDialogDraw = false;

        private static bool InDialogClick => inDialogDraw && MP.IsInMultiplayer && !MP.IsExecutingSyncCommand;

        // The dialog button: the trait add becomes the synced call (which also sends the letter).
        internal static bool GrantPrefix(Pawn pawn, TraitDef traitToAdd)
        {
            if (!InDialogClick)
                return true;
            SyncedGrant(pawn, traitToAdd, dialogTitle, dialogDesc);
            return false;
        }

        // The dialog button's own letter would be local to that PC; SyncedGrant sends it on every PC.
        internal static bool LetterPrefix() => !InDialogClick;

        // Runs on every PC from the same arguments.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedGrant(Pawn pawn, TraitDef trait, string title, string desc)
        {
            if (pawn != null && trait != null)
                grantMethod.Invoke(null, new object[] { pawn, trait, false });
            Find.LetterStack.ReceiveLetter(title ?? "", desc ?? "", LetterDefOf.PositiveEvent);
            foreach (var w in Find.WindowStack.Windows.Where(w => w.GetType() == dialogType).ToList())
                w.Close();
        }

        internal static void WriteSettingsPostfix(Mod __instance)
        {
            try
            {
                if (!SettingsActive || Current.Game == null || __instance == null || __instance.GetType() != modType)
                    return;
                var synced = ProgressionEducationSyncedSettings.Instance;
                if (!MP.IsInMultiplayer)
                {
                    synced?.CaptureLocal();
                    return;
                }
                if (!MP.InInterface || synced == null)
                    return;
                if (synced.captured && synced.enable == LocalEnable && synced.bestow == LocalBestow)
                    return;
                SyncedSet(LocalEnable, LocalBestow);
            }
            catch (System.Exception e)
            {
                Log.Error(LogPrefix + "row 534: settings window hook failed: " + e);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedSet(bool enable, bool bestow)
        {
            var synced = ProgressionEducationSyncedSettings.Instance;
            if (synced == null)
                return;
            synced.enable = enable;
            synced.bestow = bestow;
            synced.captured = true;
            Messages.Message(LogPrefix + "settings changed by a player: proficiency system " + enable + ", research proficiency to all pawns " + bestow,
                MessageTypeDefOf.NeutralEvent, false);
        }

        // ---- Row 533 (27 Nov 2026) ----
        // Class UI writes. The classroom rename dialog opens from CompLearningBoard.InitializeClassroom (reached from the SetFaction postfix in the
        // simulation) on every PC; the dialogs write Classroom / StudyGroup / EducationManager state and pawn timetables on the clicking PC only.
        // Fix, multiplayer only: the rename dialog opens only on the PC of the board owner's faction; each write below goes through one synced call
        // with plain arguments (ids, strings, ints, pawns) so every PC applies the same write: rename, classroom settings, colour, class create,
        // class edit, class delete, class suspend. In single player nothing changes.
        internal static Type classroomType, studyGroupType, managerType, renameDialogType;
        internal static FieldInfo classroomIdField, classroomColorField, sgIdField, sgTeacherField, sgStudentsField, sgNameField, sgStartField, sgEndField, sgClassroomField, sgGoalField, sgSuspendedField, sgSubjectField;
        internal static FieldInfo skillFocusField, trackField, tierField, settingsClassroomField, editRefField;
        internal static Type therapyLogicType;
        internal static FieldInfo therapyFocusField, therapyMemoryField, therapySkillField, therapyTraitField, therapyDesireField;
        internal static FieldInfo classroomBoardField, renameCreateLetterField, createStudyGroupField;
        internal static MethodInfo mgrInstance, mgrClassrooms, mgrStudyGroups, mgrAdd, mgrRemove, mgrNotify, mgrApply, genDef, sgRemoveStudent, sgCancel, sgSuspend, clearSchedule, mgrNextId;
        internal static bool inInit, inCreate, inEdit, UiActive;
        [ThreadStatic] internal static bool pendingRenameCreateLetter;
        internal static Faction initOwner;
        internal static Dictionary<FieldInfo, object> editSnapshot;

        internal static bool UiWrite => MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand;

        private static void PatchRow533()
        {
            classroomType = AccessTools.TypeByName("ProgressionEducation.Classroom");
            studyGroupType = AccessTools.TypeByName("ProgressionEducation.StudyGroup");
            managerType = AccessTools.TypeByName("ProgressionEducation.EducationManager");
            renameDialogType = AccessTools.TypeByName("ProgressionEducation.Dialog_RenameClassroom");
            var settingsDialog = AccessTools.TypeByName("ProgressionEducation.Dialog_ClassroomSettings");
            var createDialog = AccessTools.TypeByName("ProgressionEducation.Dialog_CreateClass");
            var editDialog = AccessTools.TypeByName("ProgressionEducation.Dialog_EditClass");
            var mainTab = AccessTools.TypeByName("ProgressionEducation.MainTabWindow_Education");
            var timeUtil = AccessTools.TypeByName("ProgressionEducation.TimeAssignmentUtility");
            var board = AccessTools.TypeByName("ProgressionEducation.CompLearningBoard");
            var skillLogic = AccessTools.TypeByName("ProgressionEducation.SkillClassLogic");
            var profLogic = AccessTools.TypeByName("ProgressionEducation.ProficiencyClassLogic");
            // Vlad List 2 Row 104: optional ProgressionTherapy.TherapyClassLogic (5 fields)
            therapyLogicType = AccessTools.TypeByName("ProgressionTherapy.TherapyClassLogic");
            if (therapyLogicType != null)
            {
                therapyFocusField = AccessTools.Field(therapyLogicType, "focusType");
                therapyMemoryField = AccessTools.Field(therapyLogicType, "targetMemoryDef");
                therapySkillField = AccessTools.Field(therapyLogicType, "targetTraumaticSkill");
                therapyTraitField = AccessTools.Field(therapyLogicType, "targetTraumaticTrait");
                therapyDesireField = AccessTools.Field(therapyLogicType, "targetTraumaticDesireDefName");
            }
            if (classroomType == null || studyGroupType == null || managerType == null || renameDialogType == null || settingsDialog == null || createDialog == null
                || editDialog == null || mainTab == null || timeUtil == null || board == null || skillLogic == null || profLogic == null)
            {
                Log.Error(LogPrefix + "row 533: types not found, the class dialogs stay local");
                return;
            }
            classroomIdField = AccessTools.Field(classroomType, "id");
            classroomColorField = AccessTools.Field(classroomType, "color");
            classroomBoardField = AccessTools.Field(classroomType, "learningBoardThing");
            renameCreateLetterField = AccessTools.Field(renameDialogType, "createLetter");
            createStudyGroupField = AccessTools.Field(createDialog, "studyGroup");
            sgIdField = AccessTools.Field(studyGroupType, "id");
            sgTeacherField = AccessTools.Field(studyGroupType, "teacher");
            sgStudentsField = AccessTools.Field(studyGroupType, "students");
            sgNameField = AccessTools.Field(studyGroupType, "className");
            sgStartField = AccessTools.Field(studyGroupType, "startHour");
            sgEndField = AccessTools.Field(studyGroupType, "endHour");
            sgClassroomField = AccessTools.Field(studyGroupType, "classroom");
            sgGoalField = AccessTools.Field(studyGroupType, "semesterGoal");
            sgSuspendedField = AccessTools.Field(studyGroupType, "suspended");
            sgSubjectField = AccessTools.Field(studyGroupType, "subjectLogic");
            skillFocusField = AccessTools.Field(skillLogic, "skillFocus");
            trackField = AccessTools.Field(profLogic, "proficiencyTrack");
            tierField = AccessTools.Field(profLogic, "targetTier");
            settingsClassroomField = AccessTools.Field(settingsDialog, "classroom");
            editRefField = AccessTools.Field(editDialog, "referenceStudyGroup");
            mgrInstance = AccessTools.PropertyGetter(managerType, "Instance");
            mgrClassrooms = AccessTools.PropertyGetter(managerType, "Classrooms");
            mgrStudyGroups = AccessTools.PropertyGetter(managerType, "StudyGroups");
            mgrAdd = AccessTools.Method(managerType, "AddStudyGroup");
            mgrRemove = AccessTools.Method(managerType, "RemoveStudyGroup");
            mgrNotify = AccessTools.Method(managerType, "Notify_ClassInvalidated");
            mgrApply = AccessTools.Method(managerType, "ApplyScheduleToPawns");
            mgrNextId = AccessTools.Method(managerType, "GetNextStudyGroupId");
            genDef = AccessTools.Method(timeUtil, "GenerateTimeAssignmentDef");
            clearSchedule = AccessTools.Method(timeUtil, "ClearScheduleFromPawns");
            sgRemoveStudent = AccessTools.Method(studyGroupType, "RemoveStudent");
            sgCancel = AccessTools.Method(studyGroupType, "CancelClass");
            sgSuspend = AccessTools.Method(studyGroupType, "Suspend");
            var renameSetter = AccessTools.PropertySetter(classroomType, "RenamableLabel");
            var startCreate = AccessTools.Method(createDialog, "StartClassCreation");
            var startEdit = AccessTools.Method(editDialog, "StartClassEditing");
            var settingsDraw = AccessTools.Method(settingsDialog, "DoWindowContents");
            var initClass = AccessTools.Method(board, "InitializeClassroom");
            var windowAdd = AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
            var missing = new List<string>();
            if (classroomIdField == null || classroomColorField == null) missing.Add("Classroom fields");
            if (sgIdField == null || sgTeacherField == null || sgStudentsField == null || sgNameField == null || sgStartField == null || sgEndField == null
                || sgClassroomField == null || sgGoalField == null || sgSuspendedField == null || sgSubjectField == null) missing.Add("StudyGroup fields");
            if (skillFocusField == null || trackField == null || tierField == null) missing.Add("subject fields");
            if (settingsClassroomField == null || editRefField == null) missing.Add("dialog fields");
            if (mgrInstance == null || mgrClassrooms == null || mgrStudyGroups == null || mgrAdd == null || mgrRemove == null || mgrNotify == null || mgrApply == null || mgrNextId == null) missing.Add("manager members");
            if (genDef == null || clearSchedule == null || sgRemoveStudent == null || sgCancel == null || sgSuspend == null) missing.Add("schedule methods");
            if (renameSetter == null || startCreate == null || startEdit == null || settingsDraw == null || initClass == null || windowAdd == null) missing.Add("dialog methods");
            if (missing.Count > 0)
            {
                Log.Error(LogPrefix + "row 533: members not found (" + string.Join(", ", missing) + "), the class dialogs stay local");
                return;
            }
            var t = typeof(ProgressionEducationCompat);
            MpCompat.harmony.Patch(initClass, prefix: new HarmonyMethod(t, nameof(InitPrefix)), finalizer: new HarmonyMethod(t, nameof(InitFinalizer)));
            MpCompat.harmony.Patch(windowAdd, prefix: new HarmonyMethod(t, nameof(WindowAddPrefix)));
            MpCompat.harmony.Patch(renameSetter, prefix: new HarmonyMethod(t, nameof(RenamePrefix)));
            var renameDoWin = AccessTools.DeclaredMethod(renameDialogType, "DoWindowContents");
            if (renameDoWin != null)
                MpCompat.harmony.Patch(renameDoWin, prefix: new HarmonyMethod(t, nameof(RenameDoWindowPrefix)), finalizer: new HarmonyMethod(t, nameof(RenameDoWindowFinalizer)));
            var renameOnRenamed = AccessTools.DeclaredMethod(renameDialogType, "OnRenamed");
            if (renameOnRenamed != null)
                MpCompat.harmony.Patch(renameOnRenamed, prefix: new HarmonyMethod(t, nameof(RenameOnRenamedPrefix)));
            var createCtor = AccessTools.DeclaredConstructor(createDialog, new[] { typeof(Map) });
            if (createCtor != null && createStudyGroupField != null && classroomBoardField != null)
                MpCompat.harmony.Patch(createCtor, postfix: new HarmonyMethod(t, nameof(CreateDialogCtorPostfix)));
            MpCompat.harmony.Patch(settingsDraw, prefix: new HarmonyMethod(t, nameof(SettingsPrefix)), postfix: new HarmonyMethod(t, nameof(SettingsPostfix)));
            MpCompat.harmony.Patch(startCreate, prefix: new HarmonyMethod(t, nameof(CreateStartPrefix)), finalizer: new HarmonyMethod(t, nameof(CreateEndFinalizer)));
            MpCompat.harmony.Patch(startEdit, prefix: new HarmonyMethod(t, nameof(EditStartPrefix)), finalizer: new HarmonyMethod(t, nameof(EditEndFinalizer)));
            MpCompat.harmony.Patch(mgrNextId, prefix: new HarmonyMethod(t, nameof(NextIdPrefix)));
            MpCompat.harmony.Patch(mgrAdd, prefix: new HarmonyMethod(t, nameof(AddGroupPrefix)));
            foreach (var m in new[] { genDef, mgrApply, clearSchedule, sgRemoveStudent, sgCancel })
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(t, nameof(SkipWhileDialogPrefix)));
            MpCompat.harmony.Patch(sgSuspend, prefix: new HarmonyMethod(t, nameof(SuspendPrefix)));
            MpCompat.harmony.Patch(mgrNotify, prefix: new HarmonyMethod(t, nameof(NotifyPrefix)));
            MpCompat.harmony.Patch(mgrRemove, prefix: new HarmonyMethod(t, nameof(RemoveGroupPrefix)));
            var colorWrites = 0;
            var tabTypes = new List<Type> { mainTab };
            tabTypes.AddRange(mainTab.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
            foreach (var type in tabTypes)
                foreach (var m in AccessTools.GetDeclaredMethods(type))
                {
                    if (m.IsAbstract || !PatchProcessor.GetOriginalInstructions(m).Any(ci => ci.opcode == OpCodes.Stfld && ci.operand as FieldInfo == classroomColorField))
                        continue;
                    MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(t, nameof(ColorTranspiler)));
                    colorWrites++;
                }
            MP.RegisterSyncMethod(t, nameof(SyncedRename));
            MP.RegisterSyncMethod(t, nameof(SyncedClassroomSettings));
            MP.RegisterSyncMethod(t, nameof(SyncedColor));
            MP.RegisterSyncMethod(t, nameof(SyncedCreate));
            MP.RegisterSyncMethod(t, nameof(SyncedEdit));
            MP.RegisterSyncMethod(t, nameof(SyncedRemoveGroup));
            MP.RegisterSyncMethod(t, nameof(SyncedSuspend));
            UiActive = true;
            Log.Message("[MPCompat - Progression: Education] row 533: the rename dialog opens on the board owner's PC only; rename, classroom settings, colour (" + colorWrites
                        + " write sites), class create, edit, delete and suspend are synced calls");
        }

        private static object Mgr => mgrInstance.Invoke(null, null);
        private static object FindClassroom(int id)
        {
            foreach (var c in (IEnumerable)mgrClassrooms.Invoke(Mgr, null))
                if ((int)classroomIdField.GetValue(c) == id) return c;
            return null;
        }
        private static object FindGroup(int id)
        {
            foreach (var g in (IEnumerable)mgrStudyGroups.Invoke(Mgr, null))
                if ((int)sgIdField.GetValue(g) == id) return g;
            return null;
        }
        private static int ClassroomId(object c) => c == null ? -1 : (int)classroomIdField.GetValue(c);

        // The rename dialog: only while InitializeClassroom runs, only on the owner faction's PC.
        internal static void InitPrefix(ThingComp __instance)
        {
            inInit = true;
            initOwner = __instance.parent?.Faction;
        }
        internal static void InitFinalizer() { inInit = false; initOwner = null; }
        internal static bool WindowAddPrefix(Window window)
        {
            if (!inInit || !UiActive || !MP.IsInMultiplayer || window == null || window.GetType() != renameDialogType)
                return true;
            return initOwner != null && initOwner == MP.RealPlayerFaction;
        }

        internal static void RenameDoWindowPrefix(Window __instance)
        {
            pendingRenameCreateLetter = MP.IsInMultiplayer && renameCreateLetterField != null && (bool)renameCreateLetterField.GetValue(__instance);
        }

        internal static void RenameDoWindowFinalizer() => pendingRenameCreateLetter = false;

        internal static bool RenameOnRenamedPrefix()
        {
            // Suppress local ReceiveLetter in MP UI; SyncedRename emits the letter deterministically on all peers.
            if (UiWrite) return false;
            return true;
        }

        internal static bool RenamePrefix(object __instance, string value)
        {
            if (!UiWrite) return true;
            SyncedRename(ClassroomId(__instance), value, pendingRenameCreateLetter);
            return false;
        }

        internal static void CreateDialogCtorPostfix(object __instance, Map map)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null || !UiActive) return;
            var sg = createStudyGroupField?.GetValue(__instance);
            if (sg == null) return;

            var realFaction = MP.RealPlayerFaction ?? Faction.OfPlayerSilentFail;
            object sameMapMatch = null;
            object sameFactionMatch = null;
            var classrooms = mgrClassrooms?.Invoke(Mgr, null) as IEnumerable;
            if (classrooms != null)
            {
                foreach (var c in classrooms)
                {
                    if (c == null) continue;
                    var board = classroomBoardField?.GetValue(c) as Thing;
                    if (board == null) continue;
                    bool factionOk = realFaction == null || board.Faction == realFaction;
                    if (!factionOk) continue;
                    if (sameFactionMatch == null) sameFactionMatch = c;
                    if (map != null && board.Map == map)
                    {
                        sameMapMatch = c;
                        break;
                    }
                }
            }
            sgClassroomField?.SetValue(sg, sameMapMatch ?? sameFactionMatch);
        }

        internal static void SettingsPrefix(Window __instance, out bool[] __state)
        {
            __state = null;
            if (!UiActive || !UiWrite) return;
            var c = settingsClassroomField.GetValue(__instance);
            __state = new[] { (bool)AccessTools.Field(classroomType, "restrictReservationsDuringClass").GetValue(c), (bool)AccessTools.Field(classroomType, "interruptJobs").GetValue(c), (bool)AccessTools.Field(classroomType, "addKids").GetValue(c) };
        }
        internal static void SettingsPostfix(Window __instance, bool[] __state)
        {
            if (__state == null) return;
            var c = settingsClassroomField.GetValue(__instance);
            var f = new[] { AccessTools.Field(classroomType, "restrictReservationsDuringClass"), AccessTools.Field(classroomType, "interruptJobs"), AccessTools.Field(classroomType, "addKids") };
            var now = f.Select(x => (bool)x.GetValue(c)).ToArray();
            if (now.SequenceEqual(__state)) return;
            for (var i = 0; i < 3; i++) f[i].SetValue(c, __state[i]);
            SyncedClassroomSettings(ClassroomId(c), now[0], now[1], now[2]);
        }

        // Colour picker lambdas: `classroom.color = c` becomes SetColor(classroom, c).
        private static IEnumerable<CodeInstruction> ColorTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var setColor = AccessTools.Method(typeof(ProgressionEducationCompat), nameof(SetColor));
            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Stfld && ci.operand as FieldInfo == classroomColorField)
                {
                    var call = new CodeInstruction(OpCodes.Call, setColor);
                    call.labels.AddRange(ci.labels);
                    yield return call;
                }
                else yield return ci;
            }
        }
        public static void SetColor(object classroom, UnityEngine.Color color)
        {
            if (UiWrite) SyncedColor(ClassroomId(classroom), color.r, color.g, color.b, color.a);
            else classroomColorField.SetValue(classroom, color);
        }

        // Create: the draft group in the dialog takes no id from the shared counter on the clicking PC; the add + def + timetable writes run once, synced.
        internal static bool NextIdPrefix(ref int __result)
        {
            if (!UiActive || !UiWrite) return true;
            __result = -1;
            return false;
        }
        internal static void CreateStartPrefix() { inCreate = UiWrite; }
        internal static void CreateEndFinalizer() { inCreate = false; }
        internal static bool AddGroupPrefix(object studyGroup)
        {
            if (!inCreate || !UiWrite) return true;
            var g = studyGroup;
            var logic = sgSubjectField.GetValue(g);
            var students = ((IEnumerable)sgStudentsField.GetValue(g)).Cast<Pawn>().ToList();
            var packedDefs = FieldDefName(skillFocusField, logic) + "|" + FieldDefName(trackField, logic) + "|" + FieldDefName(tierField, logic);
            if (therapyLogicType != null && therapyLogicType.IsInstanceOfType(logic) && therapyFocusField != null)
            {
                int focusInt = Convert.ToInt32(therapyFocusField.GetValue(logic));
                string mem = (therapyMemoryField?.GetValue(logic) as Def)?.defName ?? "";
                string sk = (therapySkillField?.GetValue(logic) as Def)?.defName ?? "";
                string tr = (therapyTraitField?.GetValue(logic) as Def)?.defName ?? "";
                string des = (therapyDesireField?.GetValue(logic) as string) ?? "";
                packedDefs += "|" + focusInt + "|" + mem + "|" + sk + "|" + tr + "|" + des;
            }
            SyncedCreate((Pawn)sgTeacherField.GetValue(g), students, (string)sgNameField.GetValue(g), (int)sgGoalField.GetValue(g), (int)sgStartField.GetValue(g),
                (int)sgEndField.GetValue(g), ClassroomId(sgClassroomField.GetValue(g)), logic.GetType().FullName, packedDefs);
            return false;
        }
        private static string FieldDefName(FieldInfo f, object logic) =>
            f.DeclaringType.IsInstanceOfType(logic) ? ((f.GetValue(logic) as Def)?.defName ?? "") : "";

        // Edit: the original runs its checks; its global writes are skipped and the field writes it makes on the reference group are
        // captured and undone at the Notify_ClassInvalidated call, which then becomes the one synced edit.
        internal static void EditStartPrefix(Window __instance)
        {
            inEdit = UiWrite;
            editSnapshot = null;
            if (!inEdit) return;
            var g = editRefField.GetValue(__instance);
            editSnapshot = new Dictionary<FieldInfo, object>();
            foreach (var f in new[] { sgTeacherField, sgStudentsField, sgNameField, sgStartField, sgEndField, sgClassroomField, sgGoalField })
                editSnapshot[f] = f.GetValue(g);
        }
        internal static void EditEndFinalizer() { inEdit = false; editSnapshot = null; }
        internal static bool SkipWhileDialogPrefix() => !(UiWrite && (inCreate || inEdit));
        internal static bool SuspendPrefix(object __instance, bool suspend)
        {
            if (!UiWrite) return true;
            if (inCreate || inEdit) return false;
            SyncedSuspend((int)sgIdField.GetValue(__instance), suspend);
            return false;
        }
        internal static bool NotifyPrefix(object studyGroup)
        {
            if (!inEdit || !UiWrite || editSnapshot == null) return true;
            var g = studyGroup;
            var students = ((IEnumerable)sgStudentsField.GetValue(g)).Cast<Pawn>().ToList();
            var teacher = (Pawn)sgTeacherField.GetValue(g);
            var name = (string)sgNameField.GetValue(g);
            var start = (int)sgStartField.GetValue(g);
            var end = (int)sgEndField.GetValue(g);
            var goal = (int)sgGoalField.GetValue(g);
            var classroomId = ClassroomId(sgClassroomField.GetValue(g));
            var id = (int)sgIdField.GetValue(g);
            foreach (var kv in editSnapshot) kv.Key.SetValue(g, kv.Value);
            SyncedEdit(id, teacher, students, name, start, end, classroomId, goal);
            return false;
        }
        internal static bool RemoveGroupPrefix(object studyGroup)
        {
            if (!UiWrite || inCreate || inEdit) return true;
            SyncedRemoveGroup((int)sgIdField.GetValue(studyGroup));
            return false;
        }

        // ---- the synced calls, run on every PC from the same arguments ----
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedRename(int classroomId, string name, bool createLetter)
        {
            var c = FindClassroom(classroomId);
            if (c == null) return;
            AccessTools.Property(classroomType, "RenamableLabel").SetValue(c, name);
            if (createLetter)
            {
                Find.LetterStack.ReceiveLetter(
                    "PE_NewClassroomCreated".Translate(name),
                    "PE_NewClassroomCreatedDesc".Translate(),
                    LetterDefOf.NeutralEvent);
            }
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedClassroomSettings(int classroomId, bool restrictReservations, bool interruptJobs, bool addKids)
        {
            var c = FindClassroom(classroomId);
            if (c == null) return;
            AccessTools.Field(classroomType, "restrictReservationsDuringClass").SetValue(c, restrictReservations);
            AccessTools.Field(classroomType, "interruptJobs").SetValue(c, interruptJobs);
            AccessTools.Field(classroomType, "addKids").SetValue(c, addKids);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedColor(int classroomId, float r, float g, float b, float a)
        {
            var c = FindClassroom(classroomId);
            if (c != null) classroomColorField.SetValue(c, new UnityEngine.Color(r, g, b, a));
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedCreate(Pawn teacher, List<Pawn> students, string className, int semesterGoal, int startHour, int endHour, int classroomId,
            string subjectType, string defNames)
        {
            // Harmony's MethodInvoker.EmitFastInt cannot emit an argument index above 8 (Cecil Create(OpCode, byte) rejects Ldc_I4_S),
            // so a synced method may have at most 9 parameters (index 0..8): the 3 def names travel as one "skill|track|tier" string.
            var defParts = (defNames ?? "||").Split('|');
            string skillDef = defParts.Length > 0 ? defParts[0] : "", trackDef = defParts.Length > 1 ? defParts[1] : "", tierDef = defParts.Length > 2 ? defParts[2] : "";
            var logicType = AccessTools.TypeByName(subjectType);
            if (logicType == null)
            {
                Log.Error(LogPrefix + "row 533: unknown class subject type " + subjectType + ", class not created");
                return;
            }
            var g = Activator.CreateInstance(studyGroupType, teacher, new List<Pawn>(students), className, semesterGoal, startHour, endHour);
            sgClassroomField.SetValue(g, FindClassroom(classroomId));
            var logic = Activator.CreateInstance(logicType, g);
            if (skillDef != "") skillFocusField.SetValue(logic, DefDatabase<SkillDef>.GetNamedSilentFail(skillDef));
            if (trackDef != "") trackField.SetValue(logic, DefByName(trackField.FieldType, trackDef));
            if (tierDef != "") tierField.SetValue(logic, DefByName(tierField.FieldType, tierDef));
            if (defParts.Length >= 8 && therapyLogicType != null && therapyLogicType.IsInstanceOfType(logic))
            {
                if (therapyFocusField != null && int.TryParse(defParts[3], out int focusInt))
                    therapyFocusField.SetValue(logic, Enum.ToObject(therapyFocusField.FieldType, focusInt));
                if (therapyMemoryField != null && !string.IsNullOrEmpty(defParts[4]))
                    therapyMemoryField.SetValue(logic, DefDatabase<ThoughtDef>.GetNamedSilentFail(defParts[4]));
                if (therapySkillField != null && !string.IsNullOrEmpty(defParts[5]))
                    therapySkillField.SetValue(logic, DefDatabase<SkillDef>.GetNamedSilentFail(defParts[5]));
                if (therapyTraitField != null && !string.IsNullOrEmpty(defParts[6]))
                    therapyTraitField.SetValue(logic, DefDatabase<TraitDef>.GetNamedSilentFail(defParts[6]));
                if (therapyDesireField != null)
                    therapyDesireField.SetValue(logic, string.IsNullOrEmpty(defParts[7]) ? null : defParts[7]);
            }
            sgSubjectField.SetValue(g, logic);
            mgrAdd.Invoke(Mgr, new[] { g });
            genDef.Invoke(null, new[] { g });
            mgrApply.Invoke(null, new[] { g });
            if (students.Count < 1) sgSuspend.Invoke(g, new object[] { true });
        }
        private static object DefByName(Type defType, string name) =>
            typeof(DefDatabase<>).MakeGenericType(defType).GetMethod("GetNamedSilentFail", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { name });
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedEdit(int groupId, Pawn teacher, List<Pawn> students, string className, int startHour, int endHour, int classroomId, int semesterGoal)
        {
            var g = FindGroup(groupId);
            if (g == null) return;
            var oldStudents = ((IEnumerable)sgStudentsField.GetValue(g)).Cast<Pawn>().ToList();
            foreach (var p in oldStudents.Except(students).ToList()) sgRemoveStudent.Invoke(g, new object[] { p });
            sgCancel.Invoke(g, null);
            var all = ((IEnumerable)AccessTools.PropertyGetter(studyGroupType, "AllParticipants").Invoke(g, null)).Cast<Pawn>().ToList();
            clearSchedule.Invoke(null, new object[] { g, all });
            sgTeacherField.SetValue(g, teacher);
            sgStudentsField.SetValue(g, new List<Pawn>(students));
            sgNameField.SetValue(g, className);
            sgStartField.SetValue(g, startHour);
            sgEndField.SetValue(g, endHour);
            sgClassroomField.SetValue(g, FindClassroom(classroomId));
            sgGoalField.SetValue(g, semesterGoal);
            sgSuspend.Invoke(g, new object[] { (bool)sgSuspendedField.GetValue(g) || students.Count == 0 });
            mgrNotify.Invoke(Mgr, new[] { g });
            mgrApply.Invoke(null, new[] { g });
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedRemoveGroup(int groupId)
        {
            var g = FindGroup(groupId);
            if (g != null) mgrRemove.Invoke(Mgr, new[] { g });
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SyncedSuspend(int groupId, bool suspend)
        {
            var g = FindGroup(groupId);
            if (g != null) sgSuspend.Invoke(g, new object[] { suspend });
        }

        private static void PatchRow532()
        {
            var tryInitiate = AccessTools.Method("ProgressionEducation.EducationManager:TryInitiateClassForStudyGroup");
            var setFaction = AccessTools.Method("ProgressionEducation.Thing_SetFaction_Patch:Postfix");
            var initClass = AccessTools.Method("ProgressionEducation.CompLearningBoard:InitializeClassroom");
            if (tryInitiate == null || setFaction == null || initClass == null)
            {
                Log.Error(LogPrefix + "row 532: members not found (TryInitiateClassForStudyGroup " + (tryInitiate != null) + ", Thing_SetFaction_Patch.Postfix "
                          + (setFaction != null) + ", InitializeClassroom " + (initClass != null) + "), class lord and board checks stay on OfPlayer");
                return;
            }
            MpCompat.harmony.Patch(tryInitiate, transpiler: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(LordFactionTranspiler)));
            MpCompat.harmony.Patch(setFaction, transpiler: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(SetFactionTranspiler)));
            MpCompat.harmony.Patch(initClass, transpiler: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(InitClassroomTranspiler)));
            Log.Message(LogPrefix + "row 532: the class lord takes the classroom map's player faction, board claim checks accept any player faction");
        }

        // TryInitiateClassForStudyGroup: one OfPlayer read (MakeNewLord), the classroom map is the one Map local.
        private static IEnumerable<CodeInstruction> LordFactionTranspiler(IEnumerable<CodeInstruction> instr, MethodBase __originalMethod)
        {
            var local = PlayerFactionForTick.OnlyLocalOfType(__originalMethod, typeof(Map));
            if (local < 0)
            {
                Log.Error(LogPrefix + "row 532: TryInitiateClassForStudyGroup has no single Map local, the class lord stays on OfPlayer");
                return instr;
            }
            return PlayerFactionForTick.SwapOfPlayer(instr, () => new CodeInstruction(OpCodes.Ldloc, local), 1, "Education TryInitiateClassForStudyGroup");
        }

        // Thing_SetFaction_Patch.Postfix(Thing __instance, Faction newFaction): two OfPlayer reads, newFaction is argument 1.
        private static IEnumerable<CodeInstruction> SetFactionTranspiler(IEnumerable<CodeInstruction> instr) =>
            SwapWithFaction(instr, new[] { new CodeInstruction(OpCodes.Ldarg_1) }, 2, "Education Thing_SetFaction_Patch.Postfix");

        // CompLearningBoard.InitializeClassroom: one read, compared with parent.Faction.
        private static IEnumerable<CodeInstruction> InitClassroomTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var parentField = AccessTools.Field(typeof(ThingComp), nameof(ThingComp.parent));
            var factionGetter = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Faction));
            return SwapWithFaction(instr, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, parentField), new CodeInstruction(OpCodes.Callvirt, factionGetter)
            }, 1, "Education CompLearningBoard.InitializeClassroom");
        }

        // Each Faction.OfPlayer call becomes: <load the faction being compared> ; PlayerFactionOr(that faction).
        private static IEnumerable<CodeInstruction> SwapWithFaction(IEnumerable<CodeInstruction> instr, CodeInstruction[] loadFaction, int expected, string what)
        {
            var result = new List<CodeInstruction>();
            var count = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(PlayerFactionForTick.OfPlayerGetter))
                {
                    var first = true;
                    foreach (var l in loadFaction)
                    {
                        var copy = new CodeInstruction(l.opcode, l.operand);
                        if (first)
                        {
                            copy.labels.AddRange(ci.labels);
                            ci.labels.Clear();
                            first = false;
                        }
                        result.Add(copy);
                    }
                    result.Add(new CodeInstruction(OpCodes.Call, factionOrPlayerMethod));
                    count++;
                }
                else result.Add(ci);
            }
            if (count != expected)
                Log.Error(LogPrefix + "row 532: " + what + " has " + count + " Faction.OfPlayer reads, expected " + expected);
            return result;
        }

        /// <summary>The faction itself when it is a player faction (multiplayer only), otherwise Faction.OfPlayer, so "faction == OfPlayer" becomes "faction is a player faction".</summary>
        public static Faction PlayerFactionOr(Faction faction)
        {
            var player = Faction.OfPlayer;
            if (!MP.IsInMultiplayer) return player;
            return faction != null && faction.IsPlayer ? faction : player;
        }

        // ---- MPC-7 (FIELD1p): AttendClass ExposeData Rand.Range -> 90 + ProficiencyUtility per-faction era ----
        private static void PatchField1pFixes()
        {
            var h = MpCompat.harmony;
            var exposeTranspiler = new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(TranspileAttendClassExposeData));
            foreach (var typeName in new[] { "ProgressionEducation.JobDriver_AttendMeleeClass", "ProgressionEducation.JobDriver_AttendShootingClass" })
            {
                var m = AccessTools.DeclaredMethod(typeName + ":ExposeData");
                if (m != null)
                {
                    h.Patch(m, transpiler: exposeTranspiler);
                    Log.Message(LogPrefix + $"MPC-7: {typeName}.ExposeData Rand.Range(60,120) transpiled to constant 90 in MP");
                }
                else
                {
                    Log.Warning(LogPrefix + $"MPC-7: {typeName}.ExposeData not found");
                }
            }

            var applyProf = AccessTools.DeclaredMethod("ProgressionEducation.ProficiencyUtility:ApplyProficiencyTraitToPawn");
            if (applyProf != null)
            {
                h.Patch(applyProf, transpiler: new HarmonyMethod(typeof(ProgressionEducationCompat), nameof(TranspileApplyProficiencyEra)));
                Log.Message(LogPrefix + "MPC-7: ProficiencyUtility.ApplyProficiencyTraitToPawn wired to per-faction TribalsEraStore era in MP");
            }
            else
            {
                Log.Warning(LogPrefix + "MPC-7: ProficiencyUtility.ApplyProficiencyTraitToPawn not found");
            }
        }

        public static int DeterministicAttendTicksDefault(int min, int max)
            => MP.IsInMultiplayer ? 90 : Rand.Range(min, max);

        private static IEnumerable<CodeInstruction> TranspileAttendClassExposeData(IEnumerable<CodeInstruction> instructions)
        {
            var randRangeInt = AccessTools.Method(typeof(Rand), nameof(Rand.Range), new[] { typeof(int), typeof(int) });
            var replacement = AccessTools.Method(typeof(ProgressionEducationCompat), nameof(DeterministicAttendTicksDefault));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (randRangeInt != null && ci.Calls(randRangeInt))
                {
                    var call = new CodeInstruction(OpCodes.Call, replacement);
                    call.labels.AddRange(ci.labels);
                    call.blocks.AddRange(ci.blocks);
                    replaced++;
                    yield return call;
                }
                else
                {
                    yield return ci;
                }
            }
            if (replaced == 0)
                Log.Warning(LogPrefix + "MPC-7: no Rand.Range(int, int) found in AttendClass.ExposeData");
        }

        public static TechLevel ResolvePawnEraTechLevel(FactionDef def, Pawn pawn)
        {
            if (MP.IsInMultiplayer && pawn?.Faction != null && pawn.Faction.IsPlayer && !TribalsEraStore.IsSpectator(pawn.Faction, null))
            {
                var era = TribalsEraStore.GetFactionEra(pawn.Faction);
                if (era.HasValue)
                    return era.Value;
            }
            return def.techLevel;
        }

        private static IEnumerable<CodeInstruction> TranspileApplyProficiencyEra(IEnumerable<CodeInstruction> instructions)
        {
            var techLevelField = AccessTools.Field(typeof(FactionDef), nameof(FactionDef.techLevel));
            var resolveMethod = AccessTools.Method(typeof(ProgressionEducationCompat), nameof(ResolvePawnEraTechLevel));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldfld && ci.operand as FieldInfo == techLevelField)
                {
                    var loadPawn = new CodeInstruction(OpCodes.Ldarg_0);
                    loadPawn.labels.AddRange(ci.labels);
                    loadPawn.blocks.AddRange(ci.blocks);
                    yield return loadPawn;
                    yield return new CodeInstruction(OpCodes.Call, resolveMethod);
                    replaced++;
                }
                else
                {
                    yield return ci;
                }
            }
            if (replaced == 0)
                Log.Warning(LogPrefix + "MPC-7: no FactionDef.techLevel read found in ApplyProficiencyTraitToPawn");
        }
    }

    /// <summary>The 2 Progression: Education values the FinishProject postfix uses in multiplayer, saved with the game (row 534). Inert unless active.</summary>
    public class ProgressionEducationSyncedSettings : GameComponent
    {
        public static ProgressionEducationSyncedSettings Instance;
        // The mod's own defaults (EducationSettings field initializers).
        public bool enable = true;
        public bool bestow;
        public bool captured;

        public ProgressionEducationSyncedSettings(Game game) { }

        public void CaptureLocal()
        {
            enable = ProgressionEducationCompat.LocalEnable;
            bestow = ProgressionEducationCompat.LocalBestow;
            captured = true;
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            Instance = this;
            if (!ProgressionEducationCompat.SettingsActive)
                return;
            if (!MP.IsInMultiplayer || (!captured && MP.IsHosting))
                CaptureLocal();
            else if (!captured)
            {
                captured = true;
                Log.Message("[MPCompat - Progression Education] row 534: no saved values in this multiplayer save, using the mod defaults on every PC. A player can push theirs by closing the settings window.");
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            if (!ProgressionEducationCompat.SettingsActive)
                return;
            Scribe_Values.Look(ref captured, "captured", false, true);
            Scribe_Values.Look(ref enable, "enable", true, true);
            Scribe_Values.Look(ref bestow, "bestow", false, true);
        }
    }
}
