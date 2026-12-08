using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>VPE - Deadlife: Deadlife_RemoveSgamblerFaction deletes AlliedShamblers directly from allFactions on every Game.LoadGame, leaving 99 dangling Faction references and mutating allFactions on MP join-point loads.</summary>
    [MpCompatFor("VPE.Deadlife.Sentinel")]
    internal class FullCustB1VpeDeadlife
    {
        public FullCustB1VpeDeadlife(ModContentPack mod)
        {
            var m = AccessTools.Method("VPE_Deadlife.Deadlife_RemoveSgamblerFaction:Postfix");
            if (m != null)
            {
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(FullCustB1VpeDeadlife), nameof(SkipInMp)));
                Log.Message("[MPCompat - FULL1127 B1] VPE.Deadlife.Sentinel: skipped Deadlife_RemoveSgamblerFaction on MP Game.LoadGame");
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }

    /// <summary>Medieval Overhaul: fuel and stew pot ITabs, RefuelableMapComponent custom-refuel registration fix, and refuelable/slop pot gizmo sync.</summary>
    [MpCompatFor("dankpyon.medieval.overhaul")]
    internal class FullCustB1MedievalOverhaul
    {
        private static FieldInfo fRefuelableCustomThing;
        private static FieldInfo fRetrieveParent, fRetrieveSize;
        private static FieldInfo fSlopJobStarted, fSlopActiveJob, fSlopJobPawn;
        private static FieldInfo fDispenseSlopDef;
        private static MethodInfo mFindBestHauler;

        public FullCustB1MedievalOverhaul(ModContentPack mod)
        {
            foreach (var name in new[] { "MedievalOverhaul.ITab_Fuel", "MedievalOverhaul.ITab_StewPot" })
            {
                var type = AccessTools.TypeByName(name);
                MpCompat.harmony.Patch(AccessTools.Method(type, "FillTab"),
                    prefix: new HarmonyMethod(typeof(FullCustB1MedievalOverhaul), nameof(PreFillTab)),
                    postfix: new HarmonyMethod(typeof(FullCustB1MedievalOverhaul), nameof(PostFillTab)));
            }
            Log.Message("[MPCompat - FULL1127 B1] dankpyon.medieval.overhaul: ITab_Fuel/ITab_StewPot thing filter context registered");

            InstallRefuelableMapComponentFix();
            InstallRefuelAndSlopGizmos();
        }

        private static void InstallRefuelableMapComponentFix()
        {
            var mapCompType = AccessTools.TypeByName("MedievalOverhaul.RefuelableMapComponent");
            fRefuelableCustomThing = mapCompType == null ? null : AccessTools.Field(mapCompType, "refuelableCustomThing");
            var mReg = mapCompType == null ? null : AccessTools.DeclaredMethod(mapCompType, "RegisterRefuel", new[] { typeof(ThingWithComps) });
            var mDereg = mapCompType == null ? null : AccessTools.DeclaredMethod(mapCompType, "DeregisterRefuel", new[] { typeof(ThingWithComps) });
            if (fRefuelableCustomThing == null || mReg == null || mDereg == null)
            {
                Log.Warning("[MPCompat - FIELD1p] MedievalOverhaul: RefuelableMapComponent RegisterRefuel/DeregisterRefuel not found");
                return;
            }
            MpCompat.harmony.Patch(mReg, prefix: new HarmonyMethod(typeof(FullCustB1MedievalOverhaul), nameof(PreRegisterRefuel)));
            MpCompat.harmony.Patch(mDereg, prefix: new HarmonyMethod(typeof(FullCustB1MedievalOverhaul), nameof(PreDeregisterRefuel)));
            Log.Message("[MPCompat - FIELD1p] MedievalOverhaul: RefuelableMapComponent RegisterRefuel/DeregisterRefuel fixed to check refuelableCustomThing");
        }

        private static bool PreRegisterRefuel(object __instance, ThingWithComps thing)
        {
            if (!MP.IsInMultiplayer) return true;
            if (thing != null && fRefuelableCustomThing.GetValue(__instance) is HashSet<Thing> set)
                set.Add(thing);
            return false;
        }

        private static bool PreDeregisterRefuel(object __instance, ThingWithComps thing)
        {
            if (!MP.IsInMultiplayer) return true;
            if (thing != null && fRefuelableCustomThing.GetValue(__instance) is HashSet<Thing> set)
                set.Remove(thing);
            return false;
        }

        private static void InstallRefuelAndSlopGizmos()
        {
            // CompRefuelableCustom: ordinal 0 is isActive predicate; 1 is toggleAction; 2..5 are DEV gizmos; set_TargetFuelLevel is slider callback.
            var customType = AccessTools.TypeByName("MedievalOverhaul.CompRefuelableCustom");
            if (customType != null)
            {
                MpCompat.RegisterLambdaMethod(customType, "CompGetGizmosExtra", 1);
                MpCompat.RegisterLambdaMethod(customType, "CompGetGizmosExtra", 2, 3, 4, 5).SetDebugOnly();
                var setTarget = AccessTools.PropertySetter(customType, "TargetFuelLevel");
                if (setTarget != null) MP.RegisterSyncMethod(setTarget);
            }

            // CompRefuelableStat: ordinal 0 is isActive predicate; 1 is toggleAction; 2..4 are DEV gizmos; set_TargetFuelLevel is slider callback.
            var statType = AccessTools.TypeByName("MedievalOverhaul.CompRefuelableStat");
            if (statType != null)
            {
                MpCompat.RegisterLambdaMethod(statType, "CompGetGizmosExtra", 1);
                MpCompat.RegisterLambdaMethod(statType, "CompGetGizmosExtra", 2, 3, 4).SetDebugOnly();
                var setTarget = AccessTools.PropertySetter(statType, "TargetFuelLevel");
                if (setTarget != null) MP.RegisterSyncMethod(setTarget);
            }

            // Building_SlopPot: ordinal 0 in GetGizmos is EmptyPot/Cancel; Command_RetrieveSlop.ToggleJob synced via (Building, int).
            var slopPotType = AccessTools.TypeByName("MedievalOverhaul.Building_SlopPot");
            if (slopPotType != null)
            {
                MpCompat.RegisterLambdaMethod(slopPotType, "GetGizmos", 0);
                fSlopJobStarted = AccessTools.Field(slopPotType, "jobStarted");
                fSlopActiveJob = AccessTools.Field(slopPotType, "activeJob");
                fSlopJobPawn = AccessTools.Field(slopPotType, "jobPawn");
            }

            var retrieveCmdType = AccessTools.TypeByName("MedievalOverhaul.Command_RetrieveSlop");
            var defOfType = AccessTools.TypeByName("MedievalOverhaul.MedievalOverhaulDefOf");
            var utilType = AccessTools.TypeByName("MedievalOverhaul.Utility");
            fRetrieveParent = retrieveCmdType == null ? null : AccessTools.Field(retrieveCmdType, "parentBuilding");
            fRetrieveSize = retrieveCmdType == null ? null : AccessTools.Field(retrieveCmdType, "dispenseSize");
            fDispenseSlopDef = defOfType == null ? null : AccessTools.Field(defOfType, "DankPyon_DispenseSlop");
            mFindBestHauler = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "FindBestHauler", new[] { typeof(Thing) });
            var mToggleJob = retrieveCmdType == null ? null : AccessTools.DeclaredMethod(retrieveCmdType, "ToggleJob");

            if (mToggleJob != null && fRetrieveParent != null && fRetrieveSize != null && fSlopJobStarted != null && fDispenseSlopDef != null && mFindBestHauler != null)
            {
                MP.RegisterSyncMethod(typeof(FullCustB1MedievalOverhaul), nameof(SyncedRetrieveSlop)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(mToggleJob, prefix: new HarmonyMethod(typeof(FullCustB1MedievalOverhaul), nameof(PreRetrieveSlopToggleJob)));
            }
            else
            {
                Log.Warning("[MPCompat - FIELD1p] MedievalOverhaul: Command_RetrieveSlop.ToggleJob sync targets incomplete");
            }

            Log.Message("[MPCompat - FIELD1p] MedievalOverhaul: CompRefuelableCustom, CompRefuelableStat, and Building_SlopPot gizmos synced");
        }

        private static bool PreRetrieveSlopToggleJob(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var parent = fRetrieveParent.GetValue(__instance) as Building;
            int size = (int)fRetrieveSize.GetValue(__instance);
            if (parent != null)
                SyncedRetrieveSlop(parent, size);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncedRetrieveSlop(Building slopPot, int dispenseSize)
        {
            if (slopPot == null || slopPot.Destroyed || !slopPot.Spawned) return;
            bool jobStarted = (bool)fSlopJobStarted.GetValue(slopPot);
            if (jobStarted)
            {
                var activeJob = fSlopActiveJob?.GetValue(slopPot) as Job;
                var jobPawn = fSlopJobPawn?.GetValue(slopPot) as Pawn;
                if (activeJob != null && jobPawn?.jobs != null && jobPawn.jobs.curJob == activeJob)
                    jobPawn.jobs.EndCurrentJob(JobCondition.InterruptForced, true, true);
                fSlopJobStarted.SetValue(slopPot, false);
                fSlopActiveJob?.SetValue(slopPot, null);
                fSlopJobPawn?.SetValue(slopPot, null);
                return;
            }

            var jobDef = fDispenseSlopDef?.GetValue(null) as JobDef;
            if (jobDef == null) return;
            SoundDefOf.Tick_High.PlayOneShotOnCamera(null);
            var job = JobMaker.MakeJob(jobDef, slopPot);
            job.count = dispenseSize;
            var hauler = mFindBestHauler?.Invoke(null, new object[] { slopPot }) as Pawn;
            if (hauler?.jobs != null)
            {
                fSlopJobStarted.SetValue(slopPot, true);
                fSlopActiveJob?.SetValue(slopPot, job);
                fSlopJobPawn?.SetValue(slopPot, hauler);
                hauler.jobs.StartJob(job, JobCondition.InterruptForced, null, false, true, null, null, false, false, null, false, true, false);
            }
        }

        private static void PreFillTab(ITab __instance)
        {
            if (__instance.SelThing is ThingWithComps thing)
                MP.SetThingFilterContext(new FuelFilterContext(thing));
        }

        private static void PostFillTab() => MP.SetThingFilterContext(null);

        private static ThingComp FuelComp(ThingWithComps thing)
        {
            var handler = AccessTools.TypeByName("MedievalOverhaul.ICompFuelHandler");
            var stat = AccessTools.TypeByName("MedievalOverhaul.CompRefuelableStat");
            return thing.AllComps.FirstOrDefault(c => handler != null && handler.IsInstanceOfType(c))
                ?? thing.AllComps.FirstOrDefault(c => stat != null && stat.IsInstanceOfType(c));
        }

        private record FuelFilterContext(ThingWithComps Thing) : ThingFilterContext
        {
            public override ThingFilter Filter
            {
                get
                {
                    var comp = FuelComp(Thing);
                    return comp == null ? null : AccessTools.Property(comp.GetType(), "AllowedFuelFilter")?.GetValue(comp) as ThingFilter;
                }
            }

            public override ThingFilter ParentFilter
            {
                get
                {
                    var comp = FuelComp(Thing);
                    var props = comp?.props;
                    return props == null ? null : AccessTools.Field(props.GetType(), "fuelFilter")?.GetValue(props) as ThingFilter;
                }
            }
        }
    }
}
