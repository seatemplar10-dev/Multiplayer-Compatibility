using System;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Ideology Expanded - Memes and Structures by Oskar Potocki, Sarg Bjornson, Chowder</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaIdeologyExpanded-Memes"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2636329500"/>
    [MpCompatFor("VanillaExpanded.VMemesE")]
    internal class VanillaIdeologyMemes
    {
        private static Type disableFirstDefeatThoughtType;
        private static bool curveGuardInstalled;
        private static List<CurvePoint> pristineBuildingPoints;
        private static List<CurvePoint> pristineRelicPoints;

        private struct CurveBackup
        {
            public List<CurvePoint> building;
            public List<CurvePoint> relic;
        }
        
        public VanillaIdeologyMemes(ModContentPack mod)
        {
            InstallPreceptCurveGuard();
            // RNG
            {
                var methods = new[]
                {
                    // Commented out the ones that use seeded random, as they should be fine
                    // If not, then uncommenting those lines should fix it
                    "VanillaMemesExpanded.CompAbilityHarvestBodyParts:Apply",
                    //"VanillaMemesExpanded.VanillaMemesExpanded_GameConditionManager_RegisterCondition_Patch:SendRandomMood",
                    //"VanillaMemesExpanded.VanillaMemesExpanded_GameCondition_Aurora_Init_Patch:SendRandomMood",
                    //"VanillaMemesExpanded.RitualOutcomeEffectWorker_DivineStars:Apply",
                    "VanillaMemesExpanded.RitualOutcomeEffectWorker_ViolentConversion:Apply",
                };

                PatchingUtilities.PatchSystemRand(methods, false);
            }

            // Gizmos
            {
                var type = AccessTools.TypeByName("VanillaMemesExpanded.CompDeconstructJunk");

                MP.RegisterSyncMethod(type, "SetObjectForDeconstruction");
                MP.RegisterSyncMethod(type, "CancelObjectForDeconstruction");
            }

            // Gamplay logic during UI code
            {
                // Hediffs added in MoodOffset, can be called during alert updates (not synced)
                disableFirstDefeatThoughtType = AccessTools.TypeByName("VanillaMemesExpanded.Thought_DisableFirstDefeatThought");
                if (disableFirstDefeatThoughtType != null)
                    PatchingUtilities.PatchTryGainMemory(TryGainDisableFirstDefeatThought);
                else
                    Log.Error("Trying to patch `VanillaMemesExpanded.Thought_DisableFirstDefeatThought`, but the type is null. Did it get moved, renamed, or removed?");
            }

            // Patched sync methods
            {
                // Resets timer for the last time a settlement was abandoned. If called before syncing it
                // will cause pawns to temporarily lose specific thoughts related to them for the player syncing.
                PatchingUtilities.PatchCancelInInterface("VanillaMemesExpanded.VanillaMemesExpanded_SettlementAbandonUtility_Abandon_Patch:SetAbandonedTimeToZero");
            }
        }

        private static bool TryGainDisableFirstDefeatThought(Thought_Memory thought)
        {
            if (!disableFirstDefeatThoughtType.IsInstanceOfType(thought))
                return false;

            thought.MoodOffset();
            return true;
        }

        // Row 591 (Desync #3 203671): VME/AlphaMemes mutate IdeoBuilding/IdeoRelic preceptInstanceCountCurve
        // from local mod settings. In MP, runtime AI ideos use vanilla relic/building curves (deterministic
        // across all PCs); local VME UI caps are restored in Finalizer, and SP is 100% untouched.
        internal static void InstallPreceptCurveGuard()
        {
            if (curveGuardInstalled)
                return;
            curveGuardInstalled = true;

            try
            {
                var addSpecial = AccessTools.DeclaredMethod(
                    typeof(IdeoFoundation),
                    "AddSpecialPrecepts",
                    [typeof(IdeoGenerationParms), typeof(List<PreceptDef>)]);
                var genClassic = AccessTools.DeclaredMethod(
                    typeof(IdeoGenerator),
                    nameof(IdeoGenerator.GenerateClassicIdeo),
                    [typeof(CultureDef), typeof(IdeoGenerationParms), typeof(bool)]);

                if (addSpecial != null)
                {
                    MpCompat.harmony.Patch(
                        addSpecial,
                        prefix: new HarmonyMethod(typeof(VanillaIdeologyMemes), nameof(PrePreceptCurveGuard)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(VanillaIdeologyMemes), nameof(FinPreceptCurveGuard)) { priority = Priority.Last });
                }
                else
                {
                    Log.Error("[MPCompat - VanillaIdeologyMemes] row 591: IdeoFoundation.AddSpecialPrecepts not found.");
                }

                if (genClassic != null)
                {
                    MpCompat.harmony.Patch(
                        genClassic,
                        prefix: new HarmonyMethod(typeof(VanillaIdeologyMemes), nameof(PrePreceptCurveGuard)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(VanillaIdeologyMemes), nameof(FinPreceptCurveGuard)) { priority = Priority.Last });
                }
                else
                {
                    Log.Error("[MPCompat - VanillaIdeologyMemes] row 591: IdeoGenerator.GenerateClassicIdeo not found.");
                }

                LongEventHandler.ExecuteWhenFinished(SnapshotPristinePreceptCurves);
            }
            catch (Exception e)
            {
                Log.Error($"[MPCompat - VanillaIdeologyMemes] row 591: failed to install precept-count curve guard: {e}");
            }
        }

        private static void SnapshotPristinePreceptCurves()
        {
            if (!ModsConfig.IdeologyActive)
                return;

            var buildingPts = DefDatabase<PreceptDef>.GetNamedSilentFail("IdeoBuilding")?.preceptInstanceCountCurve?.Points;
            if (buildingPts != null && buildingPts.Count > 0)
                pristineBuildingPoints = new List<CurvePoint>(buildingPts);

            var relicPts = DefDatabase<PreceptDef>.GetNamedSilentFail("IdeoRelic")?.preceptInstanceCountCurve?.Points;
            if (relicPts != null && relicPts.Count > 0)
                pristineRelicPoints = new List<CurvePoint>(relicPts);
        }

        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        private static void PrePreceptCurveGuard(ref CurveBackup __state)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(591))
                return;

            var buildingPts = DefDatabase<PreceptDef>.GetNamedSilentFail("IdeoBuilding")?.preceptInstanceCountCurve?.Points;
            if (buildingPts != null && buildingPts.Count > 0 && pristineBuildingPoints != null && pristineBuildingPoints.Count > 0)
            {
                __state.building = new List<CurvePoint>(buildingPts);
                buildingPts.Clear();
                buildingPts.AddRange(pristineBuildingPoints);
            }

            var relicPts = DefDatabase<PreceptDef>.GetNamedSilentFail("IdeoRelic")?.preceptInstanceCountCurve?.Points;
            if (relicPts != null && relicPts.Count > 0 && pristineRelicPoints != null && pristineRelicPoints.Count > 0)
            {
                __state.relic = new List<CurvePoint>(relicPts);
                relicPts.Clear();
                relicPts.AddRange(pristineRelicPoints);
            }
        }

        [HarmonyFinalizer, HarmonyPriority(Priority.Last)]
        private static void FinPreceptCurveGuard(CurveBackup __state)
        {
            if (__state.building != null)
            {
                var buildingPts = DefDatabase<PreceptDef>.GetNamedSilentFail("IdeoBuilding")?.preceptInstanceCountCurve?.Points;
                if (buildingPts != null)
                {
                    buildingPts.Clear();
                    buildingPts.AddRange(__state.building);
                }
            }

            if (__state.relic != null)
            {
                var relicPts = DefDatabase<PreceptDef>.GetNamedSilentFail("IdeoRelic")?.preceptInstanceCountCurve?.Points;
                if (relicPts != null)
                {
                    relicPts.Clear();
                    relicPts.AddRange(__state.relic);
                }
            }
        }
    }
}