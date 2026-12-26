using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Fortifications - Industrial by AobaKuma</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2561619583"/>
[MpCompatFor("Aoba.Fortress.Industrial")]
public class FortificationsIndustrial
{
    public FortificationsIndustrial(ModContentPack mod)
    {
        if (AccessTools.TypeByName("AOBAUtilities.CompFlecker") == null
            && AccessTools.TypeByName("Fortification.CompCastFlecker") == null
            && AccessTools.TypeByName("Fortification.Building_TurretCapacity") == null)
        {
            Log.Message("[MPCompat] Fortifications - Industrial: no assemblies on this version, code moved to AOBA.Framework");
            return;
        }

        LongEventHandler.ExecuteWhenFinished(LatePatch);

        #region AOBAUtilities

        // Seem like it may be used at some point in a different mod. I could not find another one using this, but
        // if that ever happens - this should be extracted into a separate patch (with additional check to apply once).

        // RNG
        if (AccessTools.TypeByName("AOBAUtilities.CompFlecker") != null)
            PatchingUtilities.PatchPushPopRand("AOBAUtilities.CompFlecker:CompTick");

        // Dev gizmos
        if (AccessTools.TypeByName("AOBAUtilities.CompFueledSpawner") != null)
            MpCompat.RegisterLambdaMethod("AOBAUtilities.CompFueledSpawner", nameof(ThingComp.CompGetGizmosExtra), 0).SetDebugOnly();

        #endregion
    }

    private static void LatePatch()
    {
        #region Fortifications - Industrial

        // RNG
        if (AccessTools.TypeByName("Fortification.CompCastFlecker") != null)
        {
            PatchingUtilities.PatchPushPopRand("Fortification.CompCastFlecker:BurstFleck");
            PatchingUtilities.PatchUnityRand("Fortification.CompCastFlecker:DrawPos");
        }

        // Gizmos
        {
            // Make all pawns leave a building (bunker)
            var getOut = AccessTools.DeclaredMethod("Fortification.Building_TurretCapacity:GetOut");
            if (getOut != null)
                MP.RegisterSyncMethod(getOut);
            // (Dev) trigger countdown
            if (AccessTools.TypeByName("Fortification.CompExplosiveWithComposite") != null)
                MpCompat.RegisterLambdaMethod("Fortification.CompExplosiveWithComposite", nameof(ThingComp.CompGetGizmosExtra), 0).SetDebugOnly();
            // Deploy minified thing, called from a 2 places
            var deploy = AccessTools.DeclaredMethod("Fortification.MinifiedThingDeployable:Deploy");
            if (deploy != null)
                MP.RegisterSyncMethod(deploy);
        }

        #endregion

        #region Combat Extended

        // May not be active so patches check for non-null method/type
        // Gizmos
        {
            // Make all pawns leave a building (bunker)
            var method = AccessTools.DeclaredMethod("Fortification.Building_TurretCapacityCE:GetOut");
            if (method != null)
                MP.RegisterSyncMethod(method);

            var type = AccessTools.TypeByName("Fortification.CompExplosiveWithCompositeCE");
            // (Dev) trigger countdown
            if (type != null)
                MP.RegisterSyncDelegateLambda(type, nameof(ThingComp.CompGetGizmosExtra), 0).SetDebugOnly();
        }

        #endregion
    }
}