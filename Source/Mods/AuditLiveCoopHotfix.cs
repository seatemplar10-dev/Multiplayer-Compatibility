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
    /// 1. ByteReader string cap: FactionCreator.SendPawnAnySize only chunks XML > 65023 bytes,
    ///    so a 41,836-byte modded starting pawn hits ByteReader.ReadStringNullable's default 32767 cap
    ///    and throws ReaderException ("String too long (41836>32767)"), aborting joiner settle.
    ///    Raising default maxLen 32767 -> 262144 lets oversized synced pawn/scenario strings deserialize cleanly.
    /// 2. Progression: Scenarios (ferny.progressionscenarios): bypass single-era filter on
    ///    Page_SelectScenario_Multifaction or when selectedLevel == TechLevel.Undefined.
    /// 3. Progression: Storytellers (ferny.progressionstorytellers): guard PageUtility_StitchedPages_Patch.Prefix
    ///    when Page_SelectStoryteller is absent (multifaction Settle) so RemoveAt(-1) never throws.
    /// 4. UI Rethemed Main Bar (LazyFridayStudio.UIRethemed.MainBar): force BarItems.Speed (0x10) ModeOf to
    ///    ItemMode.Vanilla (1) in MP so vanilla TimeControls handles pause/speed instead of stalled themed bar.
    /// 5. As above, So below II (astryl.asabovesobelow2): early patch routing ABColumnNetworks.GiveCarrierShortHash
    ///    through Verse.ShortHashGiver.GiveShortHash + takenHashesPerDeftype to avoid unregistered ThingDef hash collisions.
    /// 6. Integrated Implants (lts.I / rimworld.LTS.implants): null-guard and bypass stale 300-tick
    ///    CachedPawnHasTailHediff in LTS_Implants.Gene_Active_Patch.GetPawnHasTailHediff.
    /// 7. C13 same-mod-prefix gaps: guard MountPassengers.Patch_PawnDraftController_SetDrafted.Postfix and
    ///    BatchInstall.PatchDesignator_Install2.DesignateSingleCellPostfix in MP outside sync replay.
    /// </summary>
    public static class AuditLiveCoopHotfix
    {
        private const int DefaultMpMaxStringLen = 32767;
        private const int ExpandedMaxStringLen = 262144;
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

        public static void Install(Harmony harmony)
        {
            try
            {
                var readerType = AccessTools.TypeByName("Multiplayer.Common.ByteReader");
                if (readerType == null)
                {
                    Log.Warning("[MPCompat] LiveCoopHotfix: Multiplayer.Common.ByteReader not found");
                    return;
                }

                var bump = new HarmonyMethod(typeof(AuditLiveCoopHotfix), nameof(BumpDefaultMaxLen));
                int patched = 0;

                var readNullable = AccessTools.DeclaredMethod(readerType, "ReadStringNullable", new[] { typeof(int) });
                if (readNullable != null)
                {
                    harmony.Patch(readNullable, prefix: bump);
                    patched++;
                }

                var readString = AccessTools.DeclaredMethod(readerType, "ReadString", new[] { typeof(int) });
                if (readString != null)
                {
                    harmony.Patch(readString, prefix: bump);
                    patched++;
                }

                Log.Message($"[MPCompat] LiveCoopHotfix: ByteReader default string cap bumped 32767 -> {ExpandedMaxStringLen} ({patched} methods)");
            }
            catch (Exception e)
            {
                Log.Warning("[MPCompat] LiveCoopHotfix ByteReader patch failed: " + e.Message);
            }
        }

        private static void BumpDefaultMaxLen(ref int maxLen)
        {
            if (maxLen == DefaultMpMaxStringLen)
                maxLen = ExpandedMaxStringLen;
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

        public UIRethemedMainBarCompat(ModContentPack mod)
        {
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
                postfix: new HarmonyMethod(typeof(UIRethemedMainBarCompat), nameof(PostModeOf)));
            Log.Message("[MPCompat] UIRethemedMainBar: Speed bar forced to ItemMode.Vanilla in Multiplayer");
        }

        private static void PostModeOf(Enum item, ref object __result)
        {
            if (MP.IsInMultiplayer && Convert.ToInt32(item) == 0x10 && vanillaMode != null)
                __result = vanillaMode;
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
    }

    [MpCompatFor("font.mountpassengers")]
    public class MountPassengersDraftPostfixCompat
    {
        public MountPassengersDraftPostfixCompat(ModContentPack mod)
        {
            var postfix = AccessTools.Method("MountPassengers.Patch_PawnDraftController_SetDrafted:Postfix");
            if (postfix == null)
            {
                Log.Warning("[MPCompat] MountPassengers: Patch_PawnDraftController_SetDrafted.Postfix not found");
                return;
            }

            MpCompat.harmony.Patch(postfix,
                prefix: new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipOutsideSyncCommand)) { priority = Priority.First });
            Log.Message("[MPCompat] MountPassengers: guarded SetDrafted.Postfix outside sync replay");
        }
    }

    [MpCompatFor("HellRevenger.BatchInstall")]
    public class BatchInstallPostfixCompat
    {
        public BatchInstallPostfixCompat(ModContentPack mod)
        {
            var postfix = AccessTools.Method("BatchInstall.PatchDesignator_Install2:DesignateSingleCellPostfix");
            if (postfix == null)
            {
                Log.Warning("[MPCompat] BatchInstall: PatchDesignator_Install2.DesignateSingleCellPostfix not found");
                return;
            }

            MpCompat.harmony.Patch(postfix,
                prefix: new HarmonyMethod(typeof(AuditSyncOnlyPostfixGuard), nameof(AuditSyncOnlyPostfixGuard.SkipOutsideSyncCommand)) { priority = Priority.First });
            Log.Message("[MPCompat] BatchInstall: guarded DesignateSingleCellPostfix outside sync replay");
        }
    }
}
