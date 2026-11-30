using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Biomes! Core by The Biomes Mod Team</summary>
    /// <see href="https://github.com/biomes-team/BiomesCore"/>
    /// <see href="https://steamcommunity.com/workshop/filedetails/?id=2038000893"/>
    [MpCompatFor("BiomesTeam.BiomesCore")]
    [MpCompatFor("biomesteam.coreframework")]
    public class BiomesCore
    {
        public BiomesCore(ModContentPack mod)
        {
            // FULL1127 KE: JobGiver_StealPlayerFood.NearestFoodToSteal (Find.CurrentMap -> pawn.Map)
            FullKE.PatchCurrentMap("Biomes! Core", new[] { "BiomesCore.JobGiver_StealPlayerFood:NearestFoodToSteal" });

            // Gizmos (only dev mode gizmos)
            {
                var typeNames = new[]
                {
                    "BiomesCore.CompHarvestAnimalProduct",

                    "BiomesCore.ThingComponents.CompAnimalsAroundThing",
                    "BiomesCore.ThingComponents.CompAnimalThingSpawner",
                };

                foreach (var type in typeNames)
                {
                    if (AccessTools.TypeByName(type) != null)
                        MpCompat.RegisterLambdaMethod(type, nameof(ThingComp.CompGetGizmosExtra), 0).SetDebugOnly();
                }

                var methodNames = new[]
                {
                    "BiomesCore.CompCleanFilthAround:ClearFilth",
                    "BiomesCore.CompPlantPolluteOverTime:Pollute",
                    "BiomesCore.CompPlantProximityExplosive:Detonate",
                };

                foreach (var method in methodNames)
                {
                    var m = AccessTools.DeclaredMethod(method);
                    if (m != null)
                        MP.RegisterSyncMethod(m).SetDebugOnly();
                }
            }

            // Current map usage (removed in newer biomesteam.coreframework builds — guard missing methods)
            {
                PatchingUtilities.ReplaceCurrentMapUsage("BiomesCore.GameCondition_Earthquake:GameConditionTick", logIfMissingMethod: false);
                PatchingUtilities.ReplaceCurrentMapUsage("BiomesCore.IncidentWorker_Earthquake:TryExecuteWorker", logIfMissingMethod: false);
            }

            // RNG + GenView.ShouldSpawnMotesAt
            {
                var valleyPostfix = AccessTools.DeclaredMethod("BiomesCore.GenSteps.ValleyPatch:Postfix");
                if (valleyPostfix != null)
                {
                    // Two 'new Random()' calls, one is never used
                    PatchingUtilities.PatchSystemRand(valleyPostfix, false);
                }

                var throwPoisonSmoke = AccessTools.DeclaredMethod("BiomesCore.CompPlantReleaseSpore:ThrowPoisonSmoke");
                if (throwPoisonSmoke != null)
                    PatchingUtilities.PatchPushPopRand(throwPoisonSmoke);
            }
        }
    }
}