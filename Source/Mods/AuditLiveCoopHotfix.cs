using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Live co-op hotfixes (30 Nov 2026):
    /// 1. Progression: Scenarios (ferny.progressionscenarios): bypass single-era filter on
    ///    Page_SelectScenario_Multifaction or when selectedLevel == TechLevel.Undefined.
    /// 2. Progression: Storytellers (ferny.progressionstorytellers): guard PageUtility_StitchedPages_Patch.Prefix
    ///    when Page_SelectStoryteller is absent (multifaction Settle) so RemoveAt(-1) never throws.
    /// 3. UI Rethemed Main Bar (LazyFridayStudio.UIRethemed.MainBar): force BarItems.Speed (0x10) ModeOf to
    ///    ItemMode.Vanilla (1) in MP so vanilla TimeControls handles pause/speed instead of stalled themed bar.
    /// 4. As above, So below II (astryl.asabovesobelow2): early patch routing ABColumnNetworks.GiveCarrierShortHash
    ///    through Verse.ShortHashGiver.GiveShortHash + takenHashesPerDeftype to avoid unregistered ThingDef hash collisions.
    /// 5. Integrated Implants (lts.I / rimworld.LTS.implants): null-guard and bypass stale 300-tick
    ///    CachedPawnHasTailHediff in LTS_Implants.Gene_Active_Patch.GetPawnHasTailHediff.
    /// 6. C13 same-mod-prefix gaps: guard MountPassengers.Patch_PawnDraftController_SetDrafted.Postfix on unsynced
    ///    UI clicks (while letting simulation-driven undrafts run) and BatchInstall.PatchDesignator_Install2.DesignateSingleCellPostfix
    ///    in MP outside sync replay.
    /// (ByteReader default string cap hot-path prefix removed: MP17 ByteReader.DefaultMaxStringLen is natively 262144.)
    /// </summary>
    public static class AuditLiveCoopHotfix
    {
        private static bool earlyInstalled;

        public static void InstallEarly(Harmony harmony)
        {
            if (earlyInstalled || harmony == null)
                return;
            earlyInstalled = true;

            try
            {
                var abNetsType = AccessTools.TypeByName("AsAboveSoBelow.ABColumnNetworks");
                if (abNetsType == null)
                    return;

                var giveCarrierHash = AccessTools.DeclaredMethod(abNetsType, "GiveCarrierShortHash", new[] { typeof(ThingDef) });
                if (giveCarrierHash == null)
                {
                    Log.Warning("[MPCompat] LiveCoopHotfix: AsAboveSoBelow.ABColumnNetworks.GiveCarrierShortHash not found");
                    return;
                }

                harmony.Patch(giveCarrierHash,
                    prefix: new HarmonyMethod(typeof(AuditLiveCoopHotfix), nameof(PreGiveCarrierShortHash)) { priority = Priority.First });
                Log.Message("[MPCompat] LiveCoopHotfix: AsAboveSoBelow.ABColumnNetworks.GiveCarrierShortHash routed through ShortHashGiver");
            }
            catch (Exception e)
            {
                Log.Warning("[MPCompat] LiveCoopHotfix early AsAboveSoBelow patch failed: " + e.Message);
            }
        }

        private static bool PreGiveCarrierShortHash(ThingDef c)
        {
            if (c == null)
                return false;

            var takenMap = ShortHashGiver.takenHashesPerDeftype;
            if (takenMap != null && takenMap.TryGetValue(typeof(ThingDef), out var takenHashes))
            {
                if (c.shortHash == 0)
                    ShortHashGiver.GiveShortHash(c, typeof(ThingDef), takenHashes);
                return false;
            }

            return true;
        }
    }

    [MpCompatFor("ferny.progressionscenarios")]
    public class ProgressionScenariosMultifactionCompat
    {
        private static FieldInfo selectedLevelField;
        private static int inMultifactionPage;

        public ProgressionScenariosMultifactionCompat(ModContentPack mod)
        {
            var patchType = AccessTools.TypeByName("ProgressionScenarios.ScenarioLister_ScenariosInCategory_Patch");
            if (patchType == null)
            {
                Log.Warning("[MPCompat] ProgressionScenarios: ScenarioLister_ScenariosInCategory_Patch not found");
                return;
            }

            selectedLevelField = AccessTools.Field(patchType, "selectedLevel");
            var filterPostfix = AccessTools.DeclaredMethod(patchType, "Postfix", new[] { typeof(IEnumerable<Scenario>) });
            if (selectedLevelField == null || filterPostfix == null)
            {
                Log.Warning("[MPCompat] ProgressionScenarios: selectedLevel or Postfix not found");
                return;
            }

            MpCompat.harmony.Patch(filterPostfix,
                prefix: new HarmonyMethod(typeof(ProgressionScenariosMultifactionCompat), nameof(PreFilterPostfix)) { priority = Priority.First });

            var mpPageType = AccessTools.TypeByName("Multiplayer.Client.Factions.Page_SelectScenario_Multifaction");
            if (mpPageType != null)
            {
                var enter = new HarmonyMethod(typeof(ProgressionScenariosMultifactionCompat), nameof(EnterMultifactionPage)) { priority = Priority.First };
                var exit = new HarmonyMethod(typeof(ProgressionScenariosMultifactionCompat), nameof(ExitMultifactionPage)) { priority = Priority.Last };

                var preOpen = AccessTools.DeclaredMethod(mpPageType, "PreOpen");
                if (preOpen != null) MpCompat.harmony.Patch(preOpen, prefix: enter, finalizer: exit);

                var doWin = AccessTools.DeclaredMethod(mpPageType, "DoWindowContents");
                if (doWin != null) MpCompat.harmony.Patch(doWin, prefix: enter, finalizer: exit);
            }

            Log.Message("[MPCompat] ProgressionScenarios: multifaction scenario list unlocked (bypasses Undefined/single-era filter on Page_SelectScenario_Multifaction)");
        }

        private static void EnterMultifactionPage() => inMultifactionPage++;

        private static Exception ExitMultifactionPage(Exception __exception)
        {
            if (inMultifactionPage > 0) inMultifactionPage--;
            return __exception;
        }

        private static bool PreFilterPostfix(IEnumerable<Scenario> result, ref IEnumerable<Scenario> __result)
        {
            if (inMultifactionPage > 0 || (TechLevel)selectedLevelField.GetValue(null) == TechLevel.Undefined)
            {
                __result = result;
                return false;
            }
            return true;
        }
    }

    [MpCompatFor("ferny.progressionstorytellers")]
    public class ProgressionStorytellersMultifactionCompat
    {
        public ProgressionStorytellersMultifactionCompat(ModContentPack mod)
        {
            var patchPrefix = AccessTools.Method("ProgressionStorytellers.PageUtility_StitchedPages_Patch:Prefix");
            if (patchPrefix == null)
            {
                Log.Warning("[MPCompat] ProgressionStorytellers: PageUtility_StitchedPages_Patch.Prefix not found");
                return;
            }

            MpCompat.harmony.Patch(patchPrefix,
                prefix: new HarmonyMethod(typeof(ProgressionStorytellersMultifactionCompat), nameof(PreStitchedPagesPrefix)) { priority = Priority.First });
            Log.Message("[MPCompat] ProgressionStorytellers: guarded PageUtility_StitchedPages_Patch against missing Page_SelectStoryteller");
        }

        private static bool PreStitchedPagesPrefix(IEnumerable<Page> __0)
            => __0 != null && __0.Any(p => p is Page_SelectStoryteller);
    }

    [MpCompatFor("LazyFridayStudio.UIRethemed.MainBar")]
    public class UIRethemedMainBarCompat
    {
        private static object vanillaMode;
        private static PropertyInfo mpRealPlayerProp;
        private static PropertyInfo mpIsReplayProp;
        [ThreadStatic] private static int replaySpaceDepth;

        public UIRethemedMainBarCompat(ModContentPack mod)
        {
            var me = typeof(UIRethemedMainBarCompat);
            var settingsType = AccessTools.TypeByName("UIRethemed.MainBar.UIRethemedMainBarSettings");
            var itemModeType = AccessTools.TypeByName("UIRethemed.MainBar.ItemMode");
            var modeOf = settingsType == null ? null : AccessTools.DeclaredMethod(settingsType, "ModeOf");
            if (modeOf == null || itemModeType == null)
            {
                Log.Warning("[MPCompat] UIRethemedMainBar: UIRethemedMainBarSettings.ModeOf or ItemMode not found");
                return;
            }

            // Verified in UIRethemedMainBar.dll: ItemMode { None = 0, Vanilla = 1, Themed = 2 }
            vanillaMode = Enum.IsDefined(itemModeType, "Vanilla")
                ? Enum.Parse(itemModeType, "Vanilla")
                : Enum.ToObject(itemModeType, 1);

            MpCompat.harmony.Patch(modeOf,
                postfix: new HarmonyMethod(me, nameof(PostModeOf)));

            var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            mpRealPlayerProp = mpType == null ? null : AccessTools.Property(mpType, "RealPlayerFaction");
            mpIsReplayProp = mpType == null ? null : AccessTools.Property(mpType, "IsReplay");

            // Skip themed mainbar for spectators in multifaction MP so vanilla spectator controls render cleanly.
            var doButtonsPre = AccessTools.DeclaredMethod("UIRethemed.MainBar.Patch_MainButtonsRoot_DoButtons:Prefix");
            if (doButtonsPre != null)
                MpCompat.harmony.Patch(doButtonsPre, prefix: new HarmonyMethod(me, nameof(PreMainButtonsDoButtons)) { priority = Priority.First });

            // Guard MakeSpaceForReplayTimeline +60px UI.screenHeight leak when Priority 800 Patch_GlobalControls_OnGUI skips its Prefix,
            // plus Finalizer cleanup so an exception inside any of the 3 target methods never leaks replaySpaceDepth or UI.screenHeight.
            var replaySpaceT = AccessTools.TypeByName("Multiplayer.Client.MakeSpaceForReplayTimeline");
            if (replaySpaceT != null && mpIsReplayProp != null)
            {
                var replayPre = AccessTools.DeclaredMethod(replaySpaceT, "Prefix", Type.EmptyTypes);
                var replayPost = AccessTools.DeclaredMethod(replaySpaceT, "Postfix", Type.EmptyTypes);
                if (replayPre != null && replayPost != null)
                {
                    MpCompat.harmony.Patch(replayPre, postfix: new HarmonyMethod(me, nameof(PostReplaySpacePrefix)));
                    MpCompat.harmony.Patch(replayPost, prefix: new HarmonyMethod(me, nameof(PreReplaySpacePostfix)) { priority = Priority.First });

                    var preReplay = new HarmonyMethod(me, nameof(PreReplaySpaceTarget)) { priority = Priority.First + 1 };
                    var finReplay = new HarmonyMethod(me, nameof(FinReplaySpace)) { priority = Priority.Last };
                    foreach (var target in new[]
                    {
                        AccessTools.Method(typeof(MouseoverReadout), nameof(MouseoverReadout.MouseoverReadoutOnGUI)),
                        AccessTools.Method(typeof(GlobalControls), nameof(GlobalControls.GlobalControlsOnGUI)),
                        AccessTools.Method(typeof(RimWorld.Planet.WorldGlobalControls), nameof(RimWorld.Planet.WorldGlobalControls.WorldGlobalControlsOnGUI))
                    })
                    {
                        if (target != null)
                            MpCompat.harmony.Patch(target, prefix: preReplay, finalizer: finReplay);
                    }
                }
            }

            Log.Message("[MPCompat] UIRethemedMainBar: Speed bar Vanilla in MP + spectator bypass + MakeSpaceForReplayTimeline guard active");
        }

        private static void PostModeOf(Enum item, ref object __result)
        {
            if (MP.IsInMultiplayer && Convert.ToInt32(item) == 0x10 && vanillaMode != null)
                __result = vanillaMode;
        }

        private static bool PreMainButtonsDoButtons(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            Faction realFaction = null;
            try { realFaction = mpRealPlayerProp?.GetValue(null) as Faction; }
            catch { }
            if (realFaction == null || FullCust3.IsSpectator(realFaction))
            {
                __result = true;
                return false;
            }
            return true;
        }

        private static void PostReplaySpacePrefix()
        {
            if (MP.IsInMultiplayer && mpIsReplayProp != null && (bool)mpIsReplayProp.GetValue(null))
                replaySpaceDepth++;
        }

        private static bool PreReplaySpacePostfix()
        {
            if (replaySpaceDepth <= 0)
                return false;
            replaySpaceDepth--;
            return true;
        }

        private static void PreReplaySpaceTarget(out int __state)
        {
            __state = replaySpaceDepth;
        }

        private static Exception FinReplaySpace(int __state, Exception __exception)
        {
            while (replaySpaceDepth > __state)
            {
                replaySpaceDepth--;
                UI.screenHeight += 60;
            }
            return __exception;
        }
    }

    [MpCompatFor("lts.i")]
    [MpCompatFor("rimworld.LTS.implants")]
    public class LtsImplantsCompat
    {
        public LtsImplantsCompat(ModContentPack mod)
        {
            var m = AccessTools.Method("LTS_Implants.Gene_Active_Patch:GetPawnHasTailHediff", new[] { typeof(Pawn) });
            if (m == null)
            {
                Log.Warning("[MPCompat] LtsImplants: Gene_Active_Patch.GetPawnHasTailHediff not found");
                return;
            }

            MpCompat.harmony.Patch(m,
                prefix: new HarmonyMethod(typeof(LtsImplantsCompat), nameof(PreGetPawnHasTailHediff)) { priority = Priority.First });
            Log.Message("[MPCompat] LtsImplants: GetPawnHasTailHediff null-guarded and live-evaluated in Multiplayer");
        }

        private static bool PreGetPawnHasTailHediff(Pawn pawn, ref bool __result)
        {
            if (pawn == null)
            {
                __result = false;
                return false;
            }

            if (MP.IsInMultiplayer)
            {
                var hediffs = pawn.health?.hediffSet?.hediffs;
                bool hasTail = false;
                if (hediffs != null)
                {
                    for (int i = 0; i < hediffs.Count; i++)
                    {
                        if (hediffs[i]?.def?.tags?.Contains("LTS_BionicTail") == true)
                        {
                            hasTail = true;
                            break;
                        }
                    }
                }
                __result = hasTail;
                return false;
            }

            return true;
        }
    }

    internal static class AuditSyncOnlyPostfixGuard
    {
        public static bool SkipOutsideSyncCommand() => !MP.IsInMultiplayer || MP.IsExecutingSyncCommand;
        public static bool SkipUnsyncedUiClick() => !(MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand);
        public static bool SkipInMp() => !MP.IsInMultiplayer;
        public static bool SkipDuringSyncCommand() => !(MP.IsInMultiplayer && MP.IsExecutingSyncCommand);

        public static bool SkipUnsyncedUiClickAllowOriginal(ref bool __result)
        {
            if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
            {
                __result = true;
                return false;
            }
            return true;
        }
    }

    [MpCompatFor("font.mountpassengers")]
    public class MountPassengersDraftPostfixCompat
    {
        public MountPassengersDraftPostfixCompat(ModContentPack mod)
        {
            int patched = 0;

            var draftPrefix = AccessTools.Method("MountPassengers.Patch_PawnDraftController_SetDrafted:Prefix");
            if (draftPrefix != null)
            {
                MpCompat.harmony.Patch(draftPrefix,
                    prefix: new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipUnsyncedUiClickAllowOriginal)) { priority = Priority.First });
                patched++;
            }

            var draftPostfix = AccessTools.Method("MountPassengers.Patch_PawnDraftController_SetDrafted:Postfix");
            if (draftPostfix != null)
            {
                MpCompat.harmony.Patch(draftPostfix,
                    prefix: new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipUnsyncedUiClick)) { priority = Priority.First });
                patched++;
            }

            var orderedJobPrefix = AccessTools.Method("MountPassengers.Patch_PawnJobTracker_TryTakeOrderedJob:Prefix");
            if (orderedJobPrefix != null)
            {
                MpCompat.harmony.Patch(orderedJobPrefix,
                    prefix: new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipUnsyncedUiClickAllowOriginal)) { priority = Priority.First });
                patched++;
            }

            if (patched > 0)
                Log.Message($"[MPCompat] MountPassengers: guarded {patched}/3 SetDrafted/TryTakeOrderedJob patches on unsynced UI clicks");
            else
                Log.Warning("[MPCompat] MountPassengers: no SetDrafted/TryTakeOrderedJob patch targets found");
        }
    }

    [MpCompatFor("HellRevenger.BatchInstall")]
    public class BatchInstallPostfixCompat
    {
        private static AccessTools.FieldRef<List<Thing>> buildingsField;
        private static AccessTools.FieldRef<int> selectedIndexField;
        private static AccessTools.FieldRef<Thing> cachedTargetField;
        private static AccessTools.FieldRef<bool> cyclingField;

        public BatchInstallPostfixCompat(ModContentPack mod)
        {
            var me = typeof(BatchInstallPostfixCompat);
            int patched = 0;

            var utilsType = AccessTools.TypeByName("BatchInstall.Utils");
            if (utilsType != null)
            {
                var fBuildings = AccessTools.DeclaredField(utilsType, "buildings");
                var fSelectedIdx = AccessTools.DeclaredField(utilsType, "selectedIndex");
                var fCachedTarget = AccessTools.DeclaredField(utilsType, "cachedTarget");
                var fCycling = AccessTools.DeclaredField(utilsType, "cycling");
                if (fBuildings != null) buildingsField = AccessTools.StaticFieldRefAccess<List<Thing>>(fBuildings);
                if (fSelectedIdx != null) selectedIndexField = AccessTools.StaticFieldRefAccess<int>(fSelectedIdx);
                if (fCachedTarget != null) cachedTargetField = AccessTools.StaticFieldRefAccess<Thing>(fCachedTarget);
                if (fCycling != null) cyclingField = AccessTools.StaticFieldRefAccess<bool>(fCycling);
            }

            var install2Type = AccessTools.TypeByName("BatchInstall.PatchDesignator_Install2");
            if (install2Type != null)
            {
                var preDesignate = AccessTools.DeclaredMethod(install2Type, "DesignateSingleCell");
                if (preDesignate != null)
                {
                    MpCompat.harmony.Patch(preDesignate,
                        prefix: new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipInMp)) { priority = Priority.First });
                    patched++;
                }

                var postDesignate = AccessTools.DeclaredMethod(install2Type, "DesignateSingleCellPostfix");
                if (postDesignate != null)
                {
                    MpCompat.harmony.Patch(postDesignate,
                        prefix: new HarmonyMethod(me, nameof(PreDesignateSingleCellPostfix)) { priority = Priority.First });
                    patched++;
                }
            }

            var playSettingsExpose = AccessTools.Method("BatchInstall.PatchPlaySettings:onExposeData");
            if (playSettingsExpose != null)
            {
                MpCompat.harmony.Patch(playSettingsExpose,
                    prefix: new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipInMp)) { priority = Priority.First });
                patched++;
            }

            var patchSelectorType = AccessTools.TypeByName("BatchInstall.PatchSelector");
            if (patchSelectorType != null)
            {
                var skipSync = new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipDuringSyncCommand)) { priority = Priority.First };
                foreach (var name in new[] { "Select", "Deselect", "ClearSelection" })
                {
                    var m = AccessTools.DeclaredMethod(patchSelectorType, name);
                    if (m != null)
                    {
                        MpCompat.harmony.Patch(m, prefix: skipSync);
                        patched++;
                    }
                }
            }

            Track2SMF.RegisterReset(ResetStatics);
            MpLifecycleBridge.SubscribeBeforeClearAll(ResetStatics);

            Log.Message($"[MPCompat] BatchInstall: patched {patched} targets (MP replay safety, issuer-only advance without SelectedUpdate, PlaySettings/Selector guards, static reset)");
        }

        private static bool PreDesignateSingleCellPostfix(Designator_Install __0, ref Rot4 __1)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (!MP.IsExecutingSyncCommandIssuedBySelf || buildingsField == null || selectedIndexField == null || cachedTargetField == null)
                return false;

            var buildings = buildingsField();
            if (buildings == null || buildings.Count < 2)
                return false;

            // Only advance if the just-installed thing still matches cachedTarget (prevents fast double-clicks within RTT from skipping an item).
            var currentCached = cachedTargetField();
            if (currentCached != null && __0 != null)
            {
                var installed = __0.MiniToInstallOrBuildingToReinstall;
                if (installed != null && !ReferenceEquals(installed, currentCached))
                    return false;
            }

            int count = buildings.Count;
            int startIdx = selectedIndexField();
            if (startIdx < 0 || startIdx >= count)
                startIdx = 0;

            bool cycling = cyclingField != null && cyclingField();
            int nextIdx = -1;
            Thing next = null;
            for (int step = 1; step <= count; step++)
            {
                int candidateIdx = startIdx + step;
                if (candidateIdx >= count)
                {
                    if (!cycling)
                        break;
                    candidateIdx %= count;
                }
                var candidate = buildings[candidateIdx];
                if (candidate != null && !candidate.Destroyed)
                {
                    nextIdx = candidateIdx;
                    next = candidate;
                    break;
                }
            }

            if (next == null)
            {
                selectedIndexField() = 0;
                Thing firstValid = null;
                for (int i = 0; i < count; i++)
                {
                    var b = buildings[i];
                    if (b != null && !b.Destroyed)
                    {
                        firstValid = b;
                        break;
                    }
                }
                cachedTargetField() = firstValid;
                return false;
            }

            selectedIndexField() = nextIdx;
            cachedTargetField() = next;

            var nextDes = InstallationDesignatorDatabase.DesignatorFor(next.def);
            if (nextDes != null)
            {
                Find.DesignatorManager?.Select(nextDes);
                var inner = next.GetInnerIfMinified();
                if (inner?.def != null && inner.def.rotatable)
                    nextDes.placingRot = __1;
                else
                    nextDes.placingRot = Rot4.North;
            }

            return false;
        }

        private static void ResetStatics()
        {
            try
            {
                buildingsField?.Invoke()?.Clear();
                if (cachedTargetField != null) cachedTargetField() = null;
                if (selectedIndexField != null) selectedIndexField() = 0;
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat] BatchInstall ResetStatics warning: " + ex.Message);
            }
        }
    }
}
