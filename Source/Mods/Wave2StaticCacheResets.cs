using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Wave 3A: Stale /joinpoint &amp; reload static cache resets verified by Agent 5 + Council.
    /// Lazy/transient caches register via Track2SMF.RegisterReset (ClearAllMapsAndWorld Postfix +
    /// Game.LoadGame Prefix + Game.InitNewGame Prefix). Non-lazy caches populated during world/pawn
    /// creation before Game.InitNewGame (StonebornMemoryGene) hook ONLY ClearAllMapsAndWorld + LoadGame.
    /// </summary>
    internal static class Wave2ResetUtil
    {
        internal const string Tag = "[MPCompat - Wave2Resets] ";

        internal static bool RegisterClearMethod(string label, string typeName, string methodName)
        {
            var t = AccessTools.TypeByName(typeName);
            var m = t == null ? null : AccessTools.DeclaredMethod(t, methodName, Type.EmptyTypes);
            if (m == null || !m.IsStatic) return false;
            Track2SMF.RegisterReset(() => m.Invoke(null, null));
            return true;
        }

        internal static bool RegisterCollectionClear(string label, string typeName, string fieldName)
        {
            var t = AccessTools.TypeByName(typeName);
            var f = t == null ? null : AccessTools.Field(t, fieldName);
            if (f == null || !f.IsStatic) return false;
            var clearM = f.FieldType.GetMethod("Clear", Type.EmptyTypes);
            if (clearM == null) return false;
            Track2SMF.RegisterReset(() =>
            {
                var val = f.GetValue(null);
                if (val != null) clearM.Invoke(val, null);
            });
            return true;
        }

        internal static bool RegisterFieldReset<T>(string label, string typeName, string fieldName, T value)
        {
            var t = AccessTools.TypeByName(typeName);
            var f = t == null ? null : AccessTools.Field(t, fieldName);
            if (f == null || !f.IsStatic || f.IsInitOnly) return false;
            Track2SMF.RegisterReset(() => f.SetValue(null, value));
            return true;
        }
    }

    // 1. K.PsiTech: SuppressionFieldAccessUtility.CachedManagers maps map.Index -> dead pre-reload SuppressionFieldManager forever!
    [MpCompatFor("k.psitech")]
    public class Wave2ResetPsiTech
    {
        public Wave2ResetPsiTech(ModContentPack mod)
        {
            if (Wave2ResetUtil.RegisterCollectionClear("PsiTech", "PsiTech.SuppressionField.SuppressionFieldAccessUtility", "CachedManagers"))
                Log.Message(Wave2ResetUtil.Tag + "PsiTech: registered CachedManagers reset.");
            else
                Log.Warning(Wave2ResetUtil.Tag + "PsiTech: SuppressionFieldAccessUtility.CachedManagers not found.");
        }
    }

    // 2. 7f.SecurityClearance: GameComponent_SecurityClearance.{pawnCache, doorCache} survive reload for up to 254 ticks.
    [MpCompatFor("7f.securityclearance")]
    public class Wave2ResetSecurityClearance
    {
        public Wave2ResetSecurityClearance(ModContentPack mod)
        {
            int n = 0;
            if (Wave2ResetUtil.RegisterCollectionClear("SecurityClearance", "SecurityClearance.GameComponent_SecurityClearance", "pawnCache")) n++;
            if (Wave2ResetUtil.RegisterCollectionClear("SecurityClearance", "SecurityClearance.GameComponent_SecurityClearance", "doorCache")) n++;
            Log.Message($"{Wave2ResetUtil.Tag}SecurityClearance: registered {n}/2 cache resets.");
        }
    }

    // 3. natsuki.manipulatorbeam: BeamConstructorClaimUtility.{claims, cellClaims} + BeamClaimUtility.{cachedMap, cachedStore}.
    [MpCompatFor("natsuki.manipulatorbeam")]
    public class Wave2ResetManipulatorBeam
    {
        public Wave2ResetManipulatorBeam(ModContentPack mod)
        {
            int n = 0;
            if (Wave2ResetUtil.RegisterClearMethod("ManipulatorBeam", "BeamConstructor.BeamConstructorClaimUtility", "Clear"))
                n += 2;
            else
            {
                if (Wave2ResetUtil.RegisterCollectionClear("ManipulatorBeam", "BeamConstructor.BeamConstructorClaimUtility", "claims")) n++;
                if (Wave2ResetUtil.RegisterCollectionClear("ManipulatorBeam", "BeamConstructor.BeamConstructorClaimUtility", "cellClaims")) n++;
            }
            if (Wave2ResetUtil.RegisterFieldReset<object>("ManipulatorBeam", "ManipulatorBeam.BeamClaimUtility", "cachedMap", null)) n++;
            if (Wave2ResetUtil.RegisterFieldReset<object>("ManipulatorBeam", "ManipulatorBeam.BeamClaimUtility", "cachedStore", null)) n++;
            if (Wave2ResetUtil.RegisterFieldReset("ManipulatorBeam", "BeamConstructor.BeamWakeManager", "lastWakeTick", int.MinValue)) n++;
            // Vlad List 2 Row 46: BeamCETurretUtility magazine refill debounce cache diverges between host and joiner
            if (Wave2ResetUtil.RegisterCollectionClear("ManipulatorBeam", "ManipulatorBeam.BeamCETurretUtility", "AmmoReloadDebounceByTurretId")) n++;
            if (Wave2ResetUtil.RegisterFieldReset("ManipulatorBeam", "ManipulatorBeam.BeamCETurretUtility", "nextAmmoReloadDebounceCleanupTick", 0)) n++;
            if (Wave2ResetUtil.RegisterFieldReset("ManipulatorBeam", "ManipulatorBeam.BeamCETurretUtility", "lastObservedDebounceTick", 0)) n++;

            // Vlad List 2 Row 81: BeamConstructorClaimUtility.ForceRelease / ForceReleaseCell called from prioritize float menu on clicker only
            int synced = 0;
            var mForceRel = AccessTools.DeclaredMethod("BeamConstructor.BeamConstructorClaimUtility:ForceRelease", new[] { typeof(Thing) });
            if (mForceRel != null) { MP.RegisterSyncMethod(mForceRel).CancelIfAnyArgNull(); synced++; }
            var mForceRelCell = AccessTools.DeclaredMethod("BeamConstructor.BeamConstructorClaimUtility:ForceReleaseCell", new[] { typeof(IntVec3), typeof(Map) });
            if (mForceRelCell != null) { MP.RegisterSyncMethod(mForceRelCell).CancelIfAnyArgNull(); synced++; }

            Log.Message($"{Wave2ResetUtil.Tag}ManipulatorBeam: registered {n}/8 static claim/cache resets and {synced}/2 ForceRelease syncs.");
        }
    }

    // 4. lee4733.tyranid: Tyranid_Mortar Biovore/Pyrovore + TyranidLowMobilityMinRangePatch static cooldown dicts.
    [MpCompatFor("lee4733.tyranid")]
    public class Wave2ResetTyranid
    {
        public Wave2ResetTyranid(ModContentPack mod)
        {
            int n = 0;
            if (Wave2ResetUtil.RegisterCollectionClear("Tyranid", "Tyranid_Mortar.JobGiver_BiovoreCastBombardAbility", "lastTargetBuildingIdByPawn")) n++;
            if (Wave2ResetUtil.RegisterCollectionClear("Tyranid", "Tyranid_Mortar.JobGiver_BiovoreCastBombardAbility", "lastTargetTickByPawn")) n++;
            if (Wave2ResetUtil.RegisterCollectionClear("Tyranid", "Tyranid_Mortar.JobGiver_PyrovoreCastBombardAbility", "lastTargetBuildingIdByPawn")) n++;
            if (Wave2ResetUtil.RegisterCollectionClear("Tyranid", "Tyranid_Mortar.JobGiver_PyrovoreCastBombardAbility", "lastTargetTickByPawn")) n++;
            if (Wave2ResetUtil.RegisterCollectionClear("Tyranid", "lee4733.tyranidmod.TyranidLowMobilityMinRangePatch", "MinRangeBlockedTickByPawn")) n++;
            Log.Message($"{Wave2ResetUtil.Tag}Tyranid: registered {n}/5 static cooldown dict resets.");
        }
    }

    // 5. toxicbuckle565.imperialknightsoftherim: LIK.ReactorBoost.cache survives /joinpoint reload.
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    public class Wave2ResetImperialKnights
    {
        public Wave2ResetImperialKnights(ModContentPack mod)
        {
            if (Wave2ResetUtil.RegisterCollectionClear("ImperialKnights", "LIK.ReactorBoost", "cache"))
                Log.Message(Wave2ResetUtil.Tag + "ImperialKnights: registered LIK.ReactorBoost.cache reset.");
            else
                Log.Warning(Wave2ResetUtil.Tag + "ImperialKnights: LIK.ReactorBoost.cache not found.");
        }
    }

    // 6. ninagoblin.alliesarehelpful: PawnTendAndRescuePatch static target/bed/enemy caches + AlliesAreHelpfulFull1127 per-map caches.
    [MpCompatFor("ninagoblin.alliesarehelpful")]
    public class Wave2ResetAlliesAreHelpful
    {
        public Wave2ResetAlliesAreHelpful(ModContentPack mod)
        {
            int n = 0;
            if (Wave2ResetUtil.RegisterClearMethod("AlliesAreHelpful", "PawnTendAndRescuePatch", "ClearCache")) n++;
            Track2SMF.RegisterReset(AlliesAreHelpfulFull1127.ResetPerMapCaches);
            n++;
            Log.Message($"{Wave2ResetUtil.Tag}AlliesAreHelpful: registered {n}/2 static cache resets.");
        }
    }

    // 7. thcon.cellcycleacceleration: AcceleratorAgeTracker.AgeModifierCache.cache.
    [MpCompatFor("thcon.cellcycleacceleration")]
    public class Wave2ResetCellCycleAcceleration
    {
        public Wave2ResetCellCycleAcceleration(ModContentPack mod)
        {
            if (Wave2ResetUtil.RegisterCollectionClear("CellCycleAcceleration", "AcceleratorAgeTracker.AgeModifierCache", "cache"))
                Log.Message(Wave2ResetUtil.Tag + "CellCycleAcceleration: registered AgeModifierCache.cache reset.");
            else
                Log.Warning(Wave2ResetUtil.Tag + "CellCycleAcceleration: AgeModifierCache.cache not found.");
        }
    }

    // 8. lunardawn.truenonsenescence: TrueNonSenescence.Cache.SenescenceCache.
    [MpCompatFor("lunardawn.truenonsenescence")]
    public class Wave2ResetTrueNonSenescence
    {
        public Wave2ResetTrueNonSenescence(ModContentPack mod)
        {
            if (Wave2ResetUtil.RegisterCollectionClear("TrueNonSenescence", "TrueNonSenescence.Cache", "SenescenceCache"))
                Log.Message(Wave2ResetUtil.Tag + "TrueNonSenescence: registered Cache.SenescenceCache reset.");
            else
                Log.Warning(Wave2ResetUtil.Tag + "TrueNonSenescence: Cache.SenescenceCache not found.");
        }
    }

    // 9. det.stoneborn: StonebornXenotype.StonebornMemoryGene.{SkillLossFactors, ThoughtDurationFactors}.
    //    CRITICAL: NOT lazy — populated during WorldGenerator & StartingPawnUtility PostAdd() BEFORE Game.InitNewGame().
    //    Therefore hook ONLY ClearAllMapsAndWorld (Postfix) + Game.LoadGame (Prefix), NEVER Game.InitNewGame Prefix!
    //    On LoadGame / /joinpoint, StonebornMemoryGene.ExposeData() repopulates both dicts during ResolveCrossRefs/PostLoadInit.
    [MpCompatFor("det.stoneborn")]
    public class Wave2ResetStoneborn
    {
        private static FieldInfo skillLossField;
        private static FieldInfo thoughtDurField;
        private static MethodInfo skillClearM;
        private static MethodInfo thoughtClearM;

        public Wave2ResetStoneborn(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("StonebornXenotype.StonebornMemoryGene");
                skillLossField = t == null ? null : AccessTools.Field(t, "SkillLossFactors");
                thoughtDurField = t == null ? null : AccessTools.Field(t, "ThoughtDurationFactors");
                skillClearM = skillLossField?.FieldType.GetMethod("Clear", Type.EmptyTypes);
                thoughtClearM = thoughtDurField?.FieldType.GetMethod("Clear", Type.EmptyTypes);
                if (skillLossField == null || thoughtDurField == null || skillClearM == null || thoughtClearM == null)
                {
                    Log.Warning(Wave2ResetUtil.Tag + "Stoneborn: StonebornMemoryGene static dicts not found.");
                    return;
                }

                var clearWorld = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                var loadGame = AccessTools.Method(typeof(Game), nameof(Game.LoadGame));
                if (clearWorld != null)
                    MpCompat.harmony.Patch(clearWorld, postfix: new HarmonyMethod(typeof(Wave2ResetStoneborn), nameof(ClearStonebornCaches)));
                if (loadGame != null)
                    MpCompat.harmony.Patch(loadGame, prefix: new HarmonyMethod(typeof(Wave2ResetStoneborn), nameof(ClearStonebornCaches)));
                Log.Message(Wave2ResetUtil.Tag + "Stoneborn: registered ClearAllMapsAndWorld + LoadGame (NewGame-safe) resets.");
            }
            catch (Exception ex)
            {
                Log.Error(Wave2ResetUtil.Tag + "Stoneborn reset setup failed: " + ex);
            }
        }

        internal static void ClearStonebornCaches()
        {
            var s = skillLossField?.GetValue(null);
            if (s != null) skillClearM?.Invoke(s, null);
            var th = thoughtDurField?.GetValue(null);
            if (th != null) thoughtClearM?.Invoke(th, null);
        }
    }

    // 10. regrowth.botr.core: ReGrowthCore.JoyGiver_Bathe.comfortCache.
    [MpCompatFor("regrowth.botr.core")]
    public class Wave2ResetReGrowthCore
    {
        public Wave2ResetReGrowthCore(ModContentPack mod)
        {
            if (Wave2ResetUtil.RegisterCollectionClear("ReGrowthCore", "ReGrowthCore.JoyGiver_Bathe", "comfortCache"))
                Log.Message(Wave2ResetUtil.Tag + "ReGrowthCore: registered JoyGiver_Bathe.comfortCache reset.");
            else
                Log.Warning(Wave2ResetUtil.Tag + "ReGrowthCore: JoyGiver_Bathe.comfortCache not found.");
        }
    }

    // 11. phonicmas.rimdark.mankindsfinest: Genes40k.CustodesRankUtility.{goodwillFactorCachedTick, cachedGoodwillFactor, redirectingDamage}.
    [MpCompatFor("phonicmas.rimdark.mankindsfinest")]
    public class Wave2ResetCustodesRank
    {
        public Wave2ResetCustodesRank(ModContentPack mod)
        {
            int n = 0;
            if (Wave2ResetUtil.RegisterFieldReset("MankindsFinest", "Genes40k.CustodesRankUtility", "goodwillFactorCachedTick", -1)) n++;
            if (Wave2ResetUtil.RegisterFieldReset("MankindsFinest", "Genes40k.CustodesRankUtility", "cachedGoodwillFactor", 1f)) n++;
            if (Wave2ResetUtil.RegisterFieldReset("MankindsFinest", "Genes40k.CustodesRankUtility", "redirectingDamage", false)) n++;
            Log.Message($"{Wave2ResetUtil.Tag}MankindsFinest: registered {n}/3 CustodesRankUtility resets.");
        }
    }

    // 12. biomesteam.coreframework: BiomesCore.CompPlantProximityExplosive.{_lastExplodedTick, _lastExplodedPlantedByMapFaction}.
    [MpCompatFor("biomesteam.coreframework")]
    public class Wave2ResetBiomesCore
    {
        public Wave2ResetBiomesCore(ModContentPack mod)
        {
            int n = 0;
            if (Wave2ResetUtil.RegisterFieldReset("BiomesCore", "BiomesCore.CompPlantProximityExplosive", "_lastExplodedTick", -1)) n++;
            if (Wave2ResetUtil.RegisterFieldReset("BiomesCore", "BiomesCore.CompPlantProximityExplosive", "_lastExplodedPlantedByMapFaction", false)) n++;
            Log.Message($"{Wave2ResetUtil.Tag}BiomesCore: registered {n}/2 CompPlantProximityExplosive resets.");
        }
    }
}
