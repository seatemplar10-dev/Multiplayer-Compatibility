using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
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
        private static FieldInfo fButcherKindCount, fButcherWildness, fButcherCheckTemp, fButcherEff;
        private static MethodInfo mButcherSelectionChance, mButcherAcceptableTemp, mStockGenRandomCountOf;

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

            // Wave 2B: ButcheredPrey.GenerateThings deterministic sort of HashSet<PawnKindDef> by defName
            var butcherT = AccessTools.TypeByName("BiomesCore.StockGenerators.ButcheredPrey");
            var utilT = AccessTools.TypeByName("BiomesCore.StockGenerators.Util");
            if (butcherT != null && utilT != null)
            {
                fButcherKindCount       = AccessTools.Field(butcherT, "kindCountRange");
                fButcherWildness        = AccessTools.Field(butcherT, "wildnessRange");
                fButcherCheckTemp       = AccessTools.Field(butcherT, "checkTemperature");
                fButcherEff             = AccessTools.Field(butcherT, "butcheringEfficiency");
                mButcherSelectionChance = AccessTools.DeclaredMethod(butcherT, "SelectionChance", new[] { typeof(PawnKindDef), typeof(BiomeDef) });
                mButcherAcceptableTemp  = AccessTools.DeclaredMethod(utilT, "AcceptableTemperature", new[] { typeof(PawnKindDef), typeof(int) });
                mStockGenRandomCountOf  = AccessTools.Method(typeof(StockGenerator), "RandomCountOf", new[] { typeof(ThingDef) });
                var genM = AccessTools.DeclaredMethod(butcherT, "GenerateThings", new[] { typeof(PlanetTile), typeof(Faction) });
                if (genM != null && fButcherKindCount != null && fButcherWildness != null && fButcherCheckTemp != null
                    && fButcherEff != null && mButcherSelectionChance != null && mButcherAcceptableTemp != null && mStockGenRandomCountOf != null)
                {
                    Track2SMF.Patch(genM, typeof(BiomesCore), prefix: nameof(PreButcheredPreyGenerateThings),
                        prefixPriority: Priority.First, label: "BiomesCore ButcheredPrey.GenerateThings");
                }
            }
        }

        private static bool PreButcheredPreyGenerateThings(StockGenerator __instance, PlanetTile forTile, Faction faction, ref IEnumerable<Thing> __result)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            __result = GenerateThingsDeterministic(__instance, forTile, faction);
            return false;
        }

        private static IEnumerable<Thing> GenerateThingsDeterministic(StockGenerator gen, PlanetTile forTile, Faction faction)
        {
            if (forTile == PlanetTile.Invalid) yield break;
            var biome = Find.World.grid.Surface[forTile].PrimaryBiome;
            var wildRange = (FloatRange)fButcherWildness.GetValue(gen);
            bool checkTemp = (bool)fButcherCheckTemp.GetValue(gen);
            var kindRange = (IntRange)fButcherKindCount.GetValue(gen);
            float eff = (float)fButcherEff.GetValue(gen);

            var candidates = biome.AllWildAnimals
                .Where(def => def.RaceProps.Animal
                    && wildRange.Includes(def.race.GetStatValueAbstract(StatDefOf.Wildness))
                    && (!checkTemp || (bool)mButcherAcceptableTemp.Invoke(null, new object[] { def, (int)forTile })))
                .ToList();
            int num = Math.Min(kindRange.RandomInRange, candidates.Count);
            if (num <= 0) yield break;

            var chosen = new HashSet<PawnKindDef>();
            while (chosen.Count < num)
            {
                candidates.TryRandomElementByWeight(def => (float)mButcherSelectionChance.Invoke(null, new object[] { def, biome }), out var result);
                chosen.Add(result);
            }

            foreach (var pawnKindDef in chosen.OrderBy(k => k?.defName, StringComparer.Ordinal))
            {
                int animalCount = (int)mStockGenRandomCountOf.Invoke(gen, new object[] { pawnKindDef.race });
                var meatDef = pawnKindDef.RaceProps.meatDef;
                if (meatDef != null && meatDef.tradeability.TraderCanSell())
                {
                    float meatAmt = AnimalProductionUtility.AdultMeatAmount(pawnKindDef.race) * animalCount * eff;
                    foreach (var item in StockGeneratorUtility.TryMakeForStock(meatDef, (int)meatAmt, faction))
                        yield return item;
                }
                var leatherDef = pawnKindDef.RaceProps.leatherDef;
                if (leatherDef != null && leatherDef.tradeability.TraderCanSell())
                {
                    float leatherAmt = AnimalProductionUtility.AdultLeatherAmount(pawnKindDef.race) * animalCount * eff;
                    foreach (var item in StockGeneratorUtility.TryMakeForStock(leatherDef, (int)leatherAmt, faction))
                        yield return item;
                }
                if (pawnKindDef.race.butcherProducts != null)
                {
                    foreach (var bp in pawnKindDef.race.butcherProducts)
                    {
                        if (!bp.thingDef.tradeability.TraderCanSell()) continue;
                        float prodAmt = bp.count * eff;
                        foreach (var item in StockGeneratorUtility.TryMakeForStock(bp.thingDef, (int)prodAmt, faction))
                            yield return item;
                    }
                }
                var lifeStage = pawnKindDef.lifeStages.Count == 0 ? null : pawnKindDef.lifeStages[pawnKindDef.lifeStages.Count - 1];
                if (lifeStage?.butcherBodyPart == null || !lifeStage.butcherBodyPart.thing.tradeability.TraderCanSell())
                    continue;
                var gender = (Gender)(((int?)pawnKindDef.fixedGender) ?? (pawnKindDef.RaceProps.hasGenders ? (!(Rand.Value >= 0.5) ? 1 : 2) : 0));
                if (gender != Gender.None && (gender != Gender.Male || !lifeStage.butcherBodyPart.allowMale) && (gender != Gender.Female || !lifeStage.butcherBodyPart.allowFemale))
                    continue;
                foreach (var item in StockGeneratorUtility.TryMakeForStock(lifeStage.butcherBodyPart.thing, 1, faction))
                    yield return item;
            }
        }
    }
}