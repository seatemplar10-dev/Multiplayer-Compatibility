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

namespace Multiplayer.Compat
{
    // =========================================================================
    // Phase 3 Fix Wave 2A — Part 1: Stage 0/1 UI Shell & Utility Fixes
    // =========================================================================

    // ---- 1. lazyfridaystudio.uirethemed.animals (AutoSlaughterWindow + BatchChanges.MedicalChoices) ----
    [MpCompatFor("lazyfridaystudio.uirethemed.animals")]
    internal class FieldV2UiRethemedAnimals
    {
        private const string Tag = "[MPCompat - UIRethemedAnimals] ";

        private static Type autoSlaughterWindowT;
        private static FieldInfo fWindowMap;
        private static FieldInfo fWindowCountedAt;
        private static MethodInfo mAnimalsDataSetDirty;
        private static ISyncField[] syncAutoSlaughterFields;

        private static FieldInfo fAnimalPawn;
        private static FieldInfo fSectionItems;
        private static FieldInfo fItemAction;

        public FieldV2UiRethemedAnimals(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2UiRethemedAnimals);
                int patched = 0;

                // Resolve MP17's SyncFields.SyncAutoSlaughter (SyncField[] -> each implements ISyncField)
                var mpSyncFieldsT = AccessTools.TypeByName("Multiplayer.Client.SyncFields");
                var syncAutoSlaughterF = mpSyncFieldsT == null ? null : AccessTools.Field(mpSyncFieldsT, "SyncAutoSlaughter");
                if (syncAutoSlaughterF?.GetValue(null) is Array arr && arr.Length > 0)
                {
                    var list = new List<ISyncField>(arr.Length);
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (arr.GetValue(i) is ISyncField sf)
                            list.Add(sf);
                    }
                    syncAutoSlaughterFields = list.ToArray();
                }

                var dataT = AccessTools.TypeByName("UIRethemed.Animals.AnimalsData");
                mAnimalsDataSetDirty = dataT == null ? null : AccessTools.DeclaredMethod(dataT, "SetDirty", Type.EmptyTypes);

