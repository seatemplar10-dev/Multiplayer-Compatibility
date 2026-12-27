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
    /// <summary>
    /// Wave 3 (FIELD1s): MP lockstep &amp; multifaction compatibility for [LFS] UI Rethemed 1.8.x
    /// and the 6 newly added Ferny LFS modules (Assign, Inspector Tabs, Colonist Portrait, Loading Screen,
    /// plus updated Wildlife &amp; Animals gaps).
    ///
    /// Covers P1-P15:
    /// - Assign (P1-P4): PolicyDyes disabled in MP (per-frame DesiredColor/Notify_OutfitChanged desync);
    ///   PolicyWindows.Themed forced false in MP (uses MP17-synced vanilla Dialog_ManagePolicies);
    ///   AssignEdits hostilityResponse &amp; medCare synced; OutfitForcedHandler.SetForced registered once.
    /// - Inspector Tabs (P4-P10): GearTab inventory TryDrop synced; GearStrip OrderItem/CancelItem synced;
    ///   ModdedMedicine SettingChanged/LevelFor disabled/deterministic in MP; PrisonerTab ideoForConversion
    ///   &amp; slaveInteractionMode synced; BioTab awaitingExecution synced; Pawn_RelationsTracker.SetPregnancyApproach
    ///   registered; TrainingTab followDrafted/followFieldwork/animalForage/animalDig snapshot-synced.
    /// - Wildlife (P11): WildlifeWho.Set synced via Pawn list.
    /// - Animals (P12-P13): BatchChanges medCare synced; AutoSlaughterWindow.For opens vanilla Dialog_AutoSlaughter in MP.
    /// - Colonist Portrait (P14): BarMenus group draft filters to Faction.OfPlayer in MP.
    /// - Loading Screen (P15): FinishingWork.Step disabled in MP (no cross-frame slicing during join/reload).
    /// </summary>
    internal static class Wave3Lfs18Shared
    {
        internal const string Tag = "[MPCompat - Wave3Lfs18] ";

        private static bool sharedSyncedRegistered;
        private static readonly AccessTools.FieldRef<Pawn_PlayerSettings, Pawn> SettingsPawnRef =
            AccessTools.FieldRefAccess<Pawn_PlayerSettings, Pawn>("pawn");
        private static readonly AccessTools.FieldRef<Pawn_GuestTracker, Pawn> GuestPawnRef =
            AccessTools.FieldRefAccess<Pawn_GuestTracker, Pawn>("pawn");
        private static readonly AccessTools.FieldRef<Pawn_GuiltTracker, Pawn> GuiltPawnRef =
            AccessTools.FieldRefAccess<Pawn_GuiltTracker, Pawn>("pawn");
        private static readonly AccessTools.FieldRef<Pawn_RelationsTracker, Pawn> RelationsPawnRef =
            AccessTools.FieldRefAccess<Pawn_RelationsTracker, Pawn>("pawn");

        internal static readonly FieldInfo HostilityField = AccessTools.Field(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.hostilityResponse));
        internal static readonly FieldInfo MedCareField = AccessTools.Field(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.medCare));
        internal static readonly FieldInfo IdeoForConvField = AccessTools.Field(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.ideoForConversion));
        internal static readonly FieldInfo SlaveModeField = AccessTools.Field(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.slaveInteractionMode));
        internal static readonly FieldInfo AwaitExecField = AccessTools.Field(typeof(Pawn_GuiltTracker), nameof(Pawn_GuiltTracker.awaitingExecution));

        internal static void EnsureSharedSyncs()
        {
            if (sharedSyncedRegistered) return;
            sharedSyncedRegistered = true;

            // P4: Do NOT register OutfitForcedHandler.SetForced directly via MP.RegisterSyncMethod —
            // MP17's OutfitForcedHandler SyncWorker resolves wearer via forcedAps.FirstOrDefault(),
            // which is null when forcedAps is empty (forcing the first item / Force all / Undo).
            // Prefix OutfitForcedHandler.SetForced during MP.InInterface and sync by (Pawn, thingIDNumber, bool).
            MP.RegisterSyncMethod(typeof(Wave3Lfs18Shared), nameof(SyncSetForced));
            var setForcedM = AccessTools.DeclaredMethod(typeof(OutfitForcedHandler), nameof(OutfitForcedHandler.SetForced), new[] { typeof(Apparel), typeof(bool) });
            if (setForcedM != null)
                MpCompat.harmony.Patch(setForcedM, prefix: new HarmonyMethod(typeof(Wave3Lfs18Shared), nameof(PreSetForced)) { priority = Priority.First });

            MP.RegisterSyncMethod(typeof(Wave3Lfs18Shared), nameof(SyncSetHostility));
            MP.RegisterSyncMethod(typeof(Wave3Lfs18Shared), nameof(SyncSetMedCare));
            MP.RegisterSyncMethod(typeof(Wave3Lfs18Shared), nameof(SyncSetIdeoForConversion));
            MP.RegisterSyncMethod(typeof(Wave3Lfs18Shared), nameof(SyncSetSlaveMode));
            MP.RegisterSyncMethod(typeof(Wave3Lfs18Shared), nameof(SyncSetAwaitingExecution));
        }

        internal static Pawn GetRelationsOwner(Pawn_RelationsTracker tracker) => tracker == null ? null : RelationsPawnRef(tracker);

        private static bool PreSetForced(OutfitForcedHandler __instance, Apparel ap, bool forced)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface || __instance == null || ap == null)
                return true;

            Pawn wearer = ap.Wearer;
            if (wearer == null && __instance.ForcedApparel != null)
            {
                for (int i = 0; i < __instance.ForcedApparel.Count; i++)
                {
                    var w = __instance.ForcedApparel[i]?.Wearer;
                    if (w != null)
                    {
                        wearer = w;
                        break;
                    }
                }
            }
            if (wearer == null)
                return true;

            SyncSetForced(wearer, ap.thingIDNumber, forced);
            return false;
        }

        private static void SyncSetForced(Pawn wearer, int apparelThingId, bool forced)
        {
            var handler = wearer?.outfits?.forcedHandler;
            if (handler == null) return;

            Apparel ap = null;
            var worn = wearer.apparel?.WornApparel;
            if (worn != null)
            {
                for (int i = 0; i < worn.Count; i++)
                {
                    if (worn[i]?.thingIDNumber == apparelThingId)
                    {
                        ap = worn[i];
                        break;
                    }
                }
            }
            if (ap == null && handler.ForcedApparel != null)
            {
                for (int i = 0; i < handler.ForcedApparel.Count; i++)
                {
                    if (handler.ForcedApparel[i]?.thingIDNumber == apparelThingId)
                    {
                        ap = handler.ForcedApparel[i];
                        break;
                    }
                }
            }
            if (ap == null || ap.Destroyed) return;
            handler.SetForced(ap, forced);
        }

        internal static void InterceptSetHostility(Pawn_PlayerSettings settings, HostilityResponseMode mode)
        {
            if (settings == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var pawn = SettingsPawnRef(settings);
                if (pawn != null)
                {
                    SyncSetHostility(pawn, mode);
                    return;
                }
            }
            settings.hostilityResponse = mode;
        }

        private static void SyncSetHostility(Pawn pawn, HostilityResponseMode mode)
        {
            if (pawn?.playerSettings != null)
                pawn.playerSettings.hostilityResponse = mode;
        }

        internal static void InterceptSetMedCare(Pawn_PlayerSettings settings, MedicalCareCategory care)
        {
            if (settings == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var pawn = SettingsPawnRef(settings);
                if (pawn != null)
                {
                    SyncSetMedCare(pawn, care);
                    return;
                }
            }
            settings.medCare = care;
        }

        private static void SyncSetMedCare(Pawn pawn, MedicalCareCategory care)
        {
            if (pawn?.playerSettings != null)
                pawn.playerSettings.medCare = care;
        }

        internal static void InterceptSetIdeoForConversion(Pawn_GuestTracker guest, Ideo ideo)
        {
            if (guest == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var pawn = GuestPawnRef(guest);
                if (pawn != null)
                {
                    SyncSetIdeoForConversion(pawn, ideo);
                    return;
                }
            }
            guest.ideoForConversion = ideo;
        }

        private static void SyncSetIdeoForConversion(Pawn pawn, Ideo ideo)
        {
            if (pawn?.guest != null)
                pawn.guest.ideoForConversion = ideo;
        }

        internal static void InterceptSetSlaveMode(Pawn_GuestTracker guest, SlaveInteractionModeDef mode)
        {
            if (guest == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var pawn = GuestPawnRef(guest);
                if (pawn != null)
                {
                    SyncSetSlaveMode(pawn, mode);
                    return;
                }
            }
            guest.slaveInteractionMode = mode;
        }

        private static void SyncSetSlaveMode(Pawn pawn, SlaveInteractionModeDef mode)
        {
            if (pawn?.guest != null)
                pawn.guest.slaveInteractionMode = mode;
        }

        internal static void InterceptSetAwaitingExecution(Pawn_GuiltTracker guilt, bool value)
        {
            if (guilt == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var pawn = GuiltPawnRef(guilt);
                if (pawn != null)
                {
                    SyncSetAwaitingExecution(pawn, value);
                    return;
                }
            }
            guilt.awaitingExecution = value;
        }

        private static void SyncSetAwaitingExecution(Pawn pawn, bool value)
        {
            if (pawn?.guilt != null)
                pawn.guilt.awaitingExecution = value;
        }

        /// <summary>
        /// Walks declared methods on type + all nested compiler-generated closure types,
        /// patching any method whose IL contains stfld for any field in targetFields.
        /// </summary>
        internal static int PatchAllStfldUsers(Type rootType, HarmonyMethod transpiler, params FieldInfo[] targetFields)
        {
            if (rootType == null || targetFields == null || targetFields.Length == 0)
                return 0;

            var fieldSet = new HashSet<FieldInfo>(targetFields.Where(f => f != null));
            if (fieldSet.Count == 0) return 0;

            int patched = 0;
            var stack = new Stack<Type>();
            stack.Push(rootType);
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                foreach (var nt in t.GetNestedTypes(AccessTools.all))
                    stack.Push(nt);

                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.IsAbstract || m.IsGenericMethodDefinition) continue;
                    List<CodeInstruction> body;
                    try { body = PatchProcessor.GetOriginalInstructions(m); }
                    catch { continue; }
                    if (body == null) continue;

                    bool hit = false;
                    for (int i = 0; i < body.Count; i++)
                    {
                        if (body[i].opcode == OpCodes.Stfld && body[i].operand is FieldInfo fi && fieldSet.Contains(fi))
                        {
                            hit = true;
                            break;
                        }
                    }
                    if (hit)
                    {
                        MpCompat.harmony.Patch(m, transpiler: transpiler);
                        patched++;
                    }
                }
            }
            return patched;
        }

        internal static IEnumerable<CodeInstruction> TranspileTrackedStfld(IEnumerable<CodeInstruction> instructions)
        {
            var setHostility = AccessTools.Method(typeof(Wave3Lfs18Shared), nameof(InterceptSetHostility));
            var setMedCare = AccessTools.Method(typeof(Wave3Lfs18Shared), nameof(InterceptSetMedCare));
            var setIdeo = AccessTools.Method(typeof(Wave3Lfs18Shared), nameof(InterceptSetIdeoForConversion));
            var setSlave = AccessTools.Method(typeof(Wave3Lfs18Shared), nameof(InterceptSetSlaveMode));
            var setExec = AccessTools.Method(typeof(Wave3Lfs18Shared), nameof(InterceptSetAwaitingExecution));

            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Stfld && ci.operand is FieldInfo fi)
                {
                    MethodInfo replacement = null;
                    if (fi == HostilityField) replacement = setHostility;
                    else if (fi == MedCareField) replacement = setMedCare;
                    else if (fi == IdeoForConvField) replacement = setIdeo;
                    else if (fi == SlaveModeField) replacement = setSlave;
                    else if (fi == AwaitExecField) replacement = setExec;

                    if (replacement != null)
                    {
                        yield return new CodeInstruction(OpCodes.Call, replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                        continue;
                    }
                }
                yield return ci;
            }
        }
    }

    /// <summary>[LFS] UI Rethemed - Assign (P1, P2, P3, P4).</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.assign")]
    public class Wave3Lfs18Assign
    {
        public Wave3Lfs18Assign(ModContentPack mod)
        {
            try
            {
                Wave3Lfs18Shared.EnsureSharedSyncs();
                int patched = 0;

                // P1: PolicyDyes mutates Apparel.DesiredColor & calls Notify_OutfitChanged every frame from client settings/mouse.
                var dyesT = AccessTools.TypeByName("UIRethemed.Assign.PolicyDyes");
                if (dyesT != null)
                {
                    var offPre = new HarmonyMethod(typeof(Wave3Lfs18Assign), nameof(SkipInMp)) { priority = Priority.First };
                    var appliesGet = AccessTools.DeclaredPropertyGetter(dyesT, "Applies");
                    if (appliesGet != null)
                    {
                        MpCompat.harmony.Patch(appliesGet, postfix: new HarmonyMethod(typeof(Wave3Lfs18Assign), nameof(FalseInMp)));
                        patched++;
                    }
                    foreach (var name in new[] { "Update", "Set", "Clear", "Copied" })
                    {
                        var m = AccessTools.DeclaredMethod(dyesT, name);
                        if (m != null)
                        {
                            MpCompat.harmony.Patch(m, prefix: offPre);
                            patched++;
                        }
                    }
                }

                // P2: PolicyWindows replaces Dialog_ManagePolicies<T>, bypassing MP17's DrawnThingFilter & drug-policy sync.
                var pwT = AccessTools.TypeByName("UIRethemed.Assign.PolicyWindows");
                var themedM = pwT == null ? null : AccessTools.DeclaredMethod(pwT, "Themed", new[] { typeof(Window) });
                if (themedM != null)
                {
                    MpCompat.harmony.Patch(themedM, postfix: new HarmonyMethod(typeof(Wave3Lfs18Assign), nameof(FalseInMp)));
                    patched++;
                }

                // P3: AssignEdits direct writes to hostilityResponse and medCare (SetResponse, SetCare, Snapshot.ApplyTo).
                var editsT = AccessTools.TypeByName("UIRethemed.Assign.AssignEdits");
                if (editsT != null)
                {
                    var tr = new HarmonyMethod(typeof(Wave3Lfs18Shared), nameof(Wave3Lfs18Shared.TranspileTrackedStfld));
                    patched += Wave3Lfs18Shared.PatchAllStfldUsers(editsT, tr, Wave3Lfs18Shared.HostilityField, Wave3Lfs18Shared.MedCareField);
                }

                Log.Message($"{Wave3Lfs18Shared.Tag}Assign: patched {patched} sites (PolicyDyes OFF, PolicyWindows vanilla in MP, AssignEdits & SetForced synced).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave3Lfs18Shared.Tag + "Assign patch failed: " + ex);
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
        private static void FalseInMp(ref bool __result) { if (MP.IsInMultiplayer) __result = false; }
    }

    /// <summary>[LFS] UI Rethemed - Inspector Tabs (P4, P5, P6, P7, P8, P9, P10, HealthFolds, DEV buttons).</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.inspectortabs")]
    public class Wave3Lfs18InspectorTabs
    {
        private static FastInvokeHandler gearStripOrderItemInvoker;
        private static FastInvokeHandler gearStripCancelItemInvoker;
        private static FieldInfo healthGroupsBuiltF;
        private static FieldInfo needsOffsetDebugPercentF;
        private static readonly AccessTools.FieldRef<Need, Pawn> NeedPawnRef = AccessTools.FieldRefAccess<Need, Pawn>("pawn");
        private static readonly MethodInfo TrainMethod = AccessTools.Method(typeof(Pawn_TrainingTracker), nameof(Pawn_TrainingTracker.Train), new[] { typeof(TrainableDef), typeof(Pawn), typeof(bool) });
        private static readonly MethodInfo RemoveHediffMethod = AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.RemoveHediff), new[] { typeof(Hediff) });
        private static readonly MethodInfo MethodBaseInvokeMethod = AccessTools.Method(typeof(MethodBase), nameof(MethodBase.Invoke), new[] { typeof(object), typeof(object[]) });
        private static readonly AccessTools.FieldRef<Pawn_TrainingTracker, Pawn> TrainingPawnRef = AccessTools.FieldRefAccess<Pawn_TrainingTracker, Pawn>("pawn");
        private static readonly AccessTools.FieldRef<Pawn_HealthTracker, Pawn> HealthPawnRef = AccessTools.FieldRefAccess<Pawn_HealthTracker, Pawn>("pawn");

        private struct TrainingSnapshot
        {
            public bool Active;
            public bool FollowDrafted;
            public bool FollowFieldwork;
            public bool AnimalForage;
            public bool AnimalDig;
        }

        public Wave3Lfs18InspectorTabs(ModContentPack mod)
        {
            try
            {
                Wave3Lfs18Shared.EnsureSharedSyncs();
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncInventoryDrop));
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncGearStripOrderItem));
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncGearStripCancelItem));
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncSetTrainingOrders));
                // P9 (SocialTab): Pawn_RelationsTracker has no SyncWorker in MP17; sync via (Pawn, directRelationIndex, PregnancyApproach)
                // matching MP17's own SyncDelegates.SocialCardSetPregnancyApproachTranspiler.
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncSetPregnancyApproach));
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncDevTrain)).SetDebugOnly();
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncDevRemoveHediff)).SetDebugOnly();
                MP.RegisterSyncMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SyncDevOffsetNeed)).SetDebugOnly();

                int patched = 0;

                // P5: GearTab.InterfaceDrop inventory TryDrop runs locally without sync.
                var gearTabT = AccessTools.TypeByName("UIRethemed.InspectorTabs.GearTab");
                var dropM = gearTabT == null ? null : AccessTools.DeclaredMethod(gearTabT, "InterfaceDrop", new[] { typeof(Pawn), typeof(Thing), typeof(bool) });
                if (dropM != null)
                {
                    MpCompat.harmony.Patch(dropM, prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(PreGearInterfaceDrop)) { priority = Priority.First });
                    patched++;
                }

                // P6: GearStrip.OrderItem / CancelItem mutate GearStripItems.Items locally.
                var stripT = AccessTools.TypeByName("UIRethemed.InspectorTabs.GearStrip");
                if (stripT != null)
                {
                    var orderM = AccessTools.DeclaredMethod(stripT, "OrderItem", new[] { typeof(Pawn), typeof(Thing) });
                    var cancelM = AccessTools.DeclaredMethod(stripT, "CancelItem", new[] { typeof(Pawn), typeof(Thing) });
                    if (orderM != null)
                    {
                        gearStripOrderItemInvoker = MethodInvoker.GetHandler(orderM);
                        MpCompat.harmony.Patch(orderM, prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(PreGearStripOrderItem)) { priority = Priority.First });
                        patched++;
                    }
                    if (cancelM != null)
                    {
                        gearStripCancelItemInvoker = MethodInvoker.GetHandler(cancelM);
                        MpCompat.harmony.Patch(cancelM, prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(PreGearStripCancelItem)) { priority = Priority.First });
                        patched++;
                    }
                }

                // P7: ModdedMedicine mutates medCare locally on SettingChanged and reads per-client setting on LevelFor / Choices.
                var modMedT = AccessTools.TypeByName("UIRethemed.InspectorTabs.ModdedMedicine");
                if (modMedT != null)
                {
                    var scM = AccessTools.DeclaredMethod(modMedT, "SettingChanged", Type.EmptyTypes);
                    if (scM != null)
                    {
                        MpCompat.harmony.Patch(scM, prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SkipInMp)) { priority = Priority.First });
                        patched++;
                    }
                    var lvlM = AccessTools.DeclaredMethod(modMedT, "LevelFor", new[] { typeof(string), typeof(MedicalCareCategory) });
                    if (lvlM != null)
                    {
                        MpCompat.harmony.Patch(lvlM, prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(PreModdedMedLevelFor)) { priority = Priority.First });
                        patched++;
                    }
                    var choicesM = AccessTools.DeclaredMethod(modMedT, "Choices", Type.EmptyTypes);
                    if (choicesM != null)
                    {
                        MpCompat.harmony.Patch(choicesM, prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(PreModdedMedChoices)) { priority = Priority.First });
                        patched++;
                    }
                }

                // P8: PrisonerTab ideoForConversion & slaveInteractionMode direct writes (ChooseSlaveMode + Cancel lambda + Ideo menu).
                var tr = new HarmonyMethod(typeof(Wave3Lfs18Shared), nameof(Wave3Lfs18Shared.TranspileTrackedStfld));
                var prisT = AccessTools.TypeByName("UIRethemed.InspectorTabs.PrisonerTab");
                if (prisT != null)
                    patched += Wave3Lfs18Shared.PatchAllStfldUsers(prisT, tr, Wave3Lfs18Shared.IdeoForConvField, Wave3Lfs18Shared.SlaveModeField);

                // P9: BioTab awaitingExecution direct write + SocialTab SetPregnancyApproach closure.
                var bioT = AccessTools.TypeByName("UIRethemed.InspectorTabs.BioTab");
                if (bioT != null)
                    patched += Wave3Lfs18Shared.PatchAllStfldUsers(bioT, tr, Wave3Lfs18Shared.AwaitExecField);

                var socialT = AccessTools.TypeByName("UIRethemed.InspectorTabs.SocialTab");
                if (socialT != null)
                    patched += PatchSocialTabPregnancyApproach(socialT);

                // P10: TrainingTab.DrawOrders mutates followDrafted/followFieldwork/animalForage/animalDig by ref.
                var trainT = AccessTools.TypeByName("UIRethemed.InspectorTabs.TrainingTab");
                var drawOrdersM = trainT == null ? null : AccessTools.DeclaredMethod(trainT, "DrawOrders");
                if (drawOrdersM != null)
                {
                    MpCompat.harmony.Patch(drawOrdersM,
                        prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(PreTrainingDrawOrders)),
                        finalizer: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(FinTrainingDrawOrders)));
                    patched++;
                }

                // HealthFolds.ExposeData: UI fold state stays client-local in MP instead of desyncing GameComponent.
                var foldsT = AccessTools.TypeByName("UIRethemed.InspectorTabs.HealthFolds");
                var foldsExposeM = foldsT == null ? null : AccessTools.DeclaredMethod(foldsT, "ExposeData", Type.EmptyTypes);
                if (foldsExposeM != null)
                {
                    MpCompat.harmony.Patch(foldsExposeM, prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(SkipInMp)) { priority = Priority.First });
                    patched++;
                }

                // DEV buttons: TrainingTab.DrawTrainableRow, HealthTab.DrawDevIcons, NeedsTab.DrawDevButtons
                var drawTrainableRowM = trainT == null ? null : AccessTools.DeclaredMethod(trainT, "DrawTrainableRow");
                if (drawTrainableRowM != null && TrainMethod != null)
                {
                    MpCompat.harmony.Patch(drawTrainableRowM,
                        prefix: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(PreDevTrainRand)) { priority = Priority.First },
                        transpiler: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(TranspileDevTrain)),
                        finalizer: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(FinDevTrainRand)) { priority = Priority.Last });
                    patched++;
                }

                var healthT = AccessTools.TypeByName("UIRethemed.InspectorTabs.HealthTab");
                if (healthT != null && RemoveHediffMethod != null)
                {
                    healthGroupsBuiltF = AccessTools.DeclaredField(healthT, "groupsBuilt");
                    var drawDevIconsM = AccessTools.DeclaredMethod(healthT, "DrawDevIcons");
                    if (drawDevIconsM != null)
                    {
                        MpCompat.harmony.Patch(drawDevIconsM,
                            transpiler: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(TranspileDevRemoveHediff)));
                        patched++;
                    }
                }

                var needsT = AccessTools.TypeByName("UIRethemed.InspectorTabs.NeedsTab");
                if (needsT != null && MethodBaseInvokeMethod != null)
                {
                    needsOffsetDebugPercentF = AccessTools.DeclaredField(needsT, "offsetDebugPercent");
                    var drawDevButtonsM = AccessTools.DeclaredMethod(needsT, "DrawDevButtons");
                    if (drawDevButtonsM != null && needsOffsetDebugPercentF != null)
                    {
                        MpCompat.harmony.Patch(drawDevButtonsM,
                            transpiler: new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(TranspileDevOffsetNeed)));
                        patched++;
                    }
                }

                Log.Message($"{Wave3Lfs18Shared.Tag}InspectorTabs: patched {patched} sites (GearTab drop, GearStrip, ModdedMedicine, PrisonerTab, BioTab, SocialTab, TrainingTab, HealthFolds, DEV buttons).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave3Lfs18Shared.Tag + "InspectorTabs patch failed: " + ex);
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool PreModdedMedLevelFor(MedicalCareCategory fallback, ref MedicalCareCategory __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = fallback;
            return false;
        }

        private static bool PreModdedMedChoices(ref List<MedicalCareCategory> __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = new List<MedicalCareCategory>(5)
            {
                MedicalCareCategory.NoCare,
                MedicalCareCategory.NoMeds,
                MedicalCareCategory.HerbalOrWorse,
                MedicalCareCategory.NormalOrWorse,
                MedicalCareCategory.Best
            };
            return false;
        }

        private static readonly MethodInfo SetPregnancyApproachM =
            AccessTools.Method(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.SetPregnancyApproach), new[] { typeof(Pawn), typeof(PregnancyApproach) });

        private static int PatchSocialTabPregnancyApproach(Type socialT)
        {
            if (SetPregnancyApproachM == null) return 0;
            int count = 0;
            var stack = new Stack<Type>();
            stack.Push(socialT);
            var transpiler = new HarmonyMethod(typeof(Wave3Lfs18InspectorTabs), nameof(TranspileSetPregnancyApproach));
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                foreach (var nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    stack.Push(nt);
                foreach (var m in t.GetMethods(flags))
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null) continue;
                    try
                    {
                        var instrs = PatchProcessor.GetCurrentInstructions(m);
                        if (instrs.Any(ci => ci.Calls(SetPregnancyApproachM)))
                        {
                            MpCompat.harmony.Patch(m, transpiler: transpiler);
                            count++;
                        }
                    }
                    catch { /* ignore compiler helper edge cases */ }
                }
            }
            return count;
        }

        private static IEnumerable<CodeInstruction> TranspileSetPregnancyApproach(IEnumerable<CodeInstruction> instructions)
        {
            var repl = AccessTools.Method(typeof(Wave3Lfs18InspectorTabs), nameof(ReplacedSetPregnancyApproach));
            foreach (var ci in instructions)
            {
                if (SetPregnancyApproachM != null && repl != null && ci.Calls(SetPregnancyApproachM))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = repl;
                }
                yield return ci;
            }
        }

        internal static void ReplacedSetPregnancyApproach(Pawn_RelationsTracker tracker, Pawn partner, PregnancyApproach mode)
        {
            if (tracker == null || partner == null) return;
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
            {
                tracker.SetPregnancyApproach(partner, mode);
                return;
            }
            var target = Wave3Lfs18Shared.GetRelationsOwner(tracker);
            if (target == null) return;
            var rels = tracker.DirectRelations;
            for (int i = 0; i < rels.Count; i++)
            {
                if (rels[i].otherPawn == partner)
                {
                    SyncSetPregnancyApproach(target, i, mode);
                    return;
                }
            }
            Log.Error($"{Wave3Lfs18Shared.Tag}Failed syncing SetPregnancyApproach for {target} and {partner}: no direct relation found.");
        }

        private static void SyncSetPregnancyApproach(Pawn target, int index, PregnancyApproach mode)
        {
            var rels = target?.relations?.DirectRelations;
            if (rels == null || index < 0 || index >= rels.Count) return;
            var partner = rels[index].otherPawn;
            if (partner == null) return;
            target.relations.SetPregnancyApproach(partner, mode);
        }

        private static bool PreGearInterfaceDrop(Pawn pawn, Thing t)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || pawn == null || t == null)
                return true;

            // Worn apparel & equipped weapons go through pawn.jobs.TryTakeOrderedJob (already synced by MP17).
            if (t is Apparel apparel && pawn.apparel != null && pawn.apparel.WornApparel.Contains(apparel))
                return true;
            if (t is ThingWithComps twc && pawn.equipment != null && pawn.equipment.AllEquipmentListForReading.Contains(twc))
                return true;

            if (!t.def.destroyOnDrop)
            {
                SyncInventoryDrop(pawn, t);
                return false;
            }
            return true;
        }

        private static void SyncInventoryDrop(Pawn pawn, Thing t)
        {
            if (pawn?.inventory?.innerContainer == null || t == null || t.Destroyed || !pawn.Spawned)
                return;
            if (!pawn.inventory.innerContainer.Contains(t))
                return;
            pawn.inventory.innerContainer.TryDrop(t, pawn.Position, pawn.Map, ThingPlaceMode.Near, out _);
        }

        private static bool PreGearStripOrderItem(Pawn pawn, Thing item)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || pawn == null || item == null)
                return true;
            SyncGearStripOrderItem(pawn, item);
            return false;
        }

        private static void SyncGearStripOrderItem(Pawn pawn, Thing item)
        {
            if (pawn == null || item == null || item.Destroyed) return;
            Thing target = pawn.Dead ? (Thing)pawn.Corpse : pawn;
            if (target == null || !target.Spawned || target.Map == null) return;
            gearStripOrderItemInvoker?.Invoke(null, pawn, item);
        }

        private static bool PreGearStripCancelItem(Pawn pawn, Thing item)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || pawn == null || item == null)
                return true;
            SyncGearStripCancelItem(pawn, item);
            return false;
        }

        private static void SyncGearStripCancelItem(Pawn pawn, Thing item)
        {
            if (pawn == null || item == null) return;
            gearStripCancelItemInvoker?.Invoke(null, pawn, item);
        }

        private static void PreTrainingDrawOrders(Pawn pawn, out TrainingSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || pawn?.playerSettings == null)
                return;
            var s = pawn.playerSettings;
            __state = new TrainingSnapshot
            {
                Active = true,
                FollowDrafted = s.followDrafted,
                FollowFieldwork = s.followFieldwork,
                AnimalForage = s.animalForage,
                AnimalDig = s.animalDig
            };
        }

        private static void FinTrainingDrawOrders(Pawn pawn, TrainingSnapshot __state)
        {
            if (!__state.Active || pawn?.playerSettings == null)
                return;
            var s = pawn.playerSettings;
            bool fd = s.followDrafted;
            bool ff = s.followFieldwork;
            bool af = s.animalForage;
            bool ad = s.animalDig;
            if (fd != __state.FollowDrafted || ff != __state.FollowFieldwork || af != __state.AnimalForage || ad != __state.AnimalDig)
            {
                // Revert local UI edit and broadcast cleanly over MP sync.
                s.followDrafted = __state.FollowDrafted;
                s.followFieldwork = __state.FollowFieldwork;
                s.animalForage = __state.AnimalForage;
                s.animalDig = __state.AnimalDig;
                SyncSetTrainingOrders(pawn, fd, ff, af, ad);
            }
        }

        private static void SyncSetTrainingOrders(Pawn pawn, bool followDrafted, bool followFieldwork, bool animalForage, bool animalDig)
        {
            var s = pawn?.playerSettings;
            if (s == null) return;
            s.followDrafted = followDrafted;
            s.followFieldwork = followFieldwork;
            s.animalForage = animalForage;
            s.animalDig = animalDig;
        }

        private static void PreDevTrainRand(out bool __state)
        {
            if (MP.IsInMultiplayer && DebugSettings.godMode && UnityData.IsInMainThread)
            {
                Rand.PushState();
                __state = true;
            }
            else
            {
                __state = false;
            }
        }

        private static void FinDevTrainRand(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static IEnumerable<CodeInstruction> TranspileDevTrain(IEnumerable<CodeInstruction> instructions)
        {
            var repl = AccessTools.Method(typeof(Wave3Lfs18InspectorTabs), nameof(InterceptDevTrain));
            foreach (var ci in instructions)
            {
                if (TrainMethod != null && repl != null && ci.Calls(TrainMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, repl).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        internal static void InterceptDevTrain(Pawn_TrainingTracker tracker, TrainableDef def, Pawn trainer, bool complete)
        {
            if (tracker == null || def == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var pawn = TrainingPawnRef(tracker);
                if (pawn != null)
                {
                    SyncDevTrain(pawn, def, trainer, complete);
                    return;
                }
            }
            tracker.Train(def, trainer, complete);
        }

        private static void SyncDevTrain(Pawn pawn, TrainableDef def, Pawn trainer, bool complete)
        {
            if (pawn?.training == null || def == null || pawn.Destroyed) return;
            pawn.training.Train(def, trainer, complete);
        }

        private static IEnumerable<CodeInstruction> TranspileDevRemoveHediff(IEnumerable<CodeInstruction> instructions)
        {
            var repl = AccessTools.Method(typeof(Wave3Lfs18InspectorTabs), nameof(InterceptDevRemoveHediff));
            foreach (var ci in instructions)
            {
                if (RemoveHediffMethod != null && repl != null && ci.Calls(RemoveHediffMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, repl).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        internal static void InterceptDevRemoveHediff(Pawn_HealthTracker tracker, Hediff hediff)
        {
            if (tracker == null || hediff == null) return;
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
            {
                var pawn = HealthPawnRef(tracker);
                if (pawn != null)
                {
                    SyncDevRemoveHediff(pawn, hediff.loadID);
                    return;
                }
            }
            tracker.RemoveHediff(hediff);
        }

        private static void SyncDevRemoveHediff(Pawn pawn, int hediffLoadId)
        {
            var list = pawn?.health?.hediffSet?.hediffs;
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null && list[i].loadID == hediffLoadId)
                {
                    pawn.health.RemoveHediff(list[i]);
                    if (healthGroupsBuiltF != null)
                        healthGroupsBuiltF.SetValue(null, Activator.CreateInstance(healthGroupsBuiltF.FieldType));
                    return;
                }
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDevOffsetNeed(IEnumerable<CodeInstruction> instructions)
        {
            var repl = AccessTools.Method(typeof(Wave3Lfs18InspectorTabs), nameof(InterceptDevOffsetNeed));
            foreach (var ci in instructions)
            {
                if (MethodBaseInvokeMethod != null && repl != null && ci.Calls(MethodBaseInvokeMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, repl).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        internal static object InterceptDevOffsetNeed(MethodBase method, object obj, object[] parameters)
        {
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand && obj is Need need && parameters != null && parameters.Length == 1 && parameters[0] is float pct)
            {
                var pawn = NeedPawnRef(need);
                if (pawn != null && need.def != null)
                {
                    SyncDevOffsetNeed(pawn, need.def, pct);
                    return null;
                }
            }
            return method?.Invoke(obj, parameters);
        }

        private static void SyncDevOffsetNeed(Pawn pawn, NeedDef needDef, float pct)
        {
            if (pawn?.needs == null || needDef == null || pawn.Destroyed) return;
            var need = pawn.needs.TryGetNeed(needDef);
            if (need == null) return;
            var mi = needsOffsetDebugPercentF?.GetValue(null) as MethodInfo;
            mi?.Invoke(need, new object[] { pct });
        }
    }

    /// <summary>[LFS] UI Rethemed - Wildlife (P11: WildlifeWho.Set).</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.wildlife")]
    public class Wave3Lfs18Wildlife
    {
        private static PropertyInfo instanceProp;
        private static MethodInfo removeM;
        private static FieldInfo entriesField;
        private static FieldInfo byAnimalField;
        private static Type whoDoesType;
        private static FieldInfo wdAnimalField;
        private static FieldInfo wdWorkerField;
        private static FieldInfo wdMinSkillField;
        private static FieldInfo animalPawnField;
        private static MethodInfo setDirtyM;

        public Wave3Lfs18Wildlife(ModContentPack mod)
        {
            try
            {
                var whoT = AccessTools.TypeByName("UIRethemed.Wildlife.WildlifeWho");
                var animalT = AccessTools.TypeByName("UIRethemed.Wildlife.Animal");
                var dataT = AccessTools.TypeByName("UIRethemed.Wildlife.WildlifeData");
                whoDoesType = AccessTools.TypeByName("UIRethemed.Wildlife.WhoDoes");
                if (whoT == null || animalT == null || whoDoesType == null)
                    return;

                var setM = AccessTools.DeclaredMethod(whoT, "Set");
                instanceProp = AccessTools.Property(whoT, "Instance");
                removeM = AccessTools.DeclaredMethod(whoT, "Remove", new[] { typeof(Pawn) });
                entriesField = AccessTools.DeclaredField(whoT, "entries");
                byAnimalField = AccessTools.DeclaredField(whoT, "byAnimal");
                wdAnimalField = AccessTools.Field(whoDoesType, "animal");
                wdWorkerField = AccessTools.Field(whoDoesType, "worker");
                wdMinSkillField = AccessTools.Field(whoDoesType, "minSkill");
                animalPawnField = AccessTools.Field(animalT, "pawn");
                setDirtyM = dataT == null ? null : AccessTools.DeclaredMethod(dataT, "SetDirty");

                if (setM == null || instanceProp == null || removeM == null || entriesField == null || byAnimalField == null || animalPawnField == null)
                {
                    Log.Warning(Wave3Lfs18Shared.Tag + "Wildlife: WildlifeWho members incomplete, skipped.");
                    return;
                }

                MP.RegisterSyncMethod(typeof(Wave3Lfs18Wildlife), nameof(SyncWildlifeWhoSet));
                MpCompat.harmony.Patch(setM, prefix: new HarmonyMethod(typeof(Wave3Lfs18Wildlife), nameof(PreWildlifeWhoSet)) { priority = Priority.First });
                Log.Message(Wave3Lfs18Shared.Tag + "Wildlife: synced WildlifeWho.Set.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave3Lfs18Shared.Tag + "Wildlife patch failed: " + ex);
            }
        }

        private static bool PreWildlifeWhoSet(IEnumerable animals, Pawn worker, int minSkill)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || animals == null)
                return true;

            var pawns = new List<Pawn>();
            foreach (var item in animals)
            {
                if (item == null) continue;
                var p = animalPawnField.GetValue(item) as Pawn;
                if (p != null) pawns.Add(p);
            }
            if (pawns.Count > 0)
                SyncWildlifeWhoSet(pawns, worker, minSkill);
            return false;
        }

        private static void SyncWildlifeWhoSet(List<Pawn> pawns, Pawn worker, int minSkill)
        {
            var inst = instanceProp?.GetValue(null);
            if (inst == null || pawns == null) return;
            var entries = entriesField.GetValue(inst) as IList;
            var byAnimal = byAnimalField.GetValue(inst) as IDictionary;
            if (entries == null || byAnimal == null) return;

            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p == null) continue;
                removeM.Invoke(inst, new object[] { p });
                if (worker != null || minSkill > 0)
                {
                    var wd = Activator.CreateInstance(whoDoesType);
                    wdAnimalField?.SetValue(wd, p);
                    wdWorkerField?.SetValue(wd, worker);
                    wdMinSkillField?.SetValue(wd, worker == null ? minSkill : 0);
                    entries.Add(wd);
                    byAnimal[p] = wd;
                }
            }
            setDirtyM?.Invoke(null, null);
        }
    }

    /// <summary>[LFS] UI Rethemed - Animals.
    /// Note: AutoSlaughterWindow (Row watch + ClearLimits sync) and batched BatchChanges.MedicalChoices are handled in FieldV2UiRethemedAnimals;
    /// AnimalHandlers.Set &amp; CompAnimalHandler.{get_Handler, PostExposeData} are consolidated in Wave2UiRethemedAnimals (FIELD1w S4-20).</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.animals")]
    public class Wave3Lfs18Animals
    {
        public Wave3Lfs18Animals(ModContentPack mod)
        {
            Wave3Lfs18Shared.EnsureSharedSyncs();
        }
    }

    /// <summary>[LFS] UI Rethemed - Quests (Council: QuestPart_Choice.Choose bypass, DEV AcceptInstantly local Rand/Choose/dismissed,
    /// and QuestsTab.Dismiss unsynced quest.dismissed writes).</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.quests")]
    public class Wave3Lfs18Quests
    {
        private static MethodInfo questDataSetDirtyM;

        public Wave3Lfs18Quests(ModContentPack mod)
        {
            try
            {
                MP.RegisterSyncMethod(typeof(Wave3Lfs18Quests), nameof(SyncChooseQuestReward));
                MP.RegisterSyncMethod(typeof(Wave3Lfs18Quests), nameof(SyncSetQuestDismissed));
                MP.RegisterSyncMethod(typeof(Wave3Lfs18Quests), nameof(SyncAcceptQuestInstantly)).SetDebugOnly();

                int patched = 0;

                var questDataT = AccessTools.TypeByName("UIRethemed.Quests.QuestData");
                questDataSetDirtyM = questDataT == null ? null : AccessTools.DeclaredMethod(questDataT, "SetDirty", Type.EmptyTypes);

                // 1. Intercept QuestPart_Choice.Choose when called directly from UI (e.g. LFS DetailsPanel.cs:594)
                //    outside MP17's vanilla PatchQuestChoices lambda hook. Vanilla MP17 runs inside IsExecutingSyncCommand.
                var chooseM = AccessTools.DeclaredMethod(typeof(QuestPart_Choice), nameof(QuestPart_Choice.Choose), new[] { typeof(QuestPart_Choice.Choice) });
                if (chooseM != null)
                {
                    MpCompat.harmony.Patch(chooseM, prefix: new HarmonyMethod(typeof(Wave3Lfs18Quests), nameof(PreQuestPartChoiceChoose)) { priority = Priority.First });
                    patched++;
                }

                // 2. Sync QuestsTab.Dismiss(Quest) for non-historical quests & subquests + DEV AcceptInstantly(Quest).
                var tabT = AccessTools.TypeByName("UIRethemed.Quests.QuestsTab");
                if (tabT != null)
                {
                    var dismissM = AccessTools.DeclaredMethod(tabT, "Dismiss", new[] { typeof(Quest) });
                    if (dismissM != null)
                    {
                        MpCompat.harmony.Patch(dismissM, prefix: new HarmonyMethod(typeof(Wave3Lfs18Quests), nameof(PreQuestsDismiss)) { priority = Priority.First });
                        patched++;
                    }
                    var instantM = AccessTools.DeclaredMethod(tabT, "AcceptInstantly", new[] { typeof(Quest) });
                    if (instantM != null)
                    {
                        MpCompat.harmony.Patch(instantM, prefix: new HarmonyMethod(typeof(Wave3Lfs18Quests), nameof(PreQuestsAcceptInstantly)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"{Wave3Lfs18Shared.Tag}Quests: patched {patched} sites (QuestPart_Choice.Choose, QuestsTab.Dismiss, DEV AcceptInstantly).");
            }
            catch (Exception ex)
            {
                Log.Error(Wave3Lfs18Shared.Tag + "Quests patch failed: " + ex);
            }
        }

        private static bool PreQuestPartChoiceChoose(QuestPart_Choice __instance, QuestPart_Choice.Choice choice)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface || __instance == null || choice == null)
                return true;

            var quest = __instance.quest;
            if (quest == null) return true;
            int partIdx = quest.PartsListForReading.IndexOf(__instance);
            int choiceIdx = __instance.choices == null ? -1 : __instance.choices.IndexOf(choice);
            if (partIdx < 0 || choiceIdx < 0) return true;

            SyncChooseQuestReward(quest, partIdx, choiceIdx);
            return false;
        }

        private static void SyncChooseQuestReward(Quest quest, int partIndex, int choiceIndex)
        {
            var parts = quest?.PartsListForReading;
            if (parts == null || partIndex < 0 || partIndex >= parts.Count) return;
            var qpc = parts[partIndex] as QuestPart_Choice;
            if (qpc?.choices == null || choiceIndex < 0 || choiceIndex >= qpc.choices.Count) return;
            qpc.Choose(qpc.choices[choiceIndex]);
            questDataSetDirtyM?.Invoke(null, null);
        }

        private static bool PreQuestsDismiss(Quest quest)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || quest == null || quest.Historical)
                return true;

            SyncSetQuestDismissed(quest, !quest.dismissed);
            return false;
        }

        private static void SyncSetQuestDismissed(Quest quest, bool dismissed)
        {
            if (quest == null || quest.Historical) return;
            quest.dismissed = dismissed;
            foreach (var sub in quest.GetSubquests())
                sub.dismissed = dismissed;
            questDataSetDirtyM?.Invoke(null, null);
        }

        private static bool PreQuestsAcceptInstantly(Quest quest)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || quest == null)
                return true;

            Verse.Sound.SoundStarter.PlayOneShotOnCamera(SoundDefOf.Quest_Accepted, null);
            int choiceIdx = -1;
            Pawn accepter = null;
            // Roll local preview choice + accepter under PushState/PopState so Verse.Rand never diverges.
            Rand.PushState();
            try
            {
                var qpc = quest.PartsListForReading.OfType<QuestPart_Choice>().FirstOrDefault();
                if (qpc?.choices != null && qpc.choices.Count > 0)
                    choiceIdx = Rand.Range(0, qpc.choices.Count);

                accepter = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended
                    .Where(p => QuestUtility.CanPawnAcceptQuest(p, quest))
                    .RandomElementWithFallback();
            }
            finally
            {
                Rand.PopState();
            }

            SyncAcceptQuestInstantly(quest, choiceIdx, accepter);
            return false;
        }

        private static void SyncAcceptQuestInstantly(Quest quest, int choiceIndex, Pawn accepter)
        {
            if (quest == null) return;
            if (choiceIndex >= 0)
            {
                var qpc = quest.PartsListForReading.OfType<QuestPart_Choice>().FirstOrDefault();
                if (qpc?.choices != null && choiceIndex < qpc.choices.Count)
                    qpc.Choose(qpc.choices[choiceIndex]);
            }
            quest.Accept(accepter);
            quest.dismissed = false;
            questDataSetDirtyM?.Invoke(null, null);
        }
    }

    /// <summary>[LFS] UI Rethemed - Colonist Portrait (P14: group draft Faction.OfPlayer filter in MP).</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.colonistportrait")]
    public class Wave3Lfs18ColonistPortrait
    {
        private static readonly MethodInfo SetDraftedM = AccessTools.PropertySetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted));

        public Wave3Lfs18ColonistPortrait(ModContentPack mod)
        {
            try
            {
                var menusT = AccessTools.TypeByName("UIRethemed.ColonistPortrait.BarMenus");
                if (menusT == null || SetDraftedM == null) return;

                var tr = new HarmonyMethod(typeof(Wave3Lfs18ColonistPortrait), nameof(TranspileSafeDrafted));
                int patched = 0;
                var stack = new Stack<Type>();
                stack.Push(menusT);
                while (stack.Count > 0)
                {
                    var t = stack.Pop();
                    foreach (var nt in t.GetNestedTypes(AccessTools.all))
                        stack.Push(nt);
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (m.IsAbstract || m.IsGenericMethodDefinition) continue;
                        List<CodeInstruction> body;
                        try { body = PatchProcessor.GetOriginalInstructions(m); }
                        catch { continue; }
                        if (body != null && body.Any(ci => ci.Calls(SetDraftedM)))
                        {
                            MpCompat.harmony.Patch(m, transpiler: tr);
                            patched++;
                        }
                    }
                }
                Log.Message($"{Wave3Lfs18Shared.Tag}ColonistPortrait: patched {patched} group-draft lambdas with Faction.OfPlayer guard.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave3Lfs18Shared.Tag + "ColonistPortrait patch failed: " + ex);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileSafeDrafted(IEnumerable<CodeInstruction> instructions)
        {
            var safeM = AccessTools.Method(typeof(Wave3Lfs18ColonistPortrait), nameof(SafeSetDrafted));
            foreach (var ci in instructions)
            {
                if (ci.Calls(SetDraftedM))
                {
                    yield return new CodeInstruction(OpCodes.Call, safeM).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        private static void SafeSetDrafted(Pawn_DraftController drafter, bool value)
        {
            if (drafter == null) return;
            if (MP.IsInMultiplayer && drafter.pawn?.Faction != Faction.OfPlayer)
                return;
            drafter.Drafted = value;
        }
    }

    /// <summary>[LFS] UI Rethemed - Loading Screen (P15: disable cross-frame FinishingWork slicing in MP).</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.loadingscreen")]
    public class Wave3Lfs18LoadingScreen
    {
        public Wave3Lfs18LoadingScreen(ModContentPack mod)
        {
            try
            {
                var fwT = AccessTools.TypeByName("UIRethemed.LoadingScreen.FinishingWork");
                var stepM = fwT == null ? null : AccessTools.DeclaredMethod(fwT, "Step", Type.EmptyTypes);
                if (stepM == null) return;

                MpCompat.harmony.Patch(stepM, prefix: new HarmonyMethod(typeof(Wave3Lfs18LoadingScreen), nameof(PreStep)) { priority = Priority.First });
                Log.Message(Wave3Lfs18Shared.Tag + "LoadingScreen: disabled FinishingWork frame-slicing in MP.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave3Lfs18Shared.Tag + "LoadingScreen patch failed: " + ex);
            }
        }

        private static bool PreStep(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = true;
            return false;
        }
    }
}
