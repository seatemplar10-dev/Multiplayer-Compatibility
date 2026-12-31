using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Ancot Library by Ancot (Milira Race's turrets and weapons are built on it)</summary>
/// <remarks>
/// 1.7 lab, FIXES row 145 (d143 colony audit gaps 4 and 6, plus the two latent Building_SpinTurretGun gizmos).
/// Building_SpinTurretGun derives from Building_Turret, not Building_TurretGun, so none of MP's own turret gizmo
/// registrations (SyncDelegates.cs: Building_TurretGun.GetGizmos 1 and 2, SyncMethods: ExtractShell) reach it.
/// Each registration is wrapped on its own so one missing lambda cannot take the others down.
/// </remarks>
[MpCompatFor("Ancot.AncotLibrary")]
public class AncotLibrary
{
    private static FieldInfo aerocraftFlightStateField;

    public AncotLibrary(ModContentPack mod)
    {
        // 1.7 lab, FIXES row 145: Building_SpinTurretGun.GetGizmos lambdas (iterator <GetGizmos>d__79, all on the building):
        //   0 = Extract shell action  -> ExtractShell(): GenPlace.TryPlaceThing(comp.RemoveShell(), Position, Map, Near ...).
        //       Writes saved state: takes the loaded shell out of the gun's CompChangeableProjectile and spawns it on the map.
        //       (Latent: needs CanExtractShell, i.e. a loaded CompChangeableProjectile; none of the Milira turret guns has one.)
        //   1 = Stop force attack action -> ResetForcedTarget(); PlayOneShotOnCamera(Tick_Low, null).
        //       Writes saved state: forcedTarget = Invalid, burstWarmupTicksLeft = 0, and TryStartShootSomething may pick a
        //       new target / start a burst. The camera sound is local and harmless. (Latent: needs a valid forcedTarget, which
        //       only the mannable "set force attack target" command can set; the Milira turret defs have no CompMannable.)
        //   2 = Hold fire toggle -> "holdFire = !holdFire; if (holdFire) ResetForcedTarget();" (a real gap in the gate save).
        //   3 = Command_Toggle.isActive (read only, not registered).
        TryRegister("Building_SpinTurretGun extract shell / stop force attack / hold fire",
            () => MpCompat.RegisterLambdaMethod("AncotLibrary.Building_SpinTurretGun", nameof(Building.GetGizmos), 0, 1, 2));

        // 1.7 lab, FIXES row 145: verb/mode switch button on a Milira ranged weapon (CompRangeWeaponVerbSwitch). Lambda 0 of
        // the GetWeaponGizmos iterator is the Command_Action.action: it flips 'switched', swaps the primary verb's verbProps,
        // refreshes the verbs and stops the wielder's jobs - all saved/simulated state. The target is the weapon's comp
        // (ThingComp sync worker, weapon found through the wielding pawn).
        TryRegister("CompRangeWeaponVerbSwitch verb switch button",
            () => MpCompat.RegisterLambdaMethod("AncotLibrary.CompRangeWeaponVerbSwitch", "GetWeaponGizmos", 0));

        // FIXES row 473 (26 Nov 2026): Building_Aerocraft.GetGizmos has three click lambdas, all instance methods of the building
        // (they capture only "this"), all writing sim state on the clicking PC only:
        //   take off (Command_Action)       -> FlightState = TakingOff, targetPosition, turningTick, RefuelableComp.ConsumeFuel,
        //                                      allowAutoRefuelCache = allowAutoRefuel, allowAutoRefuel = false
        //   land (Command_Land.action)      -> FlightState = Landing, landRotation, SetTargetDestination(pos)
        //   retarget (Command_Land right click on the map) -> SetTargetDestination(pos): targetPosition, targetDirection, turningTick
        // Tick() switches on FlightState, so one PC flies while the others stay grounded. Sync the three lambdas (args IntVec3 / Rot4).
        // A second take off / land command (two players clicked) is dropped when the state no longer allows it.
        if (LabOff.Row(473))
            Log.Message("[MPCompat - Ancot Library] row 473 switched off by the lab, aerocraft take off / land buttons not synced");
        else
            PatchAerocraftGizmos();

        // FIXES row 474 (27 Nov 2026): mod settings button "Apparel policy Generate" opens a FloatMenu (one entry per ApparelPolicyDef,
        // ApparelPolicyGenerator.ApparelPolicyMenu). The entry's click lambda runs ApparelPolicyGenerator.GenerateApparelPolicyFromDef(def):
        // outfitDatabase.MakeNewOutfit() (MP syncs that call and returns null on the clicking PC, so the label write throws),
        // filter edits, then GameComponent_AncotLibrary.raceApparelPolicy[def.race] = policy (saved state). Only the clicking PC ran it.
        // The per-def path reads no mod setting (apparelPolicy_GenerateAtStart is only read by the other overload), so the only argument
        // is the ApparelPolicyDef. The click sends one synced call; the lambda body then runs on every PC inside the command.
        if (LabOff.Row(474))
            Log.Message("[MPCompat - Ancot Library] row 474 switched off by the lab, apparel policy generate button not synced");
        else
            PatchApparelPolicyGenerate();
    }

    private static Type apparelPolicyClosureType;
    private static FieldInfo apparelPolicyDefField;
    private static MethodInfo apparelPolicyLambda;

    private static void PatchApparelPolicyGenerate()
    {
        try
        {
            var gen = AccessTools.TypeByName("AncotLibrary.ApparelPolicyGenerator");
            var closure = gen?.GetNestedTypes(AccessTools.all).FirstOrDefault(t => t.GetMethods(AccessTools.all).Any(m => m.Name.Contains("<ApparelPolicyMenu>b__")));
            var lambda = closure?.GetMethods(AccessTools.all).FirstOrDefault(m => m.Name.Contains("<ApparelPolicyMenu>b__") && !m.IsStatic && m.GetParameters().Length == 0);
            var defField = closure?.GetFields(AccessTools.all).FirstOrDefault(f => f.FieldType.Name == "ApparelPolicyDef");
            if (lambda == null || defField == null)
            {
                Log.Error("[MPCompat - Ancot Library] row 474: ApparelPolicyMenu click lambda not found, the apparel policy generate button can desync");
                return;
            }
            apparelPolicyClosureType = closure;
            apparelPolicyLambda = lambda;
            apparelPolicyDefField = defField;
            MP.RegisterSyncMethod(typeof(AncotLibrary), nameof(SyncedGenerateApparelPolicy));
            MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(AncotLibrary), nameof(PreGenerateApparelPolicy)));
            Log.Message("[MPCompat - Ancot Library] row 474: apparel policy generate button synced");
        }
        catch (Exception e)
        {
            Log.Error($"[MPCompat - Ancot Library] row 474: could not sync the apparel policy generate button: {e}");
        }
    }

    // The click: in multiplayer write nothing here, send the def; inside the command the original lambda body runs.
    private static bool PreGenerateApparelPolicy(object __instance)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
            return true;
        var def = apparelPolicyDefField.GetValue(__instance) as Def;
        if (def != null)
            SyncedGenerateApparelPolicy(def);
        return false;
    }

    // Runs on every PC: rebuild the click closure for this def and run the original lambda.
    private static void SyncedGenerateApparelPolicy(Def def)
    {
        if (def == null || apparelPolicyClosureType == null) return;
        var closure = Activator.CreateInstance(apparelPolicyClosureType);
        apparelPolicyDefField.SetValue(closure, def);
        apparelPolicyLambda.Invoke(closure, null);
    }

    private static void PatchAerocraftGizmos()
    {
        var type = AccessTools.TypeByName("AncotLibrary.Building_Aerocraft");
        aerocraftFlightStateField = type == null ? null : AccessTools.DeclaredField(type, "FlightState");
        var lambdas = type == null
            ? new List<MethodInfo>()
            : AccessTools.GetDeclaredMethods(type).Where(m => m.Name.StartsWith("<GetGizmos>b__") && !m.IsStatic && m.ReturnType == typeof(void)).ToList();
        var takeOff = lambdas.FirstOrDefault(m => ParamsAre(m) && UsesMember(m, "FlightState") && UsesMember(m, "allowAutoRefuelCache"));
        var land = lambdas.FirstOrDefault(m => ParamsAre(m, typeof(IntVec3), typeof(Rot4)) && UsesMember(m, "FlightState") && UsesMember(m, "landRotation"));
        var retarget = lambdas.FirstOrDefault(m => ParamsAre(m, typeof(IntVec3)) && UsesMember(m, "SetTargetDestination"));

        int synced = 0;
        foreach (var (method, what, guard) in new[] { (takeOff, "take off", nameof(PreSyncedTakeOff)), (land, "land", nameof(PreSyncedLand)), (retarget, "retarget", null) })
        {
            if (method == null || aerocraftFlightStateField == null)
            {
                Log.Error($"[MPCompat - Ancot Library] row 473: Building_Aerocraft {what} gizmo lambda not found, that button can desync");
                continue;
            }
            try
            {
                MP.RegisterSyncMethod(method);
                if (guard != null)
                    MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(AncotLibrary), guard));
                synced++;
            }
            catch (Exception e)
            {
                Log.Error($"[MPCompat - Ancot Library] row 473: could not sync Building_Aerocraft {what}: {e}");
            }
        }
        Log.Message($"[MPCompat - Ancot Library] row 473: {synced} of 3 aerocraft take off / land / retarget lambdas synced");

        // V4 P0-3: AncotLibrary.Designator_Land has no parameterless ctor and no SyncWorker, so MP17's
        // DesignatorPatches.DesignateSingleCell (Priority.First + 1) intercepts before action?.Invoke
        // and throws MissingMethodException on deserialization, making the synced land lambda unreachable.
        // Run action?.Invoke directly in UI at Priority.First + 2 so Row 473's synced land lambda executes cleanly.
        var tDesigLand = AccessTools.TypeByName("AncotLibrary.Designator_Land");
        if (tDesigLand != null)
        {
            fDesigLandAction = AccessTools.Field(tDesigLand, "action");
            fDesigLandRot = AccessTools.Field(tDesigLand, "placingRot");
            var mDesigSingle = AccessTools.DeclaredMethod(tDesigLand, "DesignateSingleCell", new[] { typeof(IntVec3) });
            if (fDesigLandAction != null && fDesigLandRot != null && mDesigSingle != null)
            {
                MpCompat.harmony.Patch(mDesigSingle,
                    prefix: new HarmonyMethod(typeof(AncotLibrary), nameof(PreDesignatorLandSingleCell)) { priority = Priority.First + 2 });
                Log.Message("[MPCompat - Ancot Library] V4 P0-3: patched Designator_Land.DesignateSingleCell bypass to invoke synced land action.");
            }
        }
    }

    private static FieldInfo fDesigLandAction, fDesigLandRot;

    private static bool PreDesignatorLandSingleCell(object __instance, IntVec3 c)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
        var act = fDesigLandAction?.GetValue(__instance) as Action<IntVec3, Rot4>;
        var rot = fDesigLandRot != null ? (Rot4)fDesigLandRot.GetValue(__instance) : Rot4.North;
        act?.Invoke(c, rot);
        Find.DesignatorManager?.Deselect();
        return false;
    }

    private static string FlightStateOf(object aerocraft) => aerocraftFlightStateField.GetValue(aerocraft)?.ToString();

    // Runs before the lambda body. Only acts inside the synced command: a second take off for a craft already off the ground is dropped.
    private static bool PreSyncedTakeOff(object __instance)
        => !(MP.IsInMultiplayer && MP.IsExecutingSyncCommand) || FlightStateOf(__instance) == "Grounded";

    // The land button is only shown when flying / taking off: drop a land command once the craft is landing or grounded.
    private static bool PreSyncedLand(object __instance)
    {
        if (!(MP.IsInMultiplayer && MP.IsExecutingSyncCommand))
            return true;
        var state = FlightStateOf(__instance);
        return state != "Grounded" && state != "Landing";
    }

    private static bool ParamsAre(MethodInfo method, params Type[] types)
    {
        var ps = method.GetParameters();
        return ps.Length == types.Length && ps.Select(p => p.ParameterType).SequenceEqual(types);
    }

    // true when the method's IL stores the named field (stfld) or calls the named method (call / callvirt)
    private static bool UsesMember(MethodInfo method, string member)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il == null) return false;
        for (int i = 0; i < il.Length - 4; i++)
        {
            if (il[i] != 0x7D && il[i] != 0x28 && il[i] != 0x6F) continue; // stfld, call, callvirt
            try
            {
                if (method.Module.ResolveMember(BitConverter.ToInt32(il, i + 1))?.Name == member)
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static void TryRegister(string what, Action register)
    {
        try
        {
            register();
        }
        catch (Exception e)
        {
            Log.Error($"MPCompat :: Ancot Library: could not sync {what} (FIXES row 145): {e}");
        }
    }
}