                // AutoSlaughterWindow: watch SyncAutoSlaughter around Row + sync ClearLimits
                autoSlaughterWindowT = AccessTools.TypeByName("UIRethemed.Animals.AutoSlaughterWindow");
                if (autoSlaughterWindowT != null)
                {
                    fWindowMap = AccessTools.DeclaredField(autoSlaughterWindowT, "map");
                    fWindowCountedAt = AccessTools.DeclaredField(autoSlaughterWindowT, "countedAt");

                    var rowM = AccessTools.DeclaredMethod(autoSlaughterWindowT, "Row", new[] { typeof(Rect), typeof(AutoSlaughterConfig) });
                    if (rowM != null && fWindowMap != null && syncAutoSlaughterFields != null && syncAutoSlaughterFields.Length > 0)
                    {
                        if (Track2SMF.Patch(rowM, me, prefix: nameof(PreAutoSlaughterRow), finalizer: nameof(FinAutoSlaughterRow),
                            label: "UIRethemedAnimals AutoSlaughterWindow.Row"))
                            patched++;
                    }
                    else
                    {
                        Log.Warning(Tag + "AutoSlaughterWindow.Row or MP SyncAutoSlaughter missing; skipped.");
                    }

                    var clearM = AccessTools.DeclaredMethod(autoSlaughterWindowT, "ClearLimits", Type.EmptyTypes);
                    if (clearM != null && fWindowMap != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncClearAutoSlaughterLimits)).CancelIfAnyArgNull();
                        if (Track2SMF.Patch(clearM, me, prefix: nameof(PreClearLimits), prefixPriority: Priority.First,
                            label: "UIRethemedAnimals AutoSlaughterWindow.ClearLimits"))
                            patched++;
                    }
                }

                // BatchChanges.MedicalChoices(List<Animal>): wrap ChoiceItem.action to single batched SyncSetAnimalsMedCare
                var batchT = AccessTools.TypeByName("UIRethemed.Animals.BatchChanges");
                var animalT = AccessTools.TypeByName("UIRethemed.Animals.Animal");
                var sectionT = AccessTools.TypeByName("UIRethemed.Core.ChoiceSection");
                var itemT = AccessTools.TypeByName("UIRethemed.Core.ChoiceItem");
                if (batchT != null && animalT != null && sectionT != null && itemT != null)
                {
                    fAnimalPawn = AccessTools.Field(animalT, "pawn");
                    fSectionItems = AccessTools.Field(sectionT, "items");
                    fItemAction = AccessTools.Field(itemT, "action");
                    var medChoicesM = AccessTools.DeclaredMethod(batchT, "MedicalChoices");
                    if (medChoicesM != null && fAnimalPawn != null && fSectionItems != null && fItemAction != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSetAnimalsMedCare));
                        if (Track2SMF.Patch(medChoicesM, me, postfix: nameof(PostMedicalChoices),
                            label: "UIRethemedAnimals BatchChanges.MedicalChoices"))
                            patched++;
                    }
                }

                Log.Message($"{Tag}patched {patched}/3 sites (AutoSlaughterWindow Row/ClearLimits + BatchChanges.MedicalChoices).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreAutoSlaughterRow(object __instance, AutoSlaughterConfig config, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null || config == null || syncAutoSlaughterFields == null)
                return;

            var map = fWindowMap?.GetValue(__instance) as Map;
            var mgr = map?.autoSlaughterManager;
            if (mgr?.configs == null)
                return;

            int idx = mgr.configs.IndexOf(config);
            if (idx < 0)
                return;

            MP.WatchBegin();
            for (int i = 0; i < syncAutoSlaughterFields.Length; i++)
                syncAutoSlaughterFields[i].Watch(mgr, idx);
            __state = true;
        }

        private static void FinAutoSlaughterRow(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }

        private static bool PreClearLimits(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            var map = fWindowMap?.GetValue(__instance) as Map;
            if (map == null)
                return true;

            SyncClearAutoSlaughterLimits(map);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncClearAutoSlaughterLimits(Map map)
        {
            var mgr = map?.autoSlaughterManager;
            if (mgr?.configs == null)
                return;

            for (int i = 0; i < mgr.configs.Count; i++)
            {
                var c = mgr.configs[i];
                if (c == null) continue;
                c.maxTotal = -1;
                c.maxMales = -1;
                c.maxMalesYoung = -1;
                c.maxFemales = -1;
                c.maxFemalesYoung = -1;
            }
            mgr.Notify_ConfigChanged();
            mAnimalsDataSetDirty?.Invoke(null, null);

            if (autoSlaughterWindowT != null && fWindowMap != null && fWindowCountedAt != null && Find.WindowStack?.Windows != null)
            {
                var windows = Find.WindowStack.Windows;
                for (int i = 0; i < windows.Count; i++)
                {
                    var w = windows[i];
                    if (w != null && autoSlaughterWindowT.IsInstanceOfType(w) && ReferenceEquals(fWindowMap.GetValue(w), map))
                        fWindowCountedAt.SetValue(w, -1000);
                }
            }
        }

        private static void PostMedicalChoices(IList all, IList __result)
        {
            if (!MP.IsInMultiplayer || all == null || __result == null || fAnimalPawn == null || fSectionItems == null || fItemAction == null)
                return;

            var pawns = new List<Pawn>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                var a = all[i];
                if (a == null) continue;
                if (fAnimalPawn.GetValue(a) is Pawn p && p.playerSettings != null)
                    pawns.Add(p);
            }

            for (int s = 0; s < __result.Count; s++)
            {
                var section = __result[s];
                if (section == null || fSectionItems.GetValue(section) is not IList items)
                    continue;

                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item == null || fItemAction.GetValue(item) is not Action origAction)
                        continue;

                    if (!TryExtractCareFromClosure(origAction.Target, out MedicalCareCategory care))
                        continue;

                    var capturedCare = care;
                    var capturedPawns = pawns;
                    Action wrapped = () =>
                    {
                        if (capturedPawns.Count > 0)
                            SyncSetAnimalsMedCare(capturedPawns, capturedCare);
                    };
                    fItemAction.SetValue(item, wrapped);
                }
            }
        }

        private static bool TryExtractCareFromClosure(object target, out MedicalCareCategory care)
        {
            care = default;
            if (target == null) return false;
            var fields = target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType == typeof(MedicalCareCategory))
                {
                    care = (MedicalCareCategory)fields[i].GetValue(target);
                    return true;
                }
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetAnimalsMedCare(List<Pawn> pawns, MedicalCareCategory care)
        {
            if (pawns == null) return;
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p != null && !p.Destroyed && p.playerSettings != null)
                    p.playerSettings.medCare = care;
            }
            mAnimalsDataSetDirty?.Invoke(null, null);
        }
    }

    // ---- 2. lazyfridaystudio.uirethemed.architect (ArchitectTab.SpaceToPause) ----
    [MpCompatFor("lazyfridaystudio.uirethemed.architect")]
    internal class FieldV2UiRethemedArchitect
    {
        private const string Tag = "[MPCompat - UIRethemedArchitect] ";

        public FieldV2UiRethemedArchitect(ModContentPack mod)
        {
            var m = AccessTools.DeclaredMethod("UIRethemed.Architect.ArchitectTab:SpaceToPause", Type.EmptyTypes);
            if (Track2SMF.Patch(m, typeof(FieldV2UiRethemedArchitect), prefix: nameof(SkipInMp),
                prefixPriority: Priority.First, label: "UIRethemedArchitect ArchitectTab.SpaceToPause"))
                Log.Message(Tag + "disabled ArchitectTab.SpaceToPause in MP.");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }

    // ---- 3. lazyfridaystudio.uirethemed.ideology (RitualWindow + RolesPage + Dialog_BeginLordJob.Cancel + IdeoHistory) ----
    [MpCompatFor("lazyfridaystudio.uirethemed.ideology")]
    internal class FieldV2UiRethemedIdeology
    {
        private const string Tag = "[MPCompat - UIRethemedIdeology] ";

        [ThreadStatic] private static bool inRoleChoicesClick;
        [ThreadStatic] private static bool roleChangeSyncedInClick;

        private sealed class SentRoleLatch
        {
            public Precept_Role Role;
            public int SentFrame;
        }

        private static readonly ConditionalWeakTable<RitualRoleAssignments, SentRoleLatch> lastSentRoleByAssignments = new();

        private static FieldInfo fSectionItems;
        private static FieldInfo fItemAction;
        private static FieldInfo fDialogConfirmText;
        private static FieldInfo fDialogAssignments;
        private static MethodInfo mRolesPageBegin;

        private static Type ritualBeginProxyT;
        private static PropertyInfo pProxySession;
        private static MethodInfo mSessionRemove;
        private static Type mpRitualAssignmentsT;
        private static FieldInfo fAssignmentsSession;
        private static FieldInfo fSessionData;
        private static FieldInfo fDataConfirmText;

        public FieldV2UiRethemedIdeology(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2UiRethemedIdeology);
                int patched = 0;

                var sectionT = AccessTools.TypeByName("UIRethemed.Core.ChoiceSection");
                var itemT = AccessTools.TypeByName("UIRethemed.Core.ChoiceItem");
                fSectionItems = sectionT == null ? null : AccessTools.Field(sectionT, "items");
                fItemAction = itemT == null ? null : AccessTools.Field(itemT, "action");
                fDialogConfirmText = AccessTools.Field(typeof(Dialog_BeginRitual), "confirmText");
                fDialogAssignments = AccessTools.Field(typeof(Dialog_BeginRitual), "assignments");

                ritualBeginProxyT = AccessTools.TypeByName("Multiplayer.Client.Persistent.RitualBeginProxy");
                pProxySession = ritualBeginProxyT == null ? null : AccessTools.Property(ritualBeginProxyT, "Session");
                var ritualSessionT = AccessTools.TypeByName("Multiplayer.Client.Persistent.RitualSession");
                mSessionRemove = ritualSessionT == null ? null : AccessTools.DeclaredMethod(ritualSessionT, "Remove", Type.EmptyTypes);
                fSessionData = ritualSessionT == null ? null : AccessTools.Field(ritualSessionT, "data");
                mpRitualAssignmentsT = AccessTools.TypeByName("Multiplayer.Client.Persistent.MpRitualAssignments");
                fAssignmentsSession = mpRitualAssignmentsT == null ? null : AccessTools.Field(mpRitualAssignmentsT, "session");
                var ritualDataT = AccessTools.TypeByName("Multiplayer.Client.Persistent.RitualData");
                fDataConfirmText = ritualDataT == null ? null : AccessTools.Field(ritualDataT, "confirmText");

                MP.RegisterSyncMethod(me, nameof(SyncAssignRole)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncSetRoleToChangeTo)); // role / confirmText may be null
                MP.RegisterSyncMethod(me, nameof(SyncOpenRoleChangeRitual)); // role may be null when removing role

                // 1) Wrap RitualWindow.RoleChoices(Dialog_BeginRitual, Pawn) item actions
                var ritualWinT = AccessTools.TypeByName("UIRethemed.Ideology.RitualWindow");
                var roleChoicesM = ritualWinT == null ? null : AccessTools.DeclaredMethod(ritualWinT, "RoleChoices", new[] { typeof(Dialog_BeginRitual), typeof(Pawn) });
                if (Track2SMF.Patch(roleChoicesM, me, postfix: nameof(PostRoleChoices), label: "UIRethemedIdeology RitualWindow.RoleChoices"))
                    patched++;

                // 2) Precept_Role.Assign is abstract -> patch every non-abstract subclass's declared Assign(Pawn, bool)
                int roleSubsPatched = 0;
                foreach (var subType in typeof(Precept_Role).AllSubclassesNonAbstract())
                {
                    var assignM = AccessTools.DeclaredMethod(subType, nameof(Precept_Role.Assign), new[] { typeof(Pawn), typeof(bool) });
                    if (assignM != null && Track2SMF.Patch(assignM, me, prefix: nameof(PreRoleAssign),
                        prefixPriority: Priority.First, label: "UIRethemedIdeology " + subType.Name + ".Assign"))
                        roleSubsPatched++;
                }
                if (roleSubsPatched > 0) patched++;

                // 3) Dialog_BeginRitual.SetRoleToChangeTo(Precept_Role)
                var setRoleM = AccessTools.DeclaredMethod(typeof(Dialog_BeginRitual), nameof(Dialog_BeginRitual.SetRoleToChangeTo), new[] { typeof(Precept_Role) });
                if (Track2SMF.Patch(setRoleM, me, prefix: nameof(PreSetRoleToChangeTo), prefixPriority: Priority.First,
                    label: "UIRethemedIdeology Dialog_BeginRitual.SetRoleToChangeTo"))
                    patched++;

                // 4) Dialog_BeginLordJob.Cancel() -> remove RitualSession when RitualBeginProxy cancels
                var cancelM = AccessTools.DeclaredMethod(typeof(Dialog_BeginLordJob), "Cancel", Type.EmptyTypes);
                if (Track2SMF.Patch(cancelM, me, prefix: nameof(PreDialogBeginLordJobCancel), prefixPriority: Priority.First,
                    label: "UIRethemedIdeology Dialog_BeginLordJob.Cancel"))
                    patched++;

                // 5) RolesPage.Begin(Precept_Ritual, Pawn, Precept_Role)
                var rolesPageT = AccessTools.TypeByName("UIRethemed.Ideology.RolesPage");
                mRolesPageBegin = rolesPageT == null ? null : AccessTools.DeclaredMethod(rolesPageT, "Begin", new[] { typeof(Precept_Ritual), typeof(Pawn), typeof(Precept_Role) });
                if (Track2SMF.Patch(mRolesPageBegin, me, prefix: nameof(PreRolesPageBegin), prefixPriority: Priority.First,
                    label: "UIRethemedIdeology RolesPage.Begin"))
                    patched++;

                // 6) IdeoHistory.Sample(int) -> skip in MP (TrendBook.GameComponentTick / FinalizeInit multifaction + unsaved lastSeen)
                var ideoHistT = AccessTools.TypeByName("UIRethemed.Ideology.IdeoHistory");
                var sampleM = ideoHistT == null ? null : AccessTools.DeclaredMethod(ideoHistT, "Sample", new[] { typeof(int) });
                if (Track2SMF.Patch(sampleM, me, prefix: nameof(SkipInMp), prefixPriority: Priority.First,
                    label: "UIRethemedIdeology IdeoHistory.Sample"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/6 sites (RoleChoices, {roleSubsPatched} Precept_Role.Assign impls, SetRoleToChangeTo, Cancel, RolesPage.Begin, IdeoHistory.Sample).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static void PostRoleChoices(Dialog_BeginRitual dialog, IList __result)
        {
            if (!MP.IsInMultiplayer || dialog == null || __result == null || fSectionItems == null || fItemAction == null)
                return;

            for (int s = 0; s < __result.Count; s++)
            {
                var section = __result[s];
                if (section == null || fSectionItems.GetValue(section) is not IList items)
                    continue;

                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item == null || fItemAction.GetValue(item) is not Action origAction)
                        continue;

                    var capturedOrig = origAction;
                    var capturedDlg = dialog;
                    Action wrapped = () =>
                    {
                        string prevConfirm = fDialogConfirmText?.GetValue(capturedDlg) as string;
                        bool prevIn = inRoleChoicesClick;
                        bool prevSynced = roleChangeSyncedInClick;
                        inRoleChoicesClick = true;
                        roleChangeSyncedInClick = false;
                        try
                        {
                            capturedOrig();
                            // If SetRoleToChangeTo was intercepted and synced, restore local confirmText until sync executes.
                            if (roleChangeSyncedInClick && fDialogConfirmText != null)
                                fDialogConfirmText.SetValue(capturedDlg, prevConfirm);
                        }
                        finally
                        {
                            inRoleChoicesClick = prevIn;
                            roleChangeSyncedInClick = prevSynced;
                        }
                    };
                    fItemAction.SetValue(item, wrapped);
                }
            }
        }

        private static bool PreRoleAssign(Precept_Role __instance, Pawn __0)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !inRoleChoicesClick || __instance == null || __0 == null)
                return true;

            SyncAssignRole(__instance, __0);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAssignRole(Precept_Role role, Pawn pawn)
        {
            if (role == null || pawn == null || pawn.Destroyed)
                return;
            role.Assign(pawn, addThoughts: true);
        }

        private static bool PreSetRoleToChangeTo(Dialog_BeginRitual __instance, Precept_Role __0)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface || __instance == null)
                return true;

            var assignments = fDialogAssignments?.GetValue(__instance) as RitualRoleAssignments;
            if (assignments == null || mpRitualAssignmentsT == null || !mpRitualAssignmentsT.IsInstanceOfType(assignments))
                return true;

            // Avoid per-frame spam if Role() calls UpdateRoleChangeTargetRole when selection already matches
            // or while an identical auto-select command is already in flight.
            if (!inRoleChoicesClick)
            {
                if (assignments.RoleChangeSelection == __0)
                    return false;
                if (lastSentRoleByAssignments.TryGetValue(assignments, out var latch)
                    && latch.Role == __0
                    && Time.frameCount - latch.SentFrame < 60)
                    return false;
            }

            string confirmText = fDialogConfirmText?.GetValue(__instance) as string;
            lastSentRoleByAssignments.AddOrUpdate(assignments, new SentRoleLatch { Role = __0, SentFrame = Time.frameCount });
            roleChangeSyncedInClick = true;
            SyncSetRoleToChangeTo(__instance, __0, confirmText);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetRoleToChangeTo(Dialog_BeginRitual dialog, Precept_Role role, string confirmText)
        {
            if (dialog == null)
                return;

            dialog.SetRoleToChangeTo(role);
            if (fDialogConfirmText != null)
                fDialogConfirmText.SetValue(dialog, confirmText);

            var assignments = fDialogAssignments?.GetValue(dialog) as RitualRoleAssignments;
            if (assignments != null)
                lastSentRoleByAssignments.Remove(assignments);
            if (assignments != null && mpRitualAssignmentsT != null && mpRitualAssignmentsT.IsInstanceOfType(assignments))
            {
                var session = fAssignmentsSession?.GetValue(assignments);
                var data = session == null ? null : fSessionData?.GetValue(session);
                if (data != null && fDataConfirmText != null)
                    fDataConfirmText.SetValue(data, confirmText);

                if (ritualBeginProxyT != null && Find.WindowStack?.Windows != null)
                {
                    var windows = Find.WindowStack.Windows;
                    for (int i = 0; i < windows.Count; i++)
                    {
                        var w = windows[i];
                        if (w != null && ritualBeginProxyT.IsInstanceOfType(w) && ReferenceEquals(fDialogAssignments?.GetValue(w), assignments))
                            fDialogConfirmText?.SetValue(w, confirmText);
                    }
                }
            }
        }

        private static void PreDialogBeginLordJobCancel(Dialog_BeginLordJob __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return;
            if (ritualBeginProxyT == null || !ritualBeginProxyT.IsInstanceOfType(__instance))
                return;

            var session = pProxySession?.GetValue(__instance);
            if (session != null)
                mSessionRemove?.Invoke(session, null);
        }

        private static bool PreRolesPageBegin(Precept_Ritual ritual, Pawn pawn, Precept_Role role)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || ritual == null || pawn == null)
                return true;

            SyncOpenRoleChangeRitual(ritual, pawn, role);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncOpenRoleChangeRitual(Precept_Ritual ritual, Pawn pawn, Precept_Role role)
        {
            if (ritual == null || pawn == null || pawn.Destroyed || mRolesPageBegin == null)
                return;
            mRolesPageBegin.Invoke(null, new object[] { ritual, pawn, role });
        }
    }

    // ---- 4. lazyfridaystudio.uirethemed.notifications (LetterAutoHide + LetterEvents.Opened) ----
    [MpCompatFor("lazyfridaystudio.uirethemed.notifications")]
    internal class FieldV2UiRethemedNotifications
    {
        private const string Tag = "[MPCompat - UIRethemedNotifications] ";

        public FieldV2UiRethemedNotifications(ModContentPack mod)
        {
            var me = typeof(FieldV2UiRethemedNotifications);
            int patched = 0;

            var autoHideT = AccessTools.TypeByName("UIRethemed.Notifications.LetterAutoHide");
            if (autoHideT != null)
            {
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(autoHideT, "Tick", Type.EmptyTypes), me,
                    prefix: nameof(SkipInMp), prefixPriority: Priority.First, label: "UIRethemedNotifications LetterAutoHide.Tick"))
                    patched++;
                if (Track2SMF.Patch(AccessTools.DeclaredPropertyGetter(autoHideT, "On"), me,
                    prefix: nameof(FalseInMp), prefixPriority: Priority.First, label: "UIRethemedNotifications LetterAutoHide.get_On"))
                    patched++;
            }

            var eventsT = AccessTools.TypeByName("UIRethemed.Notifications.LetterEvents");
            if (eventsT != null)
            {
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(eventsT, "Opened", new[] { typeof(Letter) }), me,
                    prefix: nameof(SkipInMp), prefixPriority: Priority.First, label: "UIRethemedNotifications LetterEvents.Opened"))
                    patched++;
            }

            Log.Message($"{Tag}patched {patched}/3 sites (LetterAutoHide Tick/get_On + LetterEvents.Opened disabled in MP).");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool FalseInMp(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            return false;
        }
    }

    // ---- 5. lazyfridaystudio.uirethemed.factions (FactionRecords.TogglePin + Sample) ----
    [MpCompatFor("lazyfridaystudio.uirethemed.factions")]
    internal class FieldV2UiRethemedFactions
    {
        private const string Tag = "[MPCompat - UIRethemedFactions] ";
        private static MethodInfo mTogglePin;

        public FieldV2UiRethemedFactions(ModContentPack mod)
        {
            var me = typeof(FieldV2UiRethemedFactions);
            int patched = 0;

            var recT = AccessTools.TypeByName("UIRethemed.Factions.FactionRecords");
            if (recT != null)
            {
                mTogglePin = AccessTools.DeclaredMethod(recT, "TogglePin", new[] { typeof(Faction) });
                if (mTogglePin != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncToggleFactionPin)).CancelIfAnyArgNull();
                    if (Track2SMF.Patch(mTogglePin, me, prefix: nameof(PreTogglePin), prefixPriority: Priority.First,
                        label: "UIRethemedFactions FactionRecords.TogglePin"))
                        patched++;
                }

                var sampleM = AccessTools.DeclaredMethod(recT, "Sample", new[] { typeof(int) });
                if (Track2SMF.Patch(sampleM, me, prefix: nameof(SkipInMp), prefixPriority: Priority.First,
                    label: "UIRethemedFactions FactionRecords.Sample"))
                    patched++;
            }

            Log.Message($"{Tag}patched {patched}/2 sites (FactionRecords.TogglePin synced + Sample skipped in MP).");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool PreTogglePin(Faction faction)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || faction == null)
                return true;
            SyncToggleFactionPin(faction);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncToggleFactionPin(Faction faction)
        {
            if (faction != null)
                mTogglePin?.Invoke(null, new object[] { faction });
        }
    }

    // ---- 6. lazyfridaystudio.uirethemed.core (ParticleShowcase.Confetti Rand isolation) ----
    [MpCompatFor("lazyfridaystudio.uirethemed.core")]
    internal class FieldV2UiRethemedCore
    {
        private const string Tag = "[MPCompat - UIRethemedCore] ";

        public FieldV2UiRethemedCore(ModContentPack mod)
        {
            var m = AccessTools.DeclaredMethod("UIRethemed.Core.ParticleShowcase:Confetti", new[] { typeof(Rect) });
            if (Track2SMF.PatchPushPopRandMp(m, "UIRethemedCore ParticleShowcase.Confetti"))
                Log.Message(Tag + "isolated MP Rand in ParticleShowcase.Confetti.");
        }
    }

    // ---- 7. scheigster.omnitab (PawnQuickActionButtons.DesignatePawn + CancelDesignation) ----
    [MpCompatFor("scheigster.omnitab")]
    internal class FieldV2OmniTabQuickActions
    {
        private const string Tag = "[MPCompat - OmniTabQuickActions] ";
        private static MethodInfo mDesignatePawn;
        private static MethodInfo mCancelDesignation;

        public FieldV2OmniTabQuickActions(ModContentPack mod)
        {
            var me = typeof(FieldV2OmniTabQuickActions);
            int patched = 0;

            var t = AccessTools.TypeByName("OmniTab.UI.Components.Selection.Render.PawnQuickActionButtons");
            if (t != null)
            {
                mDesignatePawn = AccessTools.DeclaredMethod(t, "DesignatePawn", new[] { typeof(Pawn), typeof(DesignationDef) });
                mCancelDesignation = AccessTools.DeclaredMethod(t, "CancelDesignation", new[] { typeof(Pawn), typeof(DesignationDef) });

                if (mDesignatePawn != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncDesignatePawn)).CancelIfAnyArgNull();
                    if (Track2SMF.Patch(mDesignatePawn, me, prefix: nameof(PreDesignatePawn), prefixPriority: Priority.First,
                        label: "OmniTab PawnQuickActionButtons.DesignatePawn"))
                        patched++;
                }

                if (mCancelDesignation != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncCancelDesignation)).CancelIfAnyArgNull();
                    if (Track2SMF.Patch(mCancelDesignation, me, prefix: nameof(PreCancelDesignation), prefixPriority: Priority.First,
                        label: "OmniTab PawnQuickActionButtons.CancelDesignation"))
                        patched++;
                }
            }

            Log.Message($"{Tag}patched {patched}/2 sites (DesignatePawn + CancelDesignation synced).");
        }

        private static bool PreDesignatePawn(Pawn pawn, DesignationDef designation)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || pawn == null || designation == null)
                return true;
            SyncDesignatePawn(pawn, designation);
            return false;
        }

        private static bool PreCancelDesignation(Pawn pawn, DesignationDef designation)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || pawn == null || designation == null)
                return true;
            SyncCancelDesignation(pawn, designation);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDesignatePawn(Pawn pawn, DesignationDef designation)
        {
            if (pawn?.Map != null && designation != null)
                mDesignatePawn?.Invoke(null, new object[] { pawn, designation });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncCancelDesignation(Pawn pawn, DesignationDef designation)
        {
            if (pawn?.Map != null && designation != null)
                mCancelDesignation?.Invoke(null, new object[] { pawn, designation });
        }
    }

    // ---- 8. lakuna.preparemoderately (disable in MP) ----
    [MpCompatFor("lakuna.preparemoderately")]
    internal class FieldV2PrepareModerately
    {
        private const string Tag = "[MPCompat - PrepareModerately] ";

        public FieldV2PrepareModerately(ModContentPack mod)
        {
            var me = typeof(FieldV2PrepareModerately);
            int patched = 0;

            var doWin = AccessTools.DeclaredMethod("Lakuna.PrepareModerately.Patches.PageConfigureStartingPawnsPatches.DoWindowContentsPatch:Postfix");
            if (Track2SMF.Patch(doWin, me, prefix: nameof(SkipInMp), prefixPriority: Priority.First,
                label: "PrepareModerately DoWindowContentsPatch.Postfix"))
                patched++;

            var randInPlace = AccessTools.DeclaredMethod("Lakuna.PrepareModerately.Patches.StartingPawnUtilityPatches.RandomizeInPlacePatch:Postfix");
            if (Track2SMF.Patch(randInPlace, me, prefix: nameof(SkipInMp), prefixPriority: Priority.First,
                label: "PrepareModerately RandomizeInPlacePatch.Postfix"))
                patched++;

            Log.Message($"{Tag}patched {patched}/2 sites (disabled in MP).");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }

    // ---- 9. dubwise.dubsperformanceanalyzer.steam (disable debug key hijack, runtime unpatching & H_GetLord.Fringe in MP) ----
    [MpCompatFor("dubwise.dubsperformanceanalyzer.steam")]
    internal class FieldV2DubsPerformanceAnalyzer
    {
        private const string Tag = "[MPCompat - DubsPerformanceAnalyzer] ";

        public FieldV2DubsPerformanceAnalyzer(ModContentPack mod)
        {
            var me = typeof(FieldV2DubsPerformanceAnalyzer);
            int patched = 0;

            var dbgKeys = AccessTools.DeclaredMethod("Analyzer.DebugLogenabler:DebugKeysPatch", new[] { typeof(DebugWindowsOpener) });
            if (Track2SMF.Patch(dbgKeys, me, prefix: nameof(SkipInMp), prefixPriority: Priority.First,
                label: "PerformanceAnalyzer DebugLogenabler.DebugKeysPatch"))
                patched++;

            var utilT = AccessTools.TypeByName("Analyzer.Profiling.Utility");
            if (utilT != null)
            {
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(utilT, "UnpatchMethod", new[] { typeof(string) }), me,
                    prefix: nameof(SkipInMp), prefixPriority: Priority.First, label: "PerformanceAnalyzer Utility.UnpatchMethod(string)"))
                    patched++;
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(utilT, "UnpatchMethod", new[] { typeof(MethodInfo) }), me,
                    prefix: nameof(SkipInMp), prefixPriority: Priority.First, label: "PerformanceAnalyzer Utility.UnpatchMethod(MethodInfo)"))
                    patched++;
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(utilT, "UnpatchMethodsOnMethod", new[] { typeof(string) }), me,
                    prefix: nameof(SkipInMp), prefixPriority: Priority.First, label: "PerformanceAnalyzer Utility.UnpatchMethodsOnMethod(string)"))
                    patched++;
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(utilT, "UnpatchMethodsOnMethod", new[] { typeof(MethodInfo) }), me,
                    prefix: nameof(SkipInMp), prefixPriority: Priority.First, label: "PerformanceAnalyzer Utility.UnpatchMethodsOnMethod(MethodInfo)"))
                    patched++;
            }

            var fringeM = AccessTools.DeclaredMethod("Analyzer.Profiling.H_GetLord:Fringe");
            if (Track2SMF.Patch(fringeM, me, prefix: nameof(BypassFringeInMp), prefixPriority: Priority.First,
                label: "PerformanceAnalyzer H_GetLord.Fringe"))
                patched++;

            Log.Message($"{Tag}patched {patched}/6 sites (DebugKeysPatch, 4x Utility.Unpatch*, H_GetLord.Fringe bypassed in MP).");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool BypassFringeInMp(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = true; // Allow vanilla ThinkNode_Priority.TryIssueJobPackage to run unaltered
            return false;
        }
    }
}
