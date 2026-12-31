using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Races Expanded - Sanguophage by Oskar Potocki, Sarg Bjornson, Erin</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaRacesExpanded-Sanguophage"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2963116383"/>
    [MpCompatFor("vanillaracesexpanded.sanguophage")]
    public class VanillaRacesSanguophage
    {
        private static Type singleUseAbilitiesCommandType;
        private static AccessTools.FieldRef<Command, Building> singleUseAbilitiesCommandBuildingField;

        private static Type internalDefOfType;
        private static FieldInfo fGeneAnimalFeeder;
        private static FieldInfo fGeneSanguoFeeder;
        private static FieldInfo fGeneCorpseFeeder;
        private static FieldInfo fJobExtractAnimal;
        private static FieldInfo fJobExtractSanguo;
        private static FieldInfo fJobExtractCorpse;
        private static FieldInfo fJobEnterDraincasket;
        private static MethodInfo mDraincasketSetQueued;
        private static FieldInfo fDrainActionThis, fDrainActionPawn;

        private static GeneDef GeneAnimalFeeder => fGeneAnimalFeeder?.GetValue(null) as GeneDef;
        private static GeneDef GeneSanguoFeeder => fGeneSanguoFeeder?.GetValue(null) as GeneDef;
        private static GeneDef GeneCorpseFeeder => fGeneCorpseFeeder?.GetValue(null) as GeneDef;
        private static JobDef JobExtractAnimal => fJobExtractAnimal?.GetValue(null) as JobDef;
        private static JobDef JobExtractSanguo => fJobExtractSanguo?.GetValue(null) as JobDef;
        private static JobDef JobExtractCorpse => fJobExtractCorpse?.GetValue(null) as JobDef;
        private static JobDef JobEnterDraincasket => fJobEnterDraincasket?.GetValue(null) as JobDef;

        public VanillaRacesSanguophage(ModContentPack mod)
        {
            var type = singleUseAbilitiesCommandType = AccessTools.TypeByName("VanillaRacesExpandedSanguophage.Command_SingleUseAbilities");
            singleUseAbilitiesCommandBuildingField = AccessTools.FieldRefAccess<Building>(type, "building");
            MP.RegisterSyncWorker<Command>(SyncSingleUseAbilitiesCommand, type);
            MpCompat.RegisterLambdaDelegate(type, "ProcessInput", 0);

            type = AccessTools.TypeByName("VanillaRacesExpandedSanguophage.CompDraincasket");
            // Called from <CompGetGizmosExtra>b__47_0
            MP.RegisterSyncMethod(type, "EjectContents");
            // Creates a job (should be handled through MP), and operates on the comp (which we need to sync)
            MpCompat.RegisterLambdaDelegate(type, "AddCarryToBatteryJobs", 0);

            // V4 P1-1: Sync CompDraincasket.CompFloatMenuOptions local Action() so TryTakeOrderedJob + SetQueuedInformation
            // both execute inside the synced command (on UI pass TryTakeOrderedJob returns false, skipping SetQueuedInformation).
            try
            {
                mDraincasketSetQueued = AccessTools.Method(type, "SetQueuedInformation", new[] { typeof(Job), typeof(Pawn) });
                MethodInfo mDrainAction = null;
                foreach (var nt in type.GetNestedTypes(AccessTools.all))
                {
                    foreach (var m in AccessTools.GetDeclaredMethods(nt))
                    {
                        if (m.Name.StartsWith("<CompFloatMenuOptions>g__Action")) { mDrainAction = m; break; }
                    }
                    if (mDrainAction != null) break;
                }
                if (mDrainAction != null && mDraincasketSetQueued != null)
                {
                    var closureT = mDrainAction.DeclaringType;
                    foreach (var fi in AccessTools.GetDeclaredFields(closureT))
                    {
                        if (fi.FieldType == type) fDrainActionThis = fi;
                        else if (fi.FieldType == typeof(Pawn)) fDrainActionPawn = fi;
                    }
                    if (fDrainActionThis != null && fDrainActionPawn != null)
                    {
                        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(typeof(VanillaRacesSanguophage), nameof(SyncEnterDraincasket))).CancelIfAnyArgNull();
                        MpCompat.harmony.Patch(mDrainAction, prefix: new HarmonyMethod(typeof(VanillaRacesSanguophage), nameof(PreDraincasketEnterAction)) { priority = Priority.First });
                        Log.Message("[MPCompat - VRE Sanguophage] V4 P1-1: synced CompDraincasket enter float menu action.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - VRE Sanguophage] CompDraincasket enter action sync failed: " + ex.Message);
            }

            // Sync right-click VRE hemogen extraction float menu options (Animal / Sanguophage / Corpse).
            // The mod's Thing.GetFloatMenuOptions postfix directly calls TryTakeOrderedJob inside unsynced lambdas
            // (and drops upstream options), so in MP replace its postfix cleanly with synced actions while preserving values.
            // Note: DefOfs are NOT populated yet when MpCompatFor constructors run, so cache FieldInfo and read lazily at runtime.
            try
            {
                var floatPatchType = AccessTools.TypeByName("VanillaRacesExpandedSanguophage.VanillaRacesExpandedSanguophage_Thing_GetFloatMenuOptions_Patch");
                internalDefOfType = AccessTools.TypeByName("VanillaRacesExpandedSanguophage.InternalDefOf");
                if (floatPatchType != null && internalDefOfType != null)
                {
                    fGeneAnimalFeeder = AccessTools.DeclaredField(internalDefOfType, "VRE_AnimalFeeder");
                    fGeneSanguoFeeder = AccessTools.DeclaredField(internalDefOfType, "VRE_SanguoFeeder");
                    fGeneCorpseFeeder = AccessTools.DeclaredField(internalDefOfType, "VRE_CorpseFeeder");
                    fJobExtractAnimal = AccessTools.DeclaredField(internalDefOfType, "VRE_ExtractHemogenAnimal");
                    fJobExtractSanguo = AccessTools.DeclaredField(internalDefOfType, "VRE_ExtractHemogenSanguophage");
                    fJobExtractCorpse = AccessTools.DeclaredField(internalDefOfType, "VRE_ExtractHemogenCorpse");
                    fJobEnterDraincasket = AccessTools.DeclaredField(internalDefOfType, "VRE_EnterDraincasket");

                    MP.RegisterSyncMethod(AccessTools.DeclaredMethod(typeof(VanillaRacesSanguophage), nameof(SyncExtractHemogenAnimal))).CancelIfAnyArgNull();
                    MP.RegisterSyncMethod(AccessTools.DeclaredMethod(typeof(VanillaRacesSanguophage), nameof(SyncExtractHemogenSanguophage))).CancelIfAnyArgNull();
                    MP.RegisterSyncMethod(AccessTools.DeclaredMethod(typeof(VanillaRacesSanguophage), nameof(SyncExtractHemogenCorpse))).CancelIfAnyArgNull();

                    var mPostfix = AccessTools.DeclaredMethod(floatPatchType, "Postfix");
                    if (mPostfix != null)
                    {
                        MpCompat.harmony.Patch(mPostfix, prefix: new HarmonyMethod(typeof(VanillaRacesSanguophage), nameof(PreFloatMenuPostfix)) { priority = Priority.First });
                        Log.Message("[MPCompat - VRE Sanguophage] synced VRE_ExtractHemogenAnimal/Sanguophage/Corpse float menu options.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - VRE Sanguophage] float menu sync init failed: " + ex.Message);
            }
        }

        private static bool loggedFirstFloatHit;

        // Target is static Postfix(IEnumerable<FloatMenuOption> values, Thing __instance, Pawn selPawn).
        // Harmony reserves __instance for instance methods, so bind all 3 positional args via __0, __1, __2.
        // Run in both SP and MP because VRE's upstream Postfix returns a new List without copying `values`,
        // silently wiping every other mod's Thing.GetFloatMenuOptions entries.
        private static bool PreFloatMenuPostfix(IEnumerable<FloatMenuOption> __0, Thing __1, Pawn __2, ref IEnumerable<FloatMenuOption> __result)
        {
            if (__2 == null || __1 == null)
            {
                __result = __0;
                return false;
            }

            if (!loggedFirstFloatHit)
            {
                loggedFirstFloatHit = true;
                Log.Message("[MPCompat - VRE Sanguophage] float menu preservation/sync prefix verified non-null hit.");
            }

            var selPawn = __2;
            var list = __0 != null ? new List<FloatMenuOption>(__0) : new List<FloatMenuOption>();
            var genes = selPawn.genes;
            if (genes != null)
            {
                if (__1 is Pawn pawn && pawn.Downed)
                {
                    var gAnimal = GeneAnimalFeeder;
                    var jAnimal = JobExtractAnimal;
                    if (pawn.RaceProps.Animal && gAnimal != null && jAnimal != null && genes.HasActiveGene(gAnimal))
                    {
                        list.Add(new FloatMenuOption("VRE_ExtractHemogenAnimal".Translate(pawn.LabelShortCap), () =>
                        {
                            if (MP.IsInMultiplayer)
                                SyncExtractHemogenAnimal(selPawn, pawn);
                            else if (CanStartExtractJob(selPawn, pawn, gAnimal, jAnimal))
                            {
                                var job = JobMaker.MakeJob(jAnimal, pawn);
                                job.count = 1;
                                selPawn.jobs?.TryTakeOrderedJob(job, JobTag.Misc);
                            }
                        }));
                    }
                    var gSanguo = GeneSanguoFeeder;
                    var jSanguo = JobExtractSanguo;
                    if (pawn.RaceProps.Humanlike && pawn.IsBloodfeeder() && gSanguo != null && jSanguo != null && genes.HasActiveGene(gSanguo))
                    {
                        list.Add(new FloatMenuOption("VRE_ExtractHemogenSanguophage".Translate(pawn.LabelShortCap), () =>
                        {
                            if (MP.IsInMultiplayer)
                                SyncExtractHemogenSanguophage(selPawn, pawn);
                            else if (CanStartExtractJob(selPawn, pawn, gSanguo, jSanguo))
                            {
                                var job = JobMaker.MakeJob(jSanguo, pawn);
                                job.count = 1;
                                selPawn.jobs?.TryTakeOrderedJob(job, JobTag.Misc);
                            }
                        }));
                    }
                }
                else if (__1 is Corpse corpse && corpse.InnerPawn?.RaceProps?.Humanlike == true)
                {
                    var gCorpse = GeneCorpseFeeder;
                    var jCorpse = JobExtractCorpse;
                    if (gCorpse != null && jCorpse != null && genes.HasActiveGene(gCorpse))
                    {
                        list.Add(new FloatMenuOption("VRE_ExtractHemogenCorpse".Translate(corpse.InnerPawn.LabelShortCap), () =>
                        {
                            if (MP.IsInMultiplayer)
                                SyncExtractHemogenCorpse(selPawn, corpse);
                            else if (CanStartExtractJob(selPawn, corpse, gCorpse, jCorpse))
                            {
                                var job = JobMaker.MakeJob(jCorpse, corpse);
                                job.count = 1;
                                selPawn.jobs?.TryTakeOrderedJob(job, JobTag.Misc);
                            }
                        }));
                    }
                }
            }

            __result = list;
            return false;
        }

        private static bool CanStartExtractJob(Pawn selPawn, Thing target, GeneDef reqGene, JobDef jobDef)
        {
            if (selPawn == null || target == null || reqGene == null || jobDef == null) return false;
            if (selPawn.Destroyed || !selPawn.Spawned || selPawn.Dead || selPawn.Downed) return false;
            if (target.Destroyed || !target.Spawned) return false;
            if (selPawn.Map == null || selPawn.Map != target.Map) return false;
            if (selPawn.Faction != Faction.OfPlayer) return false;
            if (selPawn.genes == null || !selPawn.genes.HasActiveGene(reqGene)) return false;
            return selPawn.CanReserveAndReach(target, PathEndMode.OnCell, Danger.Deadly);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncExtractHemogenAnimal(Pawn selPawn, Pawn target)
        {
            var jobDef = JobExtractAnimal;
            if (target == null || !target.Downed || !target.RaceProps.Animal) return;
            if (CanStartExtractJob(selPawn, target, GeneAnimalFeeder, jobDef))
            {
                var job = JobMaker.MakeJob(jobDef, target);
                job.count = 1;
                selPawn.jobs?.TryTakeOrderedJob(job, JobTag.Misc);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncExtractHemogenSanguophage(Pawn selPawn, Pawn target)
        {
            var jobDef = JobExtractSanguo;
            if (target == null || !target.Downed || !target.RaceProps.Humanlike || !target.IsBloodfeeder()) return;
            if (CanStartExtractJob(selPawn, target, GeneSanguoFeeder, jobDef))
            {
                var job = JobMaker.MakeJob(jobDef, target);
                job.count = 1;
                selPawn.jobs?.TryTakeOrderedJob(job, JobTag.Misc);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncExtractHemogenCorpse(Pawn selPawn, Corpse target)
        {
            var jobDef = JobExtractCorpse;
            if (target == null || target.InnerPawn?.RaceProps?.Humanlike != true) return;
            if (CanStartExtractJob(selPawn, target, GeneCorpseFeeder, jobDef))
            {
                var job = JobMaker.MakeJob(jobDef, target);
                job.count = 1;
                selPawn.jobs?.TryTakeOrderedJob(job, JobTag.Misc);
            }
        }

        private static bool PreDraincasketEnterAction(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var comp = fDrainActionThis?.GetValue(__instance) as ThingComp;
            var pawn = fDrainActionPawn?.GetValue(__instance) as Pawn;
            if (comp != null && pawn != null)
                SyncEnterDraincasket(comp, pawn);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncEnterDraincasket(ThingComp comp, Pawn selPawn)
        {
            var jobDef = JobEnterDraincasket;
            if (comp == null || comp.parent == null || comp.parent.Destroyed || selPawn == null || selPawn.Dead || jobDef == null) return;
            var job = JobMaker.MakeJob(jobDef, comp.parent);
            if (selPawn.jobs != null && selPawn.jobs.TryTakeOrderedJob(job, JobTag.Misc))
                mDraincasketSetQueued?.Invoke(comp, new object[] { job, selPawn });
        }

        private static void SyncSingleUseAbilitiesCommand(SyncWorker sync, ref Command command)
        {
            if (sync.isWriting)
                sync.Write(singleUseAbilitiesCommandBuildingField(command));
            else
                command = (Command)Activator.CreateInstance(singleUseAbilitiesCommandType, sync.Read<Building>());
        }
    }
}
