using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Expanded Framework and other Vanilla Expanded mods by Oskar Potocki, Sarg Bjornson, Chowder, XeoNovaDan, Orion, Kikohi, erdelf, Taranchuk, and more</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaExpandedFramework"/>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaCookingExpanded"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2023507013"/>
    [MpCompatFor("OskarPotocki.VanillaFactionsExpanded.Core")]
    class VanillaExpandedFramework
    {
        public VanillaExpandedFramework(ModContentPack mod)
        {
            (Action patchMethod, string componentName, bool latePatch)[] patches =
            [
                (PatchAdvancedResourceProcessor, "Advanced Resource Processor", true),
                (PatchOtherRng, "Other RNG", false),
                (PatchWeapons, "Weapons", false),
                (PatchDebug, "Debug Gizmos", false),
                (PatchAbilities, "Abilities", true),
                (PatchHireableFactions, "Hireable Factions", false),
                (PatchVanillaFurnitureExpanded, "Vanilla Furniture Expanded", true),
                (PatchAnimalBehaviour, "Animal Behaviour", false),
                (PatchMVCF, "Multi-Verb Combat Framework", false),
                (PatchVanillaApparelExpanded, "Vanilla Apparel Expanded", false),
                (PatchPipeSystem, "Pipe System", true),
                (PatchKCSG, "KCSG (custom structure generation)", false),
                (PatchFactionDiscovery, "Faction Discovery", false),
                (PatchGenes, "Genes", false),
                (PatchCooking, "Cooking", true),
                (PatchDoorTeleporter, "Teleporter Doors", true),
                (PatchSpecialTerrain, "Special Terrain", true),
                (PatchWeatherOverlayEffects, "Weather Overlay Effects", false),
                (PatchExtraPregnancyApproaches, "Extra Pregnancy Approaches", false),
                (PatchWorkGiverDeliverResources, "Building stuff requiring non-construction skill", false),
                (PatchStaticCaches, "Static caches", false),
                (PatchGraphicCustomizationDialog, "Graphic Customization Dialog", true),
                (PatchDraftedAi, "Drafted AI", true),
                (PatchMapObjectGeneration, "Thing spawning on map generation (ObjectSpawnsDef)", false),
                (PatchQuestChainsDevMode, "Quest chain dev mode window", false),
                (PatchMovingBases, "Moving bases", true),
                (PatchWave2AVefFixes, "Wave 2A VEF determinism & sync fixes", false),
            ];

            foreach (var (patchMethod, componentName, latePatch) in patches)
            {
                if (latePatch)
                    LongEventHandler.ExecuteWhenFinished(ApplyPatch);
                else
                    ApplyPatch();

                void ApplyPatch()
                {
                    try
                    {
#if DEBUG
                        Log.Message($"MPCompat :: Patching Vanilla Expanded Framework - {componentName}");
#endif

                        patchMethod();
                    }
                    catch (Exception e)
                    {
                        Log.Error($"MPCompat :: Encountered an error patching {componentName} part of Vanilla Expanded Framework - this part of the mod may not work properly!");
                        Log.Error(e.ToString());
                    }
                }
            }
        }

        #region Shared sync workers and patches

        private static void SyncCommandWithBuilding(SyncWorker sync, ref Command command)
        {
            var traverse = Traverse.Create(command);
            var building = traverse.Field("building");

            if (sync.isWriting)
                sync.Write(building.GetValue() as Thing);
            else
                building.SetValue(sync.Read<Thing>());
        }
        private static void SyncCommandWithCompBuilding(SyncWorker sync, ref Command command)
        {
            var traverse = Traverse.Create(command);
            var building = traverse.Field("building");

            if (sync.isWriting)
                sync.Write(building.GetValue() as ThingComp);
            else
                building.SetValue(sync.Read<ThingComp>());
        }

        #endregion

        #region Small and generic patches

        // Generally, here's a place for patches that are a single method, without any stored fields, and aren't too long.

        private static void PatchOtherRng()
        {
            PatchingUtilities.PatchPushPopRand([
                // Uses GenView.ShouldSpawnMotesAt and uses RNG if it returns true,
                // and it's based on player camera position. Need to push/pop or it'll desync
                // unless all players looking when it's called
                "VEF.Hediffs.HediffComp_Spreadable:ThrowFleck",
                // GenView.ShouldSpawnMotesAt again
                "VEF.Maps.TerrainComp_MoteSpawner:ThrowMote",
            ]);
        }

        private static void PatchDebug() 
            => MpCompat.RegisterLambdaMethod("VEF.Pawns.CompPawnDependsOn", "CompGetGizmosExtra", 0).SetDebugOnly();

        private static void PatchVanillaApparelExpanded() 
            => MpCompat.RegisterLambdaMethod("VEF.Apparels.CompSwitchApparel", "CompGetWornGizmosExtra", 0);

        private static void PatchAnimalBehaviour()
        {
            // RNG
            PatchingUtilities.PatchSystemRand("VEF.AnimalBehaviours.DamageWorker_ExtraInfecter:ApplySpecialEffectsToPart", false);
            var rngFixConstructors = new[]
            {
                "VEF.AnimalBehaviours.CompInitialHediff",
                "VEF.AnimalBehaviours.DeathActionWorker_DropOnDeath",
            };
            PatchingUtilities.PatchSystemRandCtor(rngFixConstructors, false);

            // Gizmos
            var type = AccessTools.TypeByName("VEF.AnimalBehaviours.CompDestroyThisItem");
            MP.RegisterSyncMethod(type, "SetObjectForDestruction");
            MP.RegisterSyncMethod(type, "CancelObjectForDestruction");

            type = AccessTools.TypeByName("VEF.AnimalBehaviours.CompDieAndChangeIntoOtherDef");
            MP.RegisterSyncMethod(type, "ChangeDef");

            type = AccessTools.TypeByName("VEF.AnimalBehaviours.CompDiseasesAfterPeriod");
            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 0).SetDebugOnly();

            // The draft button's toggleAction. Its lambda ordinal changed between VEF builds: it was 1, but in the 1.6 build 0 is the
            // toggleAction (void) and 1 is the isActive getter (bool), which must never be synced. VEF 1.7 moved the gizmo code into
            // AnimalBehavioursPawnGizmos.GetGizmos. So look the lambda up by its signature, starting from the old ordinal.
            var gizmoType = AccessTools.TypeByName("VEF.AnimalBehaviours.Pawn_GetGizmos_Patch");
            var gizmoMethod = "Postfix";
            if (gizmoType == null)
            {
                gizmoType = AccessTools.TypeByName("VEF.AnimalBehaviours.AnimalBehavioursPawnGizmos");
                gizmoMethod = "GetGizmos";
            }

            // RegisterLambdaDelegate needs the lambda in a display class of the gizmo type
            // lab switch row 381 (wave 3, 17 Nov): off = old behaviour (fixed ordinal 1, the isActive getter in VEF 1.6)
            var gizmoOrdinal = gizmoType == null ? -1 : LabOff.Row(381) ? 1 : FindVoidLambdaOrdinal(gizmoType, gizmoMethod, 1,
                declaring => declaring != gizmoType && declaring.DeclaringType == gizmoType);
            if (gizmoOrdinal >= 0)
                MpCompat.RegisterLambdaDelegate(gizmoType, gizmoMethod, gizmoOrdinal);
            else
                Log.Error("MPCompat :: Could not find the draft toggle lambda of VEF's animal gizmos, so drafting a draftable VEF animal is not synced.");
        }

        /// <summary>Finds the ordinal of the one lambda of <paramref name="method"/> that returns void and takes no arguments
        /// (a button or toggle action). Lambda ordinals move when a mod adds or removes a lambda earlier in the method, and a
        /// predicate or getter landing on a fixed ordinal would get synced instead of the action.</summary>
        /// <param name="preferred">Ordinal kept when more than one lambda fits, so a build where it is still right keeps its old registration.</param>
        /// <param name="declaringTypeOk">The class the lambda must be compiled into, so the registration call that follows gets the shape it needs.</param>
        /// <returns>The ordinal, or -1 when no lambda fits, or more than one fits and the preferred one is not among them.</returns>
        private static int FindVoidLambdaOrdinal(Type type, string method, int preferred, Func<Type, bool> declaringTypeOk)
        {
            const int maxOrdinal = 12;

            var found = new List<int>();
            for (var ordinal = 0; ordinal <= maxOrdinal; ordinal++)
            {
                MethodInfo lambda;
                try
                {
                    lambda = MpMethodUtil.GetLambda(type, method, lambdaOrdinal: ordinal);
                }
                catch (Exception)
                {
                    // No lambda with this ordinal
                    continue;
                }

                if (lambda.ReturnType == typeof(void) && lambda.GetParameters().Length == 0 && lambda.DeclaringType != null && declaringTypeOk(lambda.DeclaringType))
                    found.Add(ordinal);
            }

            if (found.Count == 1)
                return found[0];
            if (found.Count == 0)
                return -1;

            var candidates = string.Join(", ", found);
            if (found.Contains(preferred))
            {
                Log.Warning($"MPCompat :: {type}:{method} has more than one void lambda without arguments (ordinals {candidates}), keeping ordinal {preferred}");
                return preferred;
            }

            Log.Error($"MPCompat :: {type}:{method} has more than one void lambda without arguments (ordinals {candidates}), none of them is ordinal {preferred}");
            return -1;
        }

        private static void PatchKCSG()
        {
            var type = AccessTools.TypeByName("KCSG.SettlementGenUtils");
            type = AccessTools.Inner(type, "Sampling");

            PatchingUtilities.PatchSystemRand(AccessTools.Method(type, "Sample"), false);

            // KCSG.SymbolResolver_ScatterStuffAround:Resolve uses seeder system RNG, should be fine
            // If not, will need patching

            // Isolate ONLY the KCSG_LongMote_DustPuff Rand.Range AND ThingMaker.MakeThing (Mote..ctor() calls 2x Rand.Range)
            // inside SaveImpact/Tick without wrapping the simulation body in PushPopRand.
            var skyfallerT = AccessTools.TypeByName("KCSG.KCSG_Skyfaller");
            if (skyfallerT != null)
            {
                var isoTr = new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(Wave1PlatformDeterminism.TranspileKcsgSkyfallerVisuals));
                var saveImpactM = AccessTools.DeclaredMethod(skyfallerT, "SaveImpact");
                var tickM = AccessTools.DeclaredMethod(skyfallerT, "Tick");
                if (saveImpactM != null) MpCompat.harmony.Patch(saveImpactM, transpiler: isoTr);
                if (tickM != null) MpCompat.harmony.Patch(tickM, transpiler: isoTr);
            }
        }

        private static void PatchGenes()
        {
            var type = AccessTools.TypeByName("VEF.Genes.CompHumanHatcher");
            PatchingUtilities.PatchSystemRand(AccessTools.Method(type, "Hatch"), false);
            MpCompat.RegisterLambdaMethod(type, "CompGetGizmosExtra", 0).SetDebugOnly();
        }

        private static void PatchExtraPregnancyApproaches()
        {
            MpCompat.RegisterLambdaDelegate(
                "VEF.Pawns.VanillaExpandedFramework_SocialCardUtility_DrawPregnancyApproach_Patch", 
                "AddPregnancyApproachOptions",
                0, 2); // Disable extra approaches (0), set extra approach (2)
        }

        private static void PatchWeapons()
        {
            if (!LabOff.Row(498)) // row 498: camera-gated Rand (GenView.ShouldSpawnMotesAt) differs per PC
            {
                PatchingUtilities.PatchPushPopRand("VEF.Weapons.Projectile_VisualEffectComp:CompTickInterval");
                // ExpandableProjectile:StopMotion also rolls FilthMaker.TryMakeFilth after the ShouldSpawnMotesAt impactFleck block;
                // isolate ONLY the FloatRange.RandomInRange calls in the impactFleck block instead of whole-method PushPopRand.
                var stopMotionM = AccessTools.DeclaredMethod("VEF.Weapons.ExpandableProjectile:StopMotion");
                if (stopMotionM != null)
                    MpCompat.harmony.Patch(stopMotionM, transpiler: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(Wave1PlatformDeterminism.TranspileFloatRangeToIsolated)));
                Log.Message("[MPCompat - Vanilla Expanded Framework] row 498: Projectile_VisualEffectComp push/pop + ExpandableProjectile:StopMotion fleck RNG isolated");
            }
            PatchingUtilities.PatchPushPopRand([
                // Musket guns, etc (do NOT wrap Verb_ShootWithSmoke:TryCastShot — it runs base.TryCastShot() combat sim!)
                "VEF.Weapons.SmokeMaker:ThrowMoteDef",
                "VEF.Weapons.SmokeMaker:ThrowFleckDef", // Possibly not needed? No ShouldSpawnMotesAt/mote saturation checks.
                "VEF.Weapons.SmokeMaker:ThrowSmokeTrail",
                "VEF.Weapons.SmokeMaker:ThrowFlintLockSmoke"
            ]);

            MpCompat.RegisterLambdaMethod("VEF.Weapons.CompLaserCapacitor", "CompGetGizmosExtra", 1);

            MpCompat.harmony.Patch(AccessTools.DeclaredPropertyGetter("VEF.Weapons.ExpandableProjectile:StartingPosition"),
                prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PreStartingPositionGetter)),
                postfix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PostStartingPositionGetter)));
        }

        private static void PreStartingPositionGetter(Vector3 ___startingPosition, bool ___pawnMoved, ref (Vector3, bool)? __state)
        {
            // If in interface, store the current values.
            if (MP.InInterface)
                __state = (___startingPosition, ___pawnMoved);
        }

        private static void PostStartingPositionGetter(ref Vector3 ___startingPosition, ref bool ___pawnMoved, (Vector3, bool)? __state)
        {
            // If state not null (in interface), restore previous values.
            // Alternatively, we could also have separate values for interface and simulation,
            // but seems a bit pointless to do it like this since it's just a minor thing.
            if (__state != null)
                (___startingPosition, ___pawnMoved) = __state.Value;
        }

        #endregion

        #region Advanced Item Processor

        #region Fields

        // CompAdvancedResourceProcessor
        private static Type advancedResourceProcessorType;
        private static AccessTools.FieldRef<ThingComp, object> advancedResourceProcessorProcessStackField;
        // <>4__this of the display class holding the paste gizmo lambda (null if the lambda is declared on the comp itself)
        private static AccessTools.FieldRef<object, ThingComp> pasteGizmoClosureCompField;
        // Process
        // Most of those have getters/setters, but given they're not virtual - not bothering to use them.
        private static AccessTools.FieldRef<object, ThingWithComps> processParentField;
        private static AccessTools.FieldRef<object, string> processIdField;
        private static AccessTools.FieldRef<object, Def> processDefField;
        private static AccessTools.FieldRef<object, int> processTargetCountField;
        private static AccessTools.FieldRef<object, int> processProcessCountField;
        private static AccessTools.FieldRef<object, float> processProgressField;
        private static AccessTools.FieldRef<object, bool> processSuspendedField;
        private static AccessTools.FieldRef<object, BillRepeatModeDef> processRepeatModeField;
        private static AccessTools.FieldRef<object, QualityCategory> processQualityToOutputField;
        // ProcessStack
        private static FastInvokeHandler processStackAddProcessMethod;
        private static FastInvokeHandler processStackNotifyProcessChangeMethod;
        private static AccessTools.FieldRef<object, IList> processStackProcessesField;
        // ProcessUtility
        private static AccessTools.FieldRef<IDictionary> processUtilityClipboardField;

        // Overclock
        private static AccessTools.FieldRef<object, ThingComp> processorField;
        private static ISyncField overclockMultiplier;

        #endregion

        #region Main Patch

        private static void PatchAdvancedResourceProcessor()
        {
            var type = advancedResourceProcessorType = AccessTools.TypeByName("PipeSystem.CompAdvancedResourceProcessor");
            advancedResourceProcessorProcessStackField = AccessTools.FieldRefAccess<object>(type, "processStack");
            // Add to process stack (6). Ordinal 2 is now the no-op "no process available" option.
            MpCompat.RegisterLambdaDelegate(type, "ProcessesOptions", MethodType.Getter, 6);
            // Toggle: output to ground
            MpCompat.RegisterLambdaMethod(type, "Settings", MethodType.Getter, 0);
            // Extract at current quality (0), and debug: finish in 10 ticks (3), advance progress 1 day (4), empty wastepacks (5).
            // 2 is newly added for overclock
            // All of them now live in the display class that captures the paste gizmo's clipboard list, so
            // extract (0) is synced as a delegate - only the comp (<>4__this) matters, as it did for the old instance lambda.
            MpCompat.RegisterLambdaDelegate(type, nameof(ThingComp.CompGetGizmosExtra), ["<>4__this"], 0);
            MpCompat.RegisterLambdaDelegate(type, nameof(ThingComp.CompGetGizmosExtra), 3, 4, 5).SetDebugOnly();
            // Handle paste (1) gizmo differently, since we need to also sync the clipboard.
            var pasteLambda = MpMethodUtil.GetLambda(type, nameof(ThingComp.CompGetGizmosExtra), lambdaOrdinal: 1);
            // The lambda's instance is the display class, the comp is its <>4__this field.
            pasteGizmoClosureCompField = pasteLambda.DeclaringType == type
                ? null
                : AccessTools.FieldRefAccess<object, ThingComp>(AccessTools.DeclaredField(pasteLambda.DeclaringType, "<>4__this"));
            MpCompat.harmony.Patch(pasteLambda, prefix: new HarmonyMethod(PrePasteProcessesGizmo));


            // The process, we'll need to sync it
            type = AccessTools.TypeByName("PipeSystem.Process");
            processParentField = AccessTools.FieldRefAccess<ThingWithComps>(type, "parent");
            processIdField = AccessTools.FieldRefAccess<string>(type, "id");
            processDefField = AccessTools.FieldRefAccess<Def>(type, "def");
            processTargetCountField = AccessTools.FieldRefAccess<int>(type, "targetCount");
            processProcessCountField = AccessTools.FieldRefAccess<int>(type, "processCount");
            processProgressField = AccessTools.FieldRefAccess<float>(type, "progress");
            processSuspendedField = AccessTools.FieldRefAccess<bool>(type, "suspended");
            processRepeatModeField = AccessTools.FieldRefAccess<BillRepeatModeDef>(type, "repeatMode");
            processQualityToOutputField = AccessTools.FieldRefAccess<QualityCategory>(type, "qualityToOutput");
            MP.RegisterSyncWorker<object>(SyncProcess, type, true);
            // Called (together with delete on process stack) when deleting. Other places this is called from don't matter.
            MP.RegisterSyncMethod(type, "ResetProcess");
            // Repeat mode float menu: do X times (0), do until you have X (1, TargetCount: counts the results on
            // the map, so it must run inside the synced command), do forever (2). All 3 capture only the process.
            MpCompat.RegisterLambdaMethod(type, "Options", MethodType.Getter, 0, 1, 2);
            // Output quality float menu (processes with ticksQuality): Awful (0) ... Legendary (6). Each one
            // changes tickLeft/qualityToOutput/ticksOrQualityTicks, which the process ticks on.
            MpCompat.RegisterLambdaMethod(type, "QualitySelections", MethodType.Getter, 0, 1, 2, 3, 4, 5, 6);
            MP.RegisterSyncMethod(MpMethodUtil.MethodOf(SyncedProcessModifyTargetCountButton));
            MP.RegisterSyncMethod(MpMethodUtil.MethodOf(SyncedProcessSuspendButton));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "DoInterface"),
                transpiler: new HarmonyMethod(ReplaceProcessImageButtons));

            // Sync adding/removing from/reorganizing the process stack
            type = AccessTools.TypeByName("PipeSystem.ProcessStack");
            processStackAddProcessMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(type, "AddProcess"));
            processStackNotifyProcessChangeMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(type, "Notify_ProcessChange"));
            processStackProcessesField = AccessTools.FieldRefAccess<IList>(type, "processes");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "Reorder"),
                prefix: new HarmonyMethod(PreProcessStackReorder));
            // It's not easily possible to sync ProcessStack since it has no reference to its parent.
            // Its children do have reference to its parent, but it may have no children at the time,
            // so we need to transform the target to properly handle it.
            MP.RegisterSyncMethod(type, "AddProcess")
                .CancelIfAnyArgNull()
                .TransformTarget(Serializer.New((object _, object _, object[] args) => (ThingWithComps)args[1], GetProcessStackFromThingWithComps), true);
            MP.RegisterSyncMethod(type, "Delete")
                .CancelIfAnyArgNull()
                .TransformTarget(Serializer.New((object _, object _, object[] args) => processParentField(args[0]), GetProcessStackFromThingWithComps), true);
            MP.RegisterSyncMethod(type, "Reorder")
                .CancelIfAnyArgNull()
                .TransformTarget(Serializer.New((object _, object _, object[] args) => processParentField(args[0]), GetProcessStackFromThingWithComps), true);

            // Sync ITab_Processor
            type = AccessTools.TypeByName("PipeSystem.ProcessUtility");
            processUtilityClipboardField = AccessTools.StaticFieldRefAccess<IDictionary>(AccessTools.DeclaredField(type, "Clipboard"));

            type = AccessTools.TypeByName("PipeSystem.ITab_Processor");
            MP.RegisterSyncMethod(MpMethodUtil.MethodOf(SyncedPasteProcesses)).CancelIfAnyArgNull();
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(ITab.FillTab)),
                transpiler: new HarmonyMethod(ReplaceProcessorITabButtons));

            // Sync OverclockMultiplier window
            overclockMultiplier = MP.RegisterSyncField(AccessTools.Field(advancedResourceProcessorType, "overclockMultiplier"));
            type = AccessTools.TypeByName("PipeSystem.Window_Overclock");
            processorField = AccessTools.FieldRefAccess<ThingComp>(type, "building");
            MpCompat.harmony.Patch(AccessTools.Method(type, "DoWindowContents"),
                prefix: new HarmonyMethod(PreOverclockWindow),
                postfix: new HarmonyMethod(PostOverclockWindow)
                );
        }

        #endregion

        #region Utility methods

        private static object GetProcessStackFromComp(ThingComp comp)
            => advancedResourceProcessorProcessStackField(comp);

        private static object GetProcessStackFromThingWithComps(ThingWithComps thing)
            => GetProcessStackFromComp(GetProcessorCompFromThingWithComps(thing));

        // We could technically use CachedCompAdvancedProcessor, but if the Thing is not spawned it would not be there.
        // It probably should never happen, but you can never be too safe.
        private static ThingComp GetProcessorCompFromThingWithComps(ThingWithComps thing)
            => thing.AllComps.Find(x => advancedResourceProcessorType.IsInstanceOfType(x));

        private static object GetProcessById(IList processes, string id)
            => processes?.Cast<object>().FirstOrDefault(process => processIdField(process) == id);

        #endregion

        #region Minor patches

        private static void PreProcessStackReorder(object process, ref int offset, IList ___processes)
        {
            if (!MP.IsExecutingSyncCommand)
                return;

            // Ensure that index + offset will always fit in range of the list.
            var index = ___processes.IndexOf(process);
            var num = Mathf.Clamp(offset + index, 0, ___processes.Count - 1);
            offset = num - index;
        }

        // __instance is the lambda's display class (PipeSystem.CompAdvancedResourceProcessor+<>c__DisplayClass76_0),
        // not a ThingComp - Harmony 3 refuses to bind it to a ThingComp parameter, so take object and resolve the comp.
        private static bool PrePasteProcessesGizmo(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var comp = __instance as ThingComp;
            if (comp == null && pasteGizmoClosureCompField != null)
                comp = pasteGizmoClosureCompField(__instance);
            // Shouldn't happen
            if (comp == null)
                return false;

            var clipboard = processUtilityClipboardField();
            if (!clipboard.Contains(comp.parent.def))
                return false;

            if (clipboard[comp.parent.def] is not IList processes || processes.Count == 0)
                return false;

            // Rather than using the processes themselves, grab a list of their defs, repeat modes and target count.
            // The gizmo paste in the mod doesn't pass a quality (AddProcess default: Normal).
            var list = processes.Cast<object>().Select(process => (processDefField(process), processRepeatModeField(process), processTargetCountField(process), QualityCategory.Normal)).ToList();
            SyncedPasteProcesses(comp, list);
            return false;
        }

        private static void PreOverclockWindow(Window __instance)
        {
            
            var processor = processorField(__instance);
            MP.WatchBegin();
            overclockMultiplier.Watch(processor);
        }
        private static void PostOverclockWindow(Window __instance)
        {
            MP.WatchEnd();
        }

        #endregion

        #region ITab Patches

        private static void SyncedPasteProcesses(ThingComp comp, List<(Def, BillRepeatModeDef, int, QualityCategory)> clipboard)
        {
            // Just in case
            if (clipboard.Empty())
                return;

            var processStack = GetProcessStackFromComp(comp);
            var processes = processStackProcessesField(processStack);
            // Clear before pasting
            processes.Clear();

            // Add all the pasted processes. FastInvokeHandler needs every parameter of
            // ProcessStack.AddProcess(ProcessDef, ThingWithComps, BillRepeatModeDef, int targetCount, QualityCategory forcedQuality).
            foreach (var (process, repeatMode, targetCount, quality) in clipboard)
                processStackAddProcessMethod(processStack, process, comp.parent, repeatMode, targetCount, quality);

            // Probably not needed since the list is cleared? But
            // do the same as the mod and reset the progress to 0.
            foreach (var process in processes)
                processProgressField(process) = 0f;
        }

        private static bool ReplacedPasteProcesses(Rect butRect, Texture2D tex, bool doMouseoverSound, string tooltip)
        {
            var result = Widgets.ButtonImage(butRect, tex, doMouseoverSound, tooltip);
            if (!result || !MP.IsInMultiplayer)
                return result;

            if (Find.Selector.SingleSelectedThing is not ThingWithComps thing)
                return false;

            // Grab the comp. Null shouldn't happen, but let's be safe anyway.
            var comp = GetProcessorCompFromThingWithComps(thing);
            if (comp == null)
                return false;

            var clipboard = processUtilityClipboardField();
            if (!clipboard.Contains(thing.def))
                return false;

            if (clipboard[thing.def] is not IList processes || processes.Count == 0)
                return false;

            // Rather than using the processes themselves, grab a list of their defs, repeat modes, target count
            // and quality (the ITab paste in the mod passes the copied process's qualityToOutput).
            var list = processes.Cast<object>().Select(process => (processDefField(process), processRepeatModeField(process), processTargetCountField(process), processQualityToOutputField(process))).ToList();
            SyncedPasteProcesses(comp, list);

            return false;
        }

        private static void SyncedProcessModifyTargetCountButton(ThingComp comp, string processId, int offset)
        {
            var stack = GetProcessStackFromComp(comp);
            var process = GetProcessById(processStackProcessesField(stack), processId);
            if (process == null)
                return;

            ref var targetCount = ref processTargetCountField(process);

            if (targetCount == -1)
            {
                // Same as the mod's +/- buttons (Process.DoInterface) on a "forever" process: back to
                // "do X times", count restarted, target 1. The old code wrote targetCount twice and left
                // repeatMode on Forever, so MP and single player ended in different states.
                processRepeatModeField(process) = BillRepeatModeDefOf.RepeatCount;
                processProcessCountField(process) = 0;
                targetCount = 1;
            }
            else if (targetCount > -1)
            {
                // Ensure that if we're reducing the count that it will be at least 0
                targetCount = Mathf.Max(0, targetCount + offset);
            }
            // No handling for < -1, not intended to ever happen. No handling as a precaution for issues?

            processStackNotifyProcessChangeMethod(stack);
        }

        private static bool ReplacedProcessModifyTargetCountButton(WidgetRow row, Texture2D texture, string tooltip, Color? mouseoverColor, Color? backgroundColor, Color? mouseoverBackgroundColor, bool doMouseoverSound, float overrideSize, object process)
        {
            var result = row.ButtonIcon(texture, tooltip, mouseoverColor, backgroundColor, mouseoverBackgroundColor, doMouseoverSound, overrideSize);
            if (!result || !MP.IsInMultiplayer)
                return result;

            var parent = processParentField(process);
            if (parent == null)
                return false;
            var comp = GetProcessorCompFromThingWithComps(parent);
            if (comp == null)
                return false;

            var id = processIdField(process);
            var offset = GenUI.CurrentAdjustmentMultiplier();
            if (texture == TexButton.Minus)
                offset = -offset;
            SyncedProcessModifyTargetCountButton(comp, id, offset);
            
            SoundDefOf.DragSlider.PlayOneShotOnCamera();
            return false;
        }

        private static void SyncedProcessSuspendButton(ThingComp comp, string processId)
        {
            var stack = GetProcessStackFromComp(comp);
            var process = GetProcessById(processStackProcessesField(stack), processId);
            if (process == null)
                return;

            ref var suspended = ref processSuspendedField(process);
            suspended = !suspended;
            processStackNotifyProcessChangeMethod(stack);
        }

        private static bool ReplacedProcessSuspendButton(Rect butRect, Texture2D tex, Color baseColor, bool doMouseoverSound, string tooltip, object process)
        {
            var result = Widgets.ButtonImage(butRect, tex, baseColor, doMouseoverSound, tooltip);
            if (!result || !MP.IsInMultiplayer)
                return result;

            var parent = processParentField(process);
            if (parent == null)
                return false;
            var comp = GetProcessorCompFromThingWithComps(parent);
            if (comp == null)
                return false;

            var id = processIdField(process);
            SyncedProcessSuspendButton(comp, id);
            
            SoundDefOf.DragSlider.PlayOneShotOnCamera();
            return false;
        }

        private static IEnumerable<CodeInstruction> ReplaceProcessorITabButtons(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var target = AccessTools.DeclaredMethod(typeof(Widgets), nameof(Widgets.ButtonImage),
                [typeof(Rect), typeof(Texture2D), typeof(bool), typeof(string)]);
            var replacement = MpMethodUtil.MethodOf(ReplacedPasteProcesses);

            return instr.ReplaceMethod(target, replacement, baseMethod, expectedReplacements: 1, targetText: "PipeSystem_PasteProcesses");
        }

        private static IEnumerable<CodeInstruction> ReplaceProcessImageButtons(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var widgetRowTarget = AccessTools.DeclaredMethod(typeof(WidgetRow), nameof(WidgetRow.ButtonIcon));
            var widgetRowReplacement = MpMethodUtil.MethodOf(ReplacedProcessModifyTargetCountButton);
            var firstTargetField = AccessTools.DeclaredField(typeof(TexButton), nameof(TexButton.Plus));
            var secondTargetField = AccessTools.DeclaredField(typeof(TexButton), nameof(TexButton.Minus));

            var widgetButtonTarget = AccessTools.DeclaredMethod(typeof(Widgets), nameof(Widgets.ButtonImage),
                [typeof(Rect), typeof(Texture2D), typeof(Color), typeof(bool), typeof(string)]);
            var widgetButtonReplacement = MpMethodUtil.MethodOf(ReplacedProcessSuspendButton);
            var widgetButtonField = AccessTools.DeclaredField(typeof(TexButton), nameof(TexButton.Suspend));

            IEnumerable<CodeInstruction> ExtraInstructions(CodeInstruction _)
            {
                // Load this
                yield return CodeInstruction.LoadArgument(0);
            }

            return instr
                .ReplaceMethod(widgetRowTarget, widgetRowReplacement, baseMethod, extraInstructionsBefore: ExtraInstructions,
                    expectedReplacements: 2, targetInstruction: ci => ci.LoadsField(firstTargetField) || ci.LoadsField(secondTargetField))
                .ReplaceMethod(widgetButtonTarget, widgetButtonReplacement, baseMethod, extraInstructionsBefore: ExtraInstructions,
                    expectedReplacements: 1, targetInstruction: ci => ci.LoadsField(widgetButtonField));
        }

        #endregion

        #region Sync Workers

        private static void SyncProcess(SyncWorker sync, ref object process)
        {
            if (sync.isWriting)
            {
                if (process == null)
                {
                    sync.Write<ThingComp>(null);
                    Log.Error("MPCompat :: Trying to sync a null process.");
                    return;
                }

                var parent = GetProcessorCompFromThingWithComps(processParentField(process));
                sync.Write(parent);

                // Probably not needed unless some weird bugs going on
                if (parent == null)
                {
                    Log.Error($"MPCompat :: Trying to sync a process with no parent. Process={process}");
                    return;
                }

                sync.Write(processIdField(process));
            }
            else
            {
                var comp = sync.Read<ThingComp>();
                if (comp == null)
                    return;

                var stack = advancedResourceProcessorProcessStackField(comp);
                if (stack == null)
                {
                    Log.Error($"MPCompat :: The process has no stack. Comp={comp}");
                    return;
                }

                var list = processStackProcessesField(stack);
                // Shouldn't happen
                if (list == null)
                {
                    Log.Error($"MPCompat :: The process has ProcessStack with no process list. Comp={comp}");
                    return;
                }

                var id = sync.Read<string>();
                process = GetProcessById(list, id);
                if (process == null)
                    Log.Error($"MPCompat :: Could not find the correct process. Comp={comp}, id={id}");
            }
        }

        #endregion

        #endregion

        #region Abilities

        // CompAbility
        private static Type compAbilitiesType;
        private static AccessTools.FieldRef<object, IEnumerable> learnedAbilitiesField;
        
        // CompAbilityApparel
        private static Type compAbilitiesApparelType;
        private static AccessTools.FieldRef<object, IEnumerable> givenAbilitiesField;
        private static FastInvokeHandler abilityApparelPawnGetter;
        
        // Ability
        private static FastInvokeHandler abilityInitMethod;
        private static AccessTools.FieldRef<object, Thing> abilityHolderField;
        private static AccessTools.FieldRef<object, Pawn> abilityPawnField;
        private static AccessTools.FieldRef<IExposable, int> abilityCooldownField;
        private static ISyncField abilityAutoCastField;

        private static void PatchAbilities()
        {
            PatchingUtilities.SetupAsyncTime();

            // Comp holding ability
            // CompAbility
            compAbilitiesType = AccessTools.TypeByName("VEF.Abilities.CompAbilities");
            learnedAbilitiesField = AccessTools.FieldRefAccess<IEnumerable>(compAbilitiesType, "learnedAbilities");
            // Unlock ability, user-input use by Vanilla Psycasts Expanded
            MP.RegisterSyncMethod(compAbilitiesType, "GiveAbility");
            // CompAbilityApparel
            compAbilitiesApparelType = AccessTools.TypeByName("VEF.Abilities.CompAbilitiesApparel");
            givenAbilitiesField = AccessTools.FieldRefAccess<IEnumerable>(compAbilitiesApparelType, "givenAbilities");
            abilityApparelPawnGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(compAbilitiesApparelType, "Pawn"));
            //MP.RegisterSyncMethod(compAbilitiesApparelType, "Initialize");

            // Ability itself
            var type = AccessTools.TypeByName("VEF.Abilities.Ability");

            abilityInitMethod = MethodInvoker.GetHandler(AccessTools.Method(type, "Init"));
            abilityHolderField = AccessTools.FieldRefAccess<Thing>(type, "holder");
            abilityPawnField = AccessTools.FieldRefAccess<Pawn>(type, "pawn");
            abilityCooldownField = AccessTools.FieldRefAccess<int>(type, "cooldown");
            // There's another method taking LocalTargetInfo. Harmony grabs the one we need, but just in case specify the types to avoid ambiguity.
            MP.RegisterSyncMethod(type, "StartAbilityJob", [typeof(GlobalTargetInfo[])])
                // Need to transform arguments to properly handle multiple maps
                .TransformArgument(0, Serializer.New(
                    (GlobalTargetInfo[] targets)
                        => targets.Select(x => (
                            thingId: x.thingInt?.thingIDNumber ?? -1,
                            tileId: x.tileInt,
                            worldObjectId: x.worldObjectInt?.ID ?? -1,
                            cell: x.cellInt,
                            mapId: x.mapInt?.uniqueID ?? -1)).ToList(),
                    result => result.Select(x =>
                    {
                        var (thingId, tileId, worldObjectId, cell, mapId) = x;
                        if (thingId != -1)
                        {
                            if (MP.TryGetThingById(thingId, out var thing))
                                return new GlobalTargetInfo(thing);
                        }
                        else if (tileId != -1)
                            return new GlobalTargetInfo(tileId);
                        else if (worldObjectId != -1)
                        {
                            var worldObject = Find.World.worldObjects.AllWorldObjects.Find(w => w.ID == worldObjectId) ??
                                      Find.World.pocketMaps.Find(p => p.ID == worldObjectId);
                            if (worldObject != null)
                                return new GlobalTargetInfo(worldObject);
                        }
                        else if (cell.IsValid)
                            return new GlobalTargetInfo(cell, Find.Maps.FirstOrDefault(x => x.uniqueID == mapId), true);
                        return GlobalTargetInfo.Invalid;
                    }).ToArray()));
            MP.RegisterSyncWorker<ITargetingSource>(SyncVEFAbility, type, true);
            abilityAutoCastField = MP.RegisterSyncField(type, "autoCast");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "DoAction"),
                prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PreAbilityDoAction)),
                postfix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PostAbilityDoAction)));

            foreach (var target in type.AllSubclasses().Concat(type))
            {
                // Fix timestamp.
                // We really could use implicit fixers, so we don't have to register one fixer per ability type.
                if (!target.IsAbstract)
                    PatchingUtilities.RegisterTimestampFixer(target, MpMethodUtil.MethodOf(FixAbilityTimestamp));

                // We need to set this up in all subtypes that override GetGizmo, as we need to make sure
                // that the call to Command_Ability constructor has the proper time. We could patch the
                // constructor of all subtypes of Command_Ability, but the issue with that is that the
                // gizmo are not guaranteed to be of that specific type. On top of that, their arguments
                // (which we'd need to use to setup the time snapshot) may have different names, and may
                // be in a different order. It's just simpler to patch this specific method for simplicity sake,
                // instead of trying to patch every relevant constructor.
                var method = AccessTools.DeclaredMethod(target, "GetGizmo");
                if (method != null)
                {
                    MpCompat.harmony.Patch(method,
                        prefix: new HarmonyMethod(MpMethodUtil.MethodOf(PreGetGizmo)),
                        finalizer: new HarmonyMethod(MpMethodUtil.MethodOf(RestoreProperTimeSnapshot)));
                }
            }

            type = AccessTools.TypeByName("VEF.Apparels.CompShieldField");
            MpCompat.RegisterLambdaMethod(type, nameof(ThingComp.CompGetWornGizmosExtra), 0);
            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 0, 2);

            // Time snapshot fix for gizmo itself
            type = AccessTools.TypeByName("VEF.Abilities.Command_Ability");
            foreach (var targetType in type.AllSubclasses().Concat(type))
            {
                var method = AccessTools.DeclaredMethod(targetType, nameof(Command.GizmoOnGUIInt));
                if (method != null)
                {
                    MpCompat.harmony.Patch(method,
                        prefix: new HarmonyMethod(MpMethodUtil.MethodOf(PreAbilityGizmoGui)),
                        finalizer: new HarmonyMethod(MpMethodUtil.MethodOf(RestoreProperTimeSnapshot)));
                }
            }
        }

        private static void SyncVEFAbility(SyncWorker sync, ref ITargetingSource source)
        {
            if (sync.isWriting)
            {
                sync.Write(abilityHolderField(source));
                sync.Write(source.GetVerb.GetUniqueLoadID());
            }
            else
            {
                var holder = sync.Read<Thing>();
                var uid = sync.Read<string>();
                if (holder is ThingWithComps thing)
                {
                    IEnumerable list = null;

                    var compAbilities = thing.AllComps.FirstOrDefault(c => compAbilitiesType.IsInstanceOfType(c));
                    ThingComp compAbilitiesApparel = null;
                    if (compAbilities != null)
                        list = learnedAbilitiesField(compAbilities);

                    if (list == null)
                    {
                        compAbilitiesApparel = thing.AllComps.FirstOrDefault(c => compAbilitiesApparelType.IsInstanceOfType(c));
                        if (compAbilitiesApparel != null)
                            list = givenAbilitiesField(compAbilitiesApparel);
                    }

                    if (list != null)
                    {
                        foreach (var o in list)
                        {
                            var its = o as ITargetingSource;
                            if (its?.GetVerb.GetUniqueLoadID() == uid)
                            {
                                source = its;
                                break;
                            }
                        }

                        if (source != null && compAbilitiesApparel != null)
                        {
                            // Set the pawn and initialize the Ability, as it might have been skipped
                            var pawn = abilityApparelPawnGetter(compAbilitiesApparel, Array.Empty<object>()) as Pawn;
                            abilityPawnField(source) = pawn;
                            abilityInitMethod(source, Array.Empty<object>());
                        }
                    }
                    else
                    {
                        Log.Error("MPCompat :: SyncVEFAbility : Holder is missing or of unsupported type");
                    }
                }
                else
                {
                    Log.Error("MPCompat :: SyncVEFAbility : Holder isn't a ThingWithComps");
                }
            }
        }

        private static void PreAbilityDoAction(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return;

            MP.WatchBegin();
            abilityAutoCastField.Watch(__instance);
        }

        private static void PostAbilityDoAction()
        {
            if (!MP.IsInMultiplayer)
                return;

            MP.WatchEnd();
        }

        // We need to set the time snapshot when constructing the gizmo since it's disabled in
        // the constructor, meaning that it will be incorrectly disabled if we don't do it.
        private static void PreGetGizmo(object __instance, out PatchingUtilities.TimeSnapshot? __state)
            => __state = SetTemporaryTimeSnapshot(__instance);

        // We need to set the time snapshot when drawing the gizmo GUI, as otherwise it'll
        // display completely incorrect values for cooldown or will allow for the ability
        // usage while it should still be on cooldown.
        public static void PreAbilityGizmoGui(object ___ability, out PatchingUtilities.TimeSnapshot? __state)
            => __state = SetTemporaryTimeSnapshot(___ability);

        private static PatchingUtilities.TimeSnapshot? SetTemporaryTimeSnapshot(object ability)
        {
            if (!MP.IsInMultiplayer)
                return null;

            var target = abilityPawnField(ability) ?? abilityHolderField(ability);
            if (target?.Map == null)
                return null;

            return PatchingUtilities.TimeSnapshot.GetAndSetFromMap(target.Map);
        }

        public static void RestoreProperTimeSnapshot(PatchingUtilities.TimeSnapshot? __state)
            => __state?.Set();

        private static ref int FixAbilityTimestamp(IExposable ability)
            => ref abilityCooldownField(ability);

        #endregion

        #region Hireable Factions

        // Dialog_Hire
        private static Type hireDialogType;
        private static AccessTools.FieldRef<object, Dictionary<PawnKindDef, Pair<int, string>>> hireDataField;
        private static ISyncField daysAmountField;
        private static ISyncField currentFactionDefField;
        // Dialog_ContractInfo
        private static Type contractInfoDialogType;
        // HireableSystemStaticInitialization
        private static AccessTools.FieldRef<IList> hireablesList;

        private static void PatchHireableFactions()
        {
            hireDialogType = AccessTools.TypeByName("VEF.Planet.Dialog_Hire");

            DialogUtilities.RegisterDialogCloseSync(hireDialogType, true);
            MP.RegisterSyncMethod(hireDialogType, nameof(Window.OnAcceptKeyPressed));
            MP.RegisterSyncWorker<Window>(SyncHireDialog, hireDialogType);
            MP.RegisterSyncMethod(typeof(VanillaExpandedFramework), nameof(SyncedSetHireData));
            hireDataField = AccessTools.FieldRefAccess<Dictionary<PawnKindDef, Pair<int, string>>>(hireDialogType, "hireData");

            // I don't think daysAmountBuffer needs to be synced, just daysAmount only
            daysAmountField = MP.RegisterSyncField(hireDialogType, "daysAmount");
            currentFactionDefField = MP.RegisterSyncField(hireDialogType, "curFaction");
            MpCompat.harmony.Patch(AccessTools.Method(hireDialogType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PreHireDialogDoWindowContents)),
                postfix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PostHireDialogDoWindowContents)));

            // There seems to be a 50/50 chance trying to open hiring window will fail and cause an error
            // this is here to fix that issue
            var type = AccessTools.TypeByName("VEF.Planet.Hireable");
            MP.RegisterSyncWorker<object>(SyncHireable, type);
            MpCompat.RegisterLambdaDelegate(type, "CommFloatMenuOption", 0);

            hireablesList = AccessTools.StaticFieldRefAccess<IList>(AccessTools.Field(AccessTools.TypeByName("VEF.Planet.HireableSystemStaticInitialization"), "Hireables"));

            contractInfoDialogType = AccessTools.TypeByName("VEF.Planet.Dialog_ContractInfo");

            DialogUtilities.RegisterDialogCloseSync(contractInfoDialogType, true);
            MP.RegisterSyncWorker<Window>(SyncContractInfoDialog, contractInfoDialogType);
            // The "cancel contract" confirmation action. In the VEF 1.6 build lambda 0 is a Where predicate cached in <>c
            // (Pawn -> bool) and the button action is lambda 1, so look the action up by signature, starting from the old ordinal.
            // RegisterLambdaMethod needs an instance lambda on the dialog itself (its Window sync worker sends the dialog)
            var cancelContractOrdinal = FindVoidLambdaOrdinal(contractInfoDialogType, "DoWindowContents", 0,
                declaring => declaring == contractInfoDialogType);
            if (cancelContractOrdinal >= 0)
                MpCompat.RegisterLambdaMethod(contractInfoDialogType, "DoWindowContents", cancelContractOrdinal);
            else
                Log.Error("MPCompat :: Could not find the cancel contract lambda of VEF's Dialog_ContractInfo, so cancelling a contract is not synced.");

            MpCompat.RegisterLambdaDelegate("VEF.Planet.HiringContractTracker", "CommFloatMenuOption", 0);
        }

        private static void SyncHireDialog(SyncWorker sync, ref Window dialog)
        {
            // The dialog should just be open
            if (!sync.isWriting)
                dialog = Find.WindowStack.Windows.FirstOrDefault(x => x.GetType() == hireDialogType);
        }

        private static void PreHireDialogDoWindowContents(Window __instance, Dictionary<PawnKindDef, Pair<int, string>> ___hireData, ref Dictionary<PawnKindDef, Pair<int, string>> __state)
        {
            if (!MP.IsInMultiplayer)
                return;

            MP.WatchBegin();
            daysAmountField.Watch(__instance);
            currentFactionDefField.Watch(__instance);

            __state = ___hireData.ToDictionary(x => x.Key, x => x.Value);
        }

        private static void PostHireDialogDoWindowContents(Window __instance, Dictionary<PawnKindDef, Pair<int, string>> ___hireData, Dictionary<PawnKindDef, Pair<int, string>> __state)
        {
            if (!MP.IsInMultiplayer)
                return;

            MP.WatchEnd();

            foreach (var (pawn, value) in __state)
            {
                if (value.First != ___hireData[pawn].First)
                {
                    hireDataField(__instance) = __state;
                    SyncedSetHireData(___hireData);
                    break;
                }
            }
        }

        private static void SyncedSetHireData(Dictionary<PawnKindDef, Pair<int, string>> hireData)
        {
            var dialog = Find.WindowStack.Windows.FirstOrDefault(x => x.GetType() == hireDialogType);

            if (dialog != null)
                hireDataField(dialog) = hireData;
        }

        private static void SyncContractInfoDialog(SyncWorker sync, ref Window window)
        {
            if (!sync.isWriting)
                window = Find.WindowStack.windows.FirstOrDefault(x => x.GetType() == contractInfoDialogType);
        }

        private static void SyncHireable(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
                sync.Write(hireablesList().IndexOf(obj));
            else
                obj = hireablesList()[sync.Read<int>()];
        }

        #endregion

        #region Vanilla Furniture Expanded

        // Vanilla Furniture Expanded
        private static Type randomBuildingGraphicCompType;
        private static FastInvokeHandler randomBuildingGraphicCompChangeGraphicMethod;

        // Glowers
        private static Type dummyGlowerType;
        private static AccessTools.FieldRef<ThingComp, CompGlower> compGlowerExtendedGlowerField;
        private static AccessTools.FieldRef<ThingWithComps, ThingComp> dummyGlowerParentCompField;

        private static void PatchVanillaFurnitureExpanded()
        {
            MpCompat.RegisterLambdaMethod("VEF.Buildings.CompConfigurableSpawner", "CompGetGizmosExtra", 0).SetDebugOnly();

            var type = AccessTools.TypeByName("VEF.Buildings.Command_SetItemsToSpawn");
            MpCompat.RegisterLambdaDelegate(type, "ProcessInput", 1);
            MP.RegisterSyncWorker<Command>(SyncCommandWithCompBuilding, type, shouldConstruct: true);

            MpCompat.RegisterLambdaMethod("VEF.Buildings.CompRockSpawner", "CompGetGizmosExtra", 0);

            type = AccessTools.TypeByName("VEF.Buildings.Command_SetStoneType");
            MP.RegisterSyncWorker<Command>(SyncCommandWithCompBuilding, type, shouldConstruct: true);
            MpCompat.RegisterLambdaDelegate(type, "ProcessInput", 1);

            type = randomBuildingGraphicCompType = AccessTools.TypeByName("VEF.Buildings.CompRandomBuildingGraphic");
            randomBuildingGraphicCompChangeGraphicMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(type, "ChangeGraphic"));
            MpCompat.RegisterLambdaMethod(type, "CompGetGizmosExtra", 0);

            // Preferably leave it at the end in case it fails - if it fails all the other stuff here will still get patched
            type = AccessTools.TypeByName("VEF.Buildings.Dialog_ChooseGraphic");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "DoWindowContents"),
                transpiler: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(Dialog_ChooseGraphic_ReplaceSelectionButton)));
            MP.RegisterSyncMethod(typeof(VanillaExpandedFramework), nameof(Dialog_ChooseGraphic_SyncChange));

            // Glowers
            type = AccessTools.TypeByName("VEF.Buildings.CompGlowerExtended");
            MP.RegisterSyncMethod(type, "SwitchColor");
            compGlowerExtendedGlowerField = AccessTools.FieldRefAccess<CompGlower>(type, "compGlower");
            // Inner method of CompGlowerExtended
            type = AccessTools.Inner(type, "CompGlower_SetGlowColorInternal_Patch");
            PatchingUtilities.PatchCancelInInterface(AccessTools.DeclaredMethod(type, "Postfix"));

            type = dummyGlowerType = AccessTools.TypeByName("VEF.Buildings.DummyGlower");
            dummyGlowerParentCompField = AccessTools.FieldRefAccess<ThingComp>(type, "parentComp");

            // Syncing of wall-light type of glower doesn't work with MP, as what they do
            // is spawning a dummy thing, attaching the glower to it, followed by despawning
            // the dummy thing. If something is not spawned and doesn't have a holder MP won't
            // be able to sync it properly due to it missing parent/map it's attached to,
            // and will report it as inaccessible. This works as a workaround to all of this.
            // 
            // We normally sync CompGlower as ThingComp. If we add an explicit sync worker
            // for it, then we'll (basically) replace the vanilla worker for it. It'll be
            // used in situations where we're trying to sync CompGlower directly instead of ThingComp.
            // Can't be synced with `isImplicit: true`, as it'll cause it to sync it with ThingComp
            // sync worker first before syncing it using this specific sync worker.
            MP.RegisterSyncWorker<CompGlower>(SyncCompGlower);

            // Customizable graphic
            type = AccessTools.TypeByName("VEF.Buildings.CompCustomizableGraphic");
            // Target static method with (List<CompCustomizableGraphic>, int) arguments rather than
            // instance type with (int?, bool, bool) types. Technically, the second one should also
            // work, but all arguments (besides instance) would be repeated. On top of that,
            // it would also sync the temporary changes to the graphic, which would cause us to sync
            // unnecessarily frequently, rather than only when changing the graphic itself
            // (and cause some issues on top of that).
            MP.RegisterSyncMethod(type, "SelectGraphic", [typeof(List<>).MakeGenericType(type), typeof(int)]);
        }

        private static bool Dialog_ChooseGraphic_ReplacementButton(Rect butRect, bool doMouseoverSound, Thing thingToChange, int index, Window window)
        {
            var result = Widgets.ButtonInvisible(butRect, doMouseoverSound);
            if (!MP.IsInMultiplayer || !result)
                return result;

            window.Close();

            Dialog_ChooseGraphic_SyncChange(index, thingToChange,
                // Filter the comps before syncing them
                Find.Selector.SelectedObjects
                    .OfType<ThingWithComps>()
                    .Where(thing => thing.def == thingToChange.def)
                    .Select(thing => thing.AllComps.FirstOrDefault(x => x.GetType() == randomBuildingGraphicCompType))
                    .Where(comp => comp != null));

            return false;
        }

        private static void Dialog_ChooseGraphic_SyncChange(int index, Thing thingToChange, IEnumerable<ThingComp> compsToChange)
        {
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                foreach (var comp in compsToChange)
                {
                    randomBuildingGraphicCompChangeGraphicMethod(comp, false, index, false);
                    // ChangeGraphic does not dirty the mesh, VEF's own click does it for every changed thing
                    if (comp.parent.Spawned)
                        comp.parent.DirtyMapMesh(comp.parent.Map);
                }
            });

            thingToChange.DirtyMapMesh(thingToChange.Map);
        }

        private static IEnumerable<CodeInstruction> Dialog_ChooseGraphic_ReplaceSelectionButton(IEnumerable<CodeInstruction> instr)
        {
            // Technically no need to replace specify the argument types, but including them just in case another method with same name gets added in the future
            var targetMethod = AccessTools.DeclaredMethod(typeof(Widgets), nameof(Widgets.ButtonInvisible), [typeof(Rect), typeof(bool)]);
            var replacementMethod = AccessTools.DeclaredMethod(typeof(VanillaExpandedFramework), nameof(Dialog_ChooseGraphic_ReplacementButton));

            var type = AccessTools.TypeByName("VEF.Buildings.Dialog_ChooseGraphic");
            var thingToChangeField = AccessTools.DeclaredField(type, "thingToChange");

            // Buffer the instructions, so that we can hand them back untouched if anything we need is missing
            var instructions = instr.ToList();

            // The "i" (int) loop variable is captured by a lambda, so the compiler moved it into a display class
            // (named "<>c__DisplayClassN_0", the N changes between versions) and keeps an instance of it in a local.
            // The index of that local changes whenever VEF adds, removes or reorders locals in DoWindowContents
            // (this patch used to hard-code 5, which is a string local in the current VEF, while the display class is local 3),
            // so it can't be hard-coded.
            // Instead find it by position: the local loaded right before reading the "i" (int) field of a display class
            // nested in Dialog_ChooseGraphic has to be a local of that display class.
            FieldInfo indexField = null;
            CodeInstruction displayClassLocalLoad = null;
            var indexFieldPosition = -1;
            for (var pos = 1; pos < instructions.Count; pos++)
            {
                if (instructions[pos].opcode == OpCodes.Ldfld && instructions[pos].operand is FieldInfo { Name: "i" } field &&
                    field.FieldType == typeof(int) && field.DeclaringType?.DeclaringType == type && IsLocalLoad(instructions[pos - 1].opcode))
                {
                    indexField = field;
                    displayClassLocalLoad = instructions[pos - 1];
                    indexFieldPosition = pos;
                    break;
                }
            }

            // Only the call after the index was read is the one we want
            var callPositions = new List<int>();
            for (var pos = Math.Max(indexFieldPosition, 0); pos < instructions.Count; pos++)
            {
                if (instructions[pos].opcode == OpCodes.Call && instructions[pos].operand is MethodInfo method && method == targetMethod)
                    callPositions.Add(pos);
            }

            // If we're missing something, leave the original code as is (the dialog still works, but the change won't be synced).
            // More than one button call after the read would mean a VEF layout this patch does not know (a button after the loop would sync i == Count).
            if (targetMethod == null || replacementMethod == null || thingToChangeField == null || displayClassLocalLoad == null || callPositions.Count != 1)
            {
                Log.Warning("MPCompat :: Could not patch VEF.Buildings.Dialog_ChooseGraphic:DoWindowContents, choosing a graphic from the dialog will not be synced. " +
                    $"Found: ButtonInvisible method {targetMethod != null}, replacement method {replacementMethod != null}, thingToChange field {thingToChangeField != null}, " +
                    $"display class local {displayClassLocalLoad != null}, ButtonInvisible calls {callPositions.Count}");
                return instructions;
            }

            var result = new List<CodeInstruction>(instructions.Count + callPositions.Count * 5);
            for (var pos = 0; pos < instructions.Count; pos++)
            {
                var ci = instructions[pos];
                if (callPositions.Contains(pos))
                {
                    ci.operand = replacementMethod;

                    result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    result.Add(new CodeInstruction(OpCodes.Ldfld, thingToChangeField)); // Load in the "thingToChange" (Thing) field
                    // lab switch row 375 (wave 3, 17 Nov): off = old behaviour (hard-coded local 5)
                    if (LabOff.Row(375))
                        result.Add(new CodeInstruction(OpCodes.Ldloc_S, 5));
                    else
                    result.Add(new CodeInstruction(displayClassLocalLoad.opcode, displayClassLocalLoad.operand)); // Load in the display class local (the one found above feeding "i")
                    result.Add(new CodeInstruction(OpCodes.Ldfld, indexField)); // Load in the "i" (int) from the nested type
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0)); // Load in the instance (Dialog_ChooseGraphic)
                }

                result.Add(ci);
            }

            return result;
        }

        // Not Harmony's IsLdloc: that one may also match ldloca, and the display class is loaded by value here
        private static bool IsLocalLoad(OpCode opcode) =>
            opcode == OpCodes.Ldloc || opcode == OpCodes.Ldloc_S ||
            opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Ldloc_1 || opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Ldloc_3;

        private static void SyncCompGlower(SyncWorker sync, ref CompGlower glower)
        {
            if (sync.isWriting)
            {
                // Check if the glower's parent thing is of DummyGlower type
                if (dummyGlowerType.IsInstanceOfType(glower.parent))
                {
                    sync.Write(true);
                    // Sync the CompGlowerExtended
                    sync.Write(dummyGlowerParentCompField(glower.parent));
                }
                else
                {
                    // Handle this as normal ThingComp, letting MP sync it
                    sync.Write(false);
                    sync.Write<ThingComp>(glower);
                }
            }
            else
            {
                // Check if we're reading a normal glower or a glower
                // with a VFE dummy parent and handle appropriately.
                if (sync.Read<bool>())
                    glower = compGlowerExtendedGlowerField(sync.Read<ThingComp>());
                else
                    glower = sync.Read<ThingComp>() as CompGlower;
            }
        }

        #endregion

        #region MVCF

        // MVCF //
        // Core
        private static IEnumerable<string> mvcfEnabledFeaturesSet;

        // VerbManager
        private static FastInvokeHandler mvcfVerbManagerPawnGetter;
        private static FastInvokeHandler mvcfVerbManagerTickMethod;
        private static AccessTools.FieldRef<object, IList> mvcfVerbManagerVerbsField;

        // PawnVerbUtility
        private delegate object GetManager(Pawn p, bool createIfMissing);
        private static GetManager mvcfPawnVerbUtilityGetManager;

        // ManagedVerb
        private static FastInvokeHandler mvcfManagedVerbManagerGetter;

        // VerbWithComps
        private static AccessTools.FieldRef<object, IList> mvcfVerbWithCompsField;

        // VerbComp
        private static AccessTools.FieldRef<object, object> mvcfVerbCompParentField;

        // WorldComponent_MVCF
        private static AccessTools.FieldRef<WorldComponent> mvcfWorldCompInstanceField;
        private static AccessTools.FieldRef<WorldComponent, IList> mvcfWorldCompTickManagersField;

        // WeakReference<VerbManager>
        private static FastInvokeHandler mvcfWeakReferenceTryGetVerbManagerMethod;

        private static void PatchMVCF()
        {
            PatchingUtilities.SetupAsyncTime();

            MpCompat.harmony.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.SpawnSetup)),
                postfix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(EverybodyGetsVerbManager)));

            var type = AccessTools.TypeByName("MVCF.MVCF");
            // HashSet<string>, using it as IEnumerable<string> for a bit of extra safety in case it ever gets changed to a list or something.
            mvcfEnabledFeaturesSet = AccessTools.Field(type, "EnabledFeatures").GetValue(null) as IEnumerable<string>;
            if (mvcfEnabledFeaturesSet == null)
                Log.Warning("MPCompat :: Cannot access the list of enabled MVCF features, this may cause issues");

            type = AccessTools.TypeByName("MVCF.Utilities.PawnVerbUtility");
            mvcfPawnVerbUtilityGetManager = AccessTools.MethodDelegate<GetManager>(AccessTools.Method(type, "Manager"));

            type = AccessTools.TypeByName("MVCF.VerbManager");
            MP.RegisterSyncWorker<object>(SyncVerbManager, type, isImplicit: true);
            mvcfVerbManagerPawnGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(type, "Pawn"));
            mvcfVerbManagerTickMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(type, "Tick"));
            mvcfVerbManagerVerbsField = AccessTools.FieldRefAccess<IList>(type, "verbs");

            type = typeof(System.WeakReference<>).MakeGenericType(type);
            mvcfWeakReferenceTryGetVerbManagerMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(type, "TryGetTarget"));

            type = AccessTools.TypeByName("MVCF.ManagedVerb");
            mvcfManagedVerbManagerGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(type, "Manager"));
            MP.RegisterSyncWorker<object>(SyncManagedVerb, type, isImplicit: true);
            // Seems like selecting the Thing that holds the verb inits some stuff, so we need to set the context
            MP.RegisterSyncMethod(type, "Toggle");

            type = AccessTools.TypeByName("MVCF.VerbWithComps");
            mvcfVerbWithCompsField = AccessTools.FieldRefAccess<IList>(type, "comps");

            type = AccessTools.TypeByName("MVCF.VerbComps.VerbComp");
            mvcfVerbCompParentField = AccessTools.FieldRefAccess<object>(type, "parent");
            MP.RegisterSyncWorker<object>(SyncVerbComp, type, isImplicit: true);

            type = AccessTools.TypeByName("MVCF.VerbComps.VerbComp_Switch");
            // Switch used verb
            MP.RegisterSyncMethod(type, "Enable");

            type = AccessTools.TypeByName("MVCF.Reloading.Comps.VerbComp_Reloadable_ChangeableAmmo");
            var innerMethod = MpMethodUtil.GetLambda(type, "AmmoOptions", MethodType.Getter, null, 1);
            MP.RegisterSyncDelegate(type, innerMethod.DeclaringType.Name, innerMethod.Name);

            type = AccessTools.TypeByName("MVCF.PatchSets.PatchSet_HumanoidGizmos");
            MpCompat.RegisterLambdaDelegate(type, "GetGizmos_Postfix", 3); // Toggle fire at will
            MpCompat.RegisterLambdaDelegate(type, "GetAttackGizmos_Postfix", 4); // Interrupt Attack

            MpCompat.RegisterLambdaDelegate("MVCF.PatchSets.PatchSet_Animals", "Pawn_GetGizmos_Postfix", 0); // Also interrupt Attack

            // Changes the verb, so when called before syncing (especially if the original method is canceled by another mod) - will cause issues.
            PatchingUtilities.PatchCancelInInterfaceSetResultToTrue("MVCF.PatchSets.PatchSet_MultiVerb:Prefix_OrderForceTarget");

            // Verb ticking
            type = AccessTools.TypeByName("MVCF.WorldComponent_MVCF");
            mvcfWorldCompInstanceField = AccessTools.StaticFieldRefAccess<WorldComponent>(AccessTools.DeclaredField(type, "Instance"));
            mvcfWorldCompTickManagersField = AccessTools.FieldRefAccess<IList>(type, "TickManagers");

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(WorldComponent.WorldComponentTick)),
                transpiler: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(ReplaceTickWithConditionalTick)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick)),
                postfix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(TickVerbManagersForMap)));
        }

        // Initialize the VerbManager early, we expect it to exist on every player.
        private static void EverybodyGetsVerbManager(Pawn __instance)
        {
            // No point in doing this out of MP
            if (!MP.IsInMultiplayer)
                return;

            // In the unlikely case the feature set we got is null, we'll let it run anyway just in case.
            if (mvcfEnabledFeaturesSet == null)
            {
                try
                {
                    mvcfPawnVerbUtilityGetManager(__instance, true);
                }
                catch (NullReferenceException)
                {
                    // Ignored
                }
            }
            // If none of the features is enabled, there's not really any point in using the managers.
            else if (mvcfEnabledFeaturesSet.Any())
                mvcfPawnVerbUtilityGetManager(__instance, true);
        }

        private static void SyncVerbManager(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
                // Sync the pawn that has the VerbManager
                sync.Write((Pawn)mvcfVerbManagerPawnGetter(obj, Array.Empty<object>()));
            else
            {
                var pawn = sync.Read<Pawn>();

                // Either try getting the VerbManager from the comp, or create it if it's missing
                obj = mvcfPawnVerbUtilityGetManager(pawn, true);
                if (obj == null)
                    throw new Exception($"MpCompat :: VerbManager of {pawn} isn't initialized! NO WAY!");
            }
        }

        private static void SyncManagedVerb(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
            {
                // Get the VerbManager from inside of the ManagedVerb itself
                var verbManager = mvcfManagedVerbManagerGetter(obj);
                // Find the ManagedVerb inside of list of all verbs
                var managedVerbsList = mvcfVerbManagerVerbsField(verbManager);
                var index = managedVerbsList.IndexOf(obj);

                // Sync the index of the verb as well as the manager (if it's valid)
                sync.Write(index);
                if (index >= 0)
                    SyncVerbManager(sync, ref verbManager);
            }
            else
            {
                // Read and check if the index is valid
                var index = sync.Read<int>();

                if (index >= 0)
                {
                    // Read the verb manager
                    object verbManager = null;
                    SyncVerbManager(sync, ref verbManager);

                    // Find the ManagedVerb with specific index inside of list of all verbs
                    var managedVerbsList = mvcfVerbManagerVerbsField(verbManager);
                    obj = managedVerbsList[index];
                }
            }
        }

        private static void SyncVerbComp(SyncWorker sync, ref object verbComp)
        {
            object verb = null;

            if (sync.isWriting)
            {
                verb = mvcfVerbCompParentField(verbComp);
                var index = mvcfVerbWithCompsField(verb).IndexOf(verbComp);

                SyncManagedVerb(sync, ref verb);
                sync.Write(index);
            }
            else
            {
                SyncManagedVerb(sync, ref verb);
                var index = sync.Read<int>();

                if (index >= 0)
                {
                    verbComp = mvcfVerbWithCompsField(verb)[index];
                }
            }
        }

        private static void TickVerbManagersForMap(Map map)
        {
            // Map-specific ticking is only enabled in MP with async on.
            if (!MP.IsInMultiplayer || !PatchingUtilities.IsAsyncTime)
                return;

            var managers = mvcfWorldCompTickManagersField(mvcfWorldCompInstanceField());
            // Null or empty check
            if (managers is not { Count: > 0 })
                return;

            // out parameter
            var args = new object[1];
            foreach (var weakRef in managers)
            {
                if ((bool)mvcfWeakReferenceTryGetVerbManagerMethod(weakRef, args))
                {
                    var manager = args[0];
                    if (mvcfVerbManagerPawnGetter(manager) is Pawn pawn && pawn.MapHeld == map)
                        mvcfVerbManagerTickMethod(manager);
                }
            }
        }

        private static void TickOnlyNonMapManagers(object manager)
        {
            // Normal ticking (tied to world). Only do if not in MP, async is off,
            // the pawn is null (shouldn't happen?) or the pawn has no map.
            if (!MP.IsInMultiplayer ||
                !PatchingUtilities.IsAsyncTime ||
                mvcfVerbManagerPawnGetter(manager) is not Pawn pawn ||
                pawn.MapHeld == null)
            {
                mvcfVerbManagerTickMethod(manager);
            }
        }

        private static IEnumerable<CodeInstruction> ReplaceTickWithConditionalTick(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var target = AccessTools.DeclaredMethod("MVCF.VerbManager:Tick", Type.EmptyTypes);
            var replacement = AccessTools.DeclaredMethod(typeof(VanillaExpandedFramework), nameof(TickOnlyNonMapManagers));
            var replacedCount = 0;

            foreach (var ci in instr)
            {
                if (ci.Calls(target))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = replacement;

                    replacedCount++;
                }

                yield return ci;
            }

            const int expected = 1;
            if (replacedCount != expected)
            {
                var name = (baseMethod.DeclaringType?.Namespace).NullOrEmpty() ? baseMethod.Name : $"{baseMethod.DeclaringType!.Name}:{baseMethod.Name}";
                Log.Warning($"MPCompat :: Patched incorrect number of VerbManager.Tick calls (patched {replacedCount}, expected {expected}) for method {name}");
            }
        }

        #endregion

        #region Pipe System

        // Deconstruct
        private static Type deconstructPipeDesignatorType;
        private static AccessTools.FieldRef<Designator_Deconstruct, Def> deconstructPipeDesignatorNetDefField;
        // Pipe net manager
        private static Type pipeNetManagerType;
        private static AccessTools.FieldRef<MapComponent, IList> pipeNetManagerPipeNetsListField;
        // Pipe net
        private static AccessTools.FieldRef<object, Map> pipeNetMapField;
        private static AccessTools.FieldRef<object, Def> pipeNetDefField;

        private static FieldInfo pipeProcResultIndex, pipeProcNextProcessTick, pipeResultEachTicks;
        private static MethodInfo pipeProcSetupForChoice;
        private static PropertyInfo pipeProcChoosedResult, pipeProcProps;
        private static FieldInfo pipeProcPropsResults;
        private static AccessTools.FieldRef<object, object> pipeChooseClosureRes;
        private static AccessTools.FieldRef<object, ThingComp> pipeChooseClosureThis;

        private static void PatchPipeChooseOutput()
        {
            var type = AccessTools.TypeByName("PipeSystem.CompResourceProcessor");
            var lambda = MpMethodUtil.GetLambda(type, "PostSpawnSetup", lambdaOrdinal: 1);
            pipeProcResultIndex = AccessTools.DeclaredField(type, "resultIndex");
            pipeProcNextProcessTick = AccessTools.DeclaredField(type, "nextProcessTick");
            pipeProcSetupForChoice = AccessTools.DeclaredMethod(type, "SetupForChoice");
            pipeProcChoosedResult = AccessTools.DeclaredProperty(type, "ChoosedResult");
            pipeProcProps = AccessTools.DeclaredProperty(type, "Props");
            var propsType = AccessTools.TypeByName("PipeSystem.CompProperties_ResourceProcessor");
            pipeProcPropsResults = AccessTools.DeclaredField(propsType, "results");
            pipeResultEachTicks = AccessTools.DeclaredField(AccessTools.TypeByName("PipeSystem.CompProperties_ResourceProcessor+Result"), "eachTicks");
            pipeChooseClosureRes = AccessTools.FieldRefAccess<object, object>(AccessTools.DeclaredField(lambda.DeclaringType, "res"));
            pipeChooseClosureThis = AccessTools.FieldRefAccess<object, ThingComp>(AccessTools.DeclaredField(lambda.DeclaringType, "<>4__this"));
            MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PrePipeChooseOutput)));
            MP.RegisterSyncMethod(typeof(VanillaExpandedFramework), nameof(SyncPipeChooseOutput));
            Log.Message("[MPCompat - FULL1127 V] PipeSystem: choose output synced through SyncPipeChooseOutput");
        }

        private static bool PrePipeChooseOutput(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var comp = pipeChooseClosureThis(__instance);
            var results = (IList)pipeProcPropsResults.GetValue(pipeProcProps.GetValue(comp));
            SyncPipeChooseOutput(comp, results.IndexOf(pipeChooseClosureRes(__instance)));
            return false;
        }

        private static void SyncPipeChooseOutput(ThingComp comp, int index)
        {
            pipeProcResultIndex.SetValue(comp, index);
            pipeProcSetupForChoice.Invoke(comp, null);
            pipeProcNextProcessTick.SetValue(comp, Find.TickManager.TicksGame + (int)pipeResultEachTicks.GetValue(pipeProcChoosedResult.GetValue(comp)));
        }

        private static void PatchPipeSystem()
        {
            // Increase/decrease by 1/10
            MpCompat.RegisterLambdaMethod("PipeSystem.CompConvertToThing", "PostSpawnSetup", 0, 1, 2, 3);
            // (Dev) trigger countdown
            MpCompat.RegisterLambdaMethod("PipeSystem.CompExplosiveContent", "CompGetGizmosExtra", 0).SetDebugOnly();
            // Choose output (float menu option, closure DisplayClass24_0: res + this). cu22: the closure is not serializable (MP
            // validation failed on it), so patch the lambda and sync (comp, index) through our own method instead.
            PatchPipeChooseOutput();
            // Extract resource (0), toggle allow manual refill (2), transfer to other containers (3)
            MpCompat.RegisterLambdaMethod("PipeSystem.CompResourceStorage", "PostSpawnSetup", 0, 2, 3);
            // (Dev) fill/add 5/empty
            MpCompat.RegisterLambdaMethod("PipeSystem.CompResourceStorage", "CompGetGizmosExtra", 0, 1, 2).SetDebugOnly();
            // Spawn resource now
            MpCompat.RegisterLambdaMethod("PipeSystem.CompSpawnerOrNet", "CompGetGizmosExtra", 0).SetDebugOnly();

            // Designator
            var type = deconstructPipeDesignatorType = AccessTools.TypeByName("PipeSystem.Designator_DeconstructPipe");
            deconstructPipeDesignatorNetDefField = AccessTools.FieldRefAccess<Def>(type, "pipeNetDef");
            MP.RegisterSyncWorker<Designator_Deconstruct>(SyncDeconstructPipeDesignator, type);

            // Pipe net
            type = pipeNetManagerType = AccessTools.TypeByName("PipeSystem.PipeNetManager");
            pipeNetManagerPipeNetsListField = AccessTools.FieldRefAccess<IList>(type, "pipeNets");

            type = AccessTools.TypeByName("PipeSystem.PipeNet");
            pipeNetMapField = AccessTools.FieldRefAccess<Map>(type, "map");
            pipeNetDefField = AccessTools.FieldRefAccess<Def>(type, "def");
            MP.RegisterSyncWorker<object>(SyncPipeNet, type, true);
        }

        private static void SyncDeconstructPipeDesignator(SyncWorker sync, ref Designator_Deconstruct designator)
        {
            if (sync.isWriting)
                sync.Write(deconstructPipeDesignatorNetDefField(designator));
            else
                designator = (Designator_Deconstruct)Activator.CreateInstance(deconstructPipeDesignatorType, sync.Read<Def>());
        }

        private static void SyncPipeNet(SyncWorker sync, ref object pipeNet)
        {
            if (sync.isWriting)
            {
                // Sync null net as -1
                if (pipeNet == null)
                {
                    sync.Write(-1);
                    return;
                }

                // No map, can't get manager - log error and treat as null
                var map = pipeNetMapField(pipeNet);
                if (map == null)
                {
                    Log.Error($"MPCompat :: Trying to sync a PipeNet with a null map. PipeNet={pipeNet}");
                    sync.Write(-1);
                    return;
                }

                // No manager for map, shouldn't happen - log error and treat as null
                var manager = map.GetComponent(pipeNetManagerType);
                if (manager == null)
                {
                    Log.Error($"MPCompat :: Trying to sync a PipeNet with a map that doesn't have PipeNetManager. PipeNet={pipeNet}, Map={map}");
                    sync.Write(-1);
                    return;
                }

                var def = pipeNetDefField(pipeNet);
                var list = pipeNetManagerPipeNetsListField(manager);
                var index = -1;
                var found = false;

                foreach (var currentPipeNet in list)
                {
                    if (def == pipeNetDefField(currentPipeNet))
                    {
                        index++;
                        if (pipeNet == currentPipeNet)
                        {
                            found = true;
                            break;
                        }
                    }
                }

                if (!found)
                {
                    // We did not find the pipe net - log error and treat as null
                    Log.Error($"MPCompat :: Trying to sync a PipeNet, but it's not held by the manager. PipeNet={pipeNet}, map={map}, manager={manager}");
                    sync.Write(-1);
                }
                else
                {
                    sync.Write(index);
                    sync.Write(def);
                    sync.Write(manager);
                }
            }
            else
            {
                var index = sync.Read<int>();
                // If negative - it's null
                if (index < 0)
                    return;

                var def = sync.Read<Def>();
                var manager = sync.Read<MapComponent>();
                var list = pipeNetManagerPipeNetsListField(manager);
                var currentIndex = 0;

                foreach (var currentPipeNet in list)
                {
                    if (def == pipeNetDefField(currentPipeNet))
                    {
                        if (currentIndex == index)
                        {
                            pipeNet = currentPipeNet;
                            break;
                        }

                        currentIndex++;
                    }
                }
            }
        }

        #endregion

        #region Faction Discovery

        // Dialog_NewFactionSpawning
        private static Type newFactionSpawningDialogType;
        private static AccessTools.FieldRef<object, FactionDef> factionDefField;

        private static void PatchFactionDiscovery()
        {
            newFactionSpawningDialogType = AccessTools.TypeByName("VEF.Factions.Dialog_NewFactionSpawning");
            factionDefField = AccessTools.FieldRefAccess<FactionDef>(newFactionSpawningDialogType, "factionDef");

            MP.RegisterSyncMethod(MpMethodUtil.GetLocalFunc(newFactionSpawningDialogType, "SpawnWithBases", localFunc: "SpawnCallback"));
            MP.RegisterSyncMethod(newFactionSpawningDialogType, "SpawnWithoutBases");
            MP.RegisterSyncMethod(newFactionSpawningDialogType, "Ignore");
            MP.RegisterSyncWorker<Window>(SyncFactionDiscoveryDialog, newFactionSpawningDialogType);

            // Class 4 P0-16 + C1: keep LoadedGame.OnGameLoaded running on BOTH Host and Joiner so
            // NewFactionSpawningUtility.SpawnFactions(forcedFactions) executes symmetrically on both peers,
            // under a canonical LowestRealPlayer faction push. Suppress only Dialog_NewFactionSpawning.OpenDialog
            // on non-host while inside OnGameLoaded, preserving access from mod settings for non-host players.
            var type = AccessTools.TypeByName("VEF.Factions.VanillaExpandedFramework_GameComponentUtility_LoadedGame_Patch");
            type = AccessTools.Inner(type, "LoadedGame");
            MpCompat.harmony.Patch(AccessTools.Method(type, "OnGameLoaded"),
                prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PreOnGameLoadedTrack)),
                finalizer: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(FinalOnGameLoadedTrack)));
            MpCompat.harmony.Patch(
                AccessTools.Method(newFactionSpawningDialogType, "OpenDialog", new[] { typeof(IEnumerator<FactionDef>), typeof(FactionDef) }),
                prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(HostOnlyNewFactionDialogOnLoad)));

            // Multifaction safety for NewFactionSpawningUtility (forced spawns on load AND dialog-triggered spawns):
            // 1. IsFarEnoughFromPlayer checks all real player settlements, not just local Faction.OfPlayer.
            // 2. InitializeFaction applies ScenPartUtility.startingGoodwillRangeCache to all real player factions in loadID order.
            var spawningUtilType = AccessTools.TypeByName("VEF.Factions.NewFactionSpawningUtility");
            if (spawningUtilType != null)
            {
                var isFarEnoughM = MpMethodUtil.GetLocalFunc(spawningUtilType, "CreateSettlements", localFunc: "IsFarEnoughFromPlayer");
                if (isFarEnoughM != null)
                {
                    MpCompat.harmony.Patch(isFarEnoughM,
                        transpiler: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(TranspileIsFarEnoughFromPlayer)));
                }
                var initFactionM = AccessTools.DeclaredMethod(spawningUtilType, "InitializeFaction", new[] { typeof(Faction), typeof(FactionRelationKind) });
                var scenPartUtilType = AccessTools.TypeByName("VEF.Factions.ScenPartUtility");
                startingGoodwillCacheField = scenPartUtilType == null ? null : AccessTools.DeclaredField(scenPartUtilType, "startingGoodwillRangeCache");
                if (initFactionM != null && startingGoodwillCacheField != null)
                {
                    MpCompat.harmony.Patch(initFactionM,
                        prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PreInitializeNewFaction)));
                }
            }
        }

        private static void SyncFactionDiscoveryDialog(SyncWorker sync, ref Window window)
        {
            if (sync.isWriting)
                sync.Write(factionDefField(window));
            else
            {
                // Always read the def first, so the synced method parameters after it stay aligned
                var factionDef = sync.Read<FactionDef>();

                // For the person using the dialog, grab the existing one for that faction, as we'll need to call the method
                // on that instance to open the next dialog with new faction.
                window = Find.WindowStack.Windows.FirstOrDefault(x => x.GetType() == newFactionSpawningDialogType && factionDefField(x) == factionDef);

                if (window == null)
                {
                    // FIXES row 320: VEF 1.7's constructor is (IEnumerator<FactionDef> enumerator, FactionDef faction = null).
                    // Activator does not fill optional parameters, so pass both. Passing the def also lets the constructor
                    // read its forcedFactionData (an empty enumerator's Current is null). The instance never enters the
                    // window stack, so its Close does not run PostClose and opens nothing.
                    window = (Window)Activator.CreateInstance(
                        newFactionSpawningDialogType,
                        AccessTools.allDeclared,
                        null,
                        [new List<FactionDef>().GetEnumerator(), factionDef],
                        null);
                }
            }
        }

        private static bool inOnGameLoadedFactionDiscovery;
        private static FieldInfo startingGoodwillCacheField;

        private struct OnGameLoadedTrackState
        {
            public bool PrevFlag;
            public bool PushedFaction;
        }

        private static void PreOnGameLoadedTrack(out OnGameLoadedTrackState __state)
        {
            __state = new OnGameLoadedTrackState
            {
                PrevFlag = inOnGameLoadedFactionDiscovery,
                PushedFaction = false
            };
            inOnGameLoadedFactionDiscovery = true;
            if (MP.IsInMultiplayer)
            {
                var firstReal = FullCust3.LowestRealPlayer();
                if (firstReal != null)
                {
                    FullCust3.Push(null, firstReal);
                    __state.PushedFaction = true;
                }
            }
        }

        private static void FinalOnGameLoadedTrack(OnGameLoadedTrackState __state)
        {
            inOnGameLoadedFactionDiscovery = __state.PrevFlag;
            if (__state.PushedFaction)
                FullCust3.Pop(null);
        }

        private static bool HostOnlyNewFactionDialogOnLoad(IEnumerator<FactionDef> enumerator)
        {
            if (MP.IsInMultiplayer && !MP.IsHosting && inOnGameLoadedFactionDiscovery)
            {
                enumerator?.Dispose();
                return false;
            }
            return true;
        }

        private static bool PreInitializeNewFaction(Faction faction)
        {
            if (!MP.IsInMultiplayer || faction == null)
                return true;
            if (startingGoodwillCacheField?.GetValue(null) is Dictionary<FactionDef, IntRange> cache
                && faction.def != null && cache.TryGetValue(faction.def, out var intRange))
            {
                var realPlayers = Track2SMF.RealPlayerFactions();
                realPlayers.Sort((a, b) => a.loadID.CompareTo(b.loadID));
                for (int i = 0; i < realPlayers.Count; i++)
                {
                    var pf = realPlayers[i];
                    if (pf != null && pf != faction)
                    {
                        faction.TryAffectGoodwillWith(
                            pf,
                            intRange.RandomInRange - faction.GoodwillWith(pf),
                            canSendMessage: false,
                            canSendHostilityLetter: false);
                    }
                }
            }
            Find.FactionManager.Add(faction);
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspileIsFarEnoughFromPlayer(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = FieldV2C4Util.RewriteOfPlayerComparisons(
                list, FieldV2C4Util.MOfPlayerGetter, FieldV2C4Util.MIsRealPlayerOrOfPlayer);
            if (replaced == 0)
                Log.Warning("[MPCompat - VEF] TranspileIsFarEnoughFromPlayer matched 0 Faction.get_OfPlayer comparisons.");
            return list;
        }

        #endregion

        #region Door Teleporter

        // Dialog_RenameDoorTeleporter
        private static Type renameDoorTeleporterDialogType;
        private static ConstructorInfo renameDoorTeleporterDialogConstructor;
        private static AccessTools.FieldRef<object, ThingWithComps> renameDoorTeleporterDialogThingField;

        private static void PatchDoorTeleporter()
        {
            var type = AccessTools.TypeByName("VEF.Buildings.DoorTeleporter");
            // Destroy
            MpCompat.RegisterLambdaMethod(type, "GetDoorTeleporterGismoz", 0).SetContext(SyncContext.None);
            // Teleport to x
            MpCompat.RegisterLambdaDelegate(type, nameof(ThingWithComps.GetFloatMenuOptions), 0)[0]
                .TransformField("doorTeleporter", Serializer.New<Thing, int>(
                    t => t.thingIDNumber,
                    id =>
                    {
                        MP.TryGetThingById(id, out var thing);
                        return thing;
                    }),
                    true);

            renameDoorTeleporterDialogType = AccessTools.TypeByName("VEF.Buildings.Dialog_RenameDoorTeleporter");
            renameDoorTeleporterDialogConstructor = AccessTools.DeclaredConstructor(renameDoorTeleporterDialogType, [type]);
            renameDoorTeleporterDialogThingField = AccessTools.FieldRefAccess<ThingWithComps>(renameDoorTeleporterDialogType, "DoorTeleporter");

            PatchingUtilities.PatchPushPopRand(renameDoorTeleporterDialogConstructor);
        }

        #endregion

        #region Special Terrain

        private static Type terrainCompType;
        private static AccessTools.FieldRef<object, object> terrainCompParentField;
        private static AccessTools.FieldRef<object, IntVec3> terrainInstancePositionField;

        private static void PatchSpecialTerrain()
        {
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("VEF.Maps.SpecialTerrainList:TerrainUpdate"),
                prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(RemoveTerrainUpdateTimeBudget)));

            // Fix unsafe GetHashCode call
            terrainCompType = AccessTools.TypeByName("VEF.Maps.TerrainComp");
            terrainCompParentField = AccessTools.FieldRefAccess<object>(terrainCompType, "parent");
            terrainInstancePositionField = AccessTools.FieldRefAccess<IntVec3>("VEF.Maps.TerrainInstance:positionInt");

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("VEF.Maps.ActiveTerrainUtility:HashCodeToMod"),
                prefix: new HarmonyMethod(MpMethodUtil.MethodOf(SaferGetHashCode)));
        }

        private static void RemoveTerrainUpdateTimeBudget(ref long timeBudget)
        {
            if (MP.IsInMultiplayer)
                timeBudget = long.MaxValue; // Basically limitless time

            // The method is limited in updating a max of 1/3 of all active special terrains.
            // If we'd want to work on having a performance option of some sort, we'd have to
            // base it around amount of terrain updates per tick, instead of basing it on actual time.
        }

        private static void SaferGetHashCode(ref object obj)
        {
            if (!MP.IsInMultiplayer || obj is IntVec3)
                return;
            if (terrainCompType.IsInstanceOfType(obj))
            {
                // Use parent IntVec3 position, since it'll be safe to call GetHashCode on
                obj = terrainInstancePositionField(terrainCompParentField(obj));
                return;
            }

            Log.ErrorOnce($"MPCompat :: Potentially unsupported type for HashCodeToMod call in Multiplayer, desyncs likely to happen. Object type: {obj.GetType()}", obj.GetHashCode());
        }

        #endregion

        #region Patch Weather Overlay Effects

        private static Type weatherOverlayEffectsType;
        private static AccessTools.FieldRef<SkyOverlay, int> weatherOverlayEffectsNextDamageTickField;
        private static AccessTools.FieldRef<SkyOverlay, Dictionary<Map, int>> weatherOverlayEffectsNextDamageTickForMapField;

        private static void PatchWeatherOverlayEffects()
        {
            // It'll likely have issues with async time, as there's only 1 timer for all maps.
            weatherOverlayEffectsType = AccessTools.TypeByName("VEF.Weathers.WeatherOverlay_Effects");
            var nextDamageTickField = AccessTools.DeclaredField(weatherOverlayEffectsType, "nextDamageTick");
            var nextDamageTickForMapField = AccessTools.DeclaredField(weatherOverlayEffectsType, "nextDamageTickForMap");

            if (nextDamageTickForMapField != null)
                weatherOverlayEffectsNextDamageTickForMapField = AccessTools.FieldRefAccess<SkyOverlay, Dictionary<Map, int>>(nextDamageTickForMapField);
            else if (nextDamageTickField != null)
                weatherOverlayEffectsNextDamageTickField = AccessTools.FieldRefAccess<SkyOverlay, int>(nextDamageTickField);
            else
            {
                Log.Error("MPCompat :: VEF.Weathers.WeatherOverlay_Effects:nextDamageTick field, patch failed.");
                return;
            }

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
                postfix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(RefreshWeatherOverlayEffectCache)));
        }

        private static void RefreshWeatherOverlayEffectCache()
        {
            if (!MP.IsInMultiplayer)
                return;

            foreach (var def in DefDatabase<WeatherDef>.AllDefsListForReading)
            {
                if (def.Worker.overlays == null)
                    continue;

                foreach (var overlay in def.Worker.overlays)
                {
                    if (weatherOverlayEffectsType.IsInstanceOfType(overlay))
                    {
                        if (weatherOverlayEffectsNextDamageTickForMapField != null)
                            weatherOverlayEffectsNextDamageTickForMapField(overlay).Clear();
                        else
                            weatherOverlayEffectsNextDamageTickField(overlay) = 0;
                    }
                }
            }
        }

        #endregion

        #region Vanilla Cooking Expanded

        private static Type thoughtHediffType;

        private static void PatchCooking()
        {
            // Hediff is added the fist time MoodOffset is called, called during alert updates (not synced).
            thoughtHediffType = AccessTools.TypeByName("VEF.Cooking.Thought_Hediff");
            if (thoughtHediffType != null)
            {
                // Only apply the patch if there's actually any ThoughtDef that uses this specific hediff type.
                // No point applying a patch and having it run if it'll never actually do anything useful.
                // An example of a mod using it would be Vanilla Cooking Expanded (used for gourmet meals).
                // This also required us to run this patch late, as otherwise the DefDatabase wouldn't be initialized yet.
                if (DefDatabase<ThoughtDef>.AllDefsListForReading.Any(def => thoughtHediffType.IsAssignableFrom(def.thoughtClass)))
                    PatchingUtilities.PatchTryGainMemory(TryGainThoughtHediff);
            }
            else Log.Error("MPCompat :: Trying to patch `VEF.Cooking.Thought_Hediff`, but the type is null. Did it get moved, renamed, or removed?");
        }

        private static bool TryGainThoughtHediff(Thought_Memory thought)
        {
            if (!thoughtHediffType.IsInstanceOfType(thought))
                return false;

            // Call MoodOffset to cause the method to add hediffs, etc.
            thought.MoodOffset();
            return true;
        }

        #endregion

        #region Building stuff requiring non-construction skill

        // DefModExtension
        private static Type thingDefExtensionType;
        private static AccessTools.FieldRef<DefModExtension, object> thingDefExtensionConstructionSkillRequirementField;
        private static AccessTools.FieldRef<object, WorkTypeDef> constructionSkillRequirementWorkTypeField;
        // Temp value
        private static IConstructible lastThing;

        private static void PatchWorkGiverDeliverResources()
        {
            MethodInfo rwMethod;
            MethodInfo mpMethod;

            try
            {
                const string rwMethodPath = "RimWorld.WorkGiver_ConstructDeliverResourcesToBlueprints:NoCostFrameMakeJobFor";
                rwMethod = AccessTools.DeclaredMethod(rwMethodPath);
                if (rwMethod == null)
                    throw new MissingMethodException($"Could not access method: {rwMethodPath}");

                const string mpMethodPath = "Multiplayer.Client.OnlyConstructorsPlaceNoCostFrames:IsConstruction";
                mpMethod = AccessTools.DeclaredMethod(mpMethodPath);
                if (mpMethod == null)
                    throw new MissingMethodException($"Could not access method: {mpMethodPath}");

                thingDefExtensionType = AccessTools.TypeByName("VEF.Things.ThingDefExtension");
                thingDefExtensionConstructionSkillRequirementField= AccessTools.FieldRefAccess<object>(
                    thingDefExtensionType, "constructionSkillRequirement");
                constructionSkillRequirementWorkTypeField = AccessTools.FieldRefAccess<WorkTypeDef>(
                    "VEF.Pawns.ConstructionSkillRequirement:workType");
            }
            catch (Exception)
            {
                // Cleanup stuff that won't be ever used if exception occurs before patching.
                thingDefExtensionType = null;
                thingDefExtensionConstructionSkillRequirementField = null;
                constructionSkillRequirementWorkTypeField = null;

                throw;
            }

            MpCompat.harmony.Patch(rwMethod, prefix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PreNoCostFrameMakeJobFor)));
            MpCompat.harmony.Patch(mpMethod, postfix: new HarmonyMethod(typeof(VanillaExpandedFramework), nameof(PostIsConstruction)));
        }

        private static void PreNoCostFrameMakeJobFor(IConstructible c) => lastThing = c;

        private static void PostIsConstruction(WorkGiver w, ref bool __result)
        {
            // If __result is true, the work type was construction, so MP allowed it.
            if (__result || lastThing is not Thing thing || thing.def?.entityDefToBuild?.modExtensions == null)
            {
                lastThing = null;
                return;
            }

            // Look for the VFE def mod extension
            foreach (var extension in thing.def.entityDefToBuild.modExtensions)
            {
                if (extension != null && thingDefExtensionType.IsInstanceOfType(extension))
                {
                    // Get the construction skill requirement object
                    var constructionRequirement = thingDefExtensionConstructionSkillRequirementField(extension);
                    if (constructionRequirement == null)
                        break;

                    // Get the WorkTypeDef of the correct work requirement
                    var constructionWorkType = constructionSkillRequirementWorkTypeField(constructionRequirement);
                    // Set the result based on if the construction work type is the same as extension's work type.
                    __result = w.def.workType == constructionWorkType;

                    break;
                }
            }

            lastThing = null;
        }

        #endregion

        #region Caches

        private static void PatchStaticCaches()
        {
            // TODO: Go through Vanilla Expanded Framework's VanillaGenesExpanded.StaticCollectionsClass and clean some of those on join.
            // While not critical for fixing MP desyncs, it should help with RAM usage as many of those have data unique to a specific
            // game, and leaving it will just leave garbage data. In the context of MP it could be especially useful in case of
            // frequent (unrelated) desyncs, as the players joining in would gain more and more garbage data each time they join.
        }

        #endregion

        #region Graphic Customization Dialog

        // Dialog_GraphicCustomization
        private static Type graphicCustomizationDialogType;
        internal static AccessTools.FieldRef<Window, ThingComp> graphicCustomizationCompField;
        private static AccessTools.FieldRef<Window, ThingComp> graphicCustomizationGeneratedNamesCompField;
        private static AccessTools.FieldRef<Window, Pawn> graphicCustomizationPawnField;
        private static AccessTools.FieldRef<Window, IList> graphicCustomizationCurrentVariantsField;
        private static AccessTools.FieldRef<Window, string> graphicCustomizationCurrentNameField;

        // TextureVariant
        private static SyncType variantsListType;
        private static AccessTools.FieldRef<object, string> textureVariantTexNameField;
        private static AccessTools.FieldRef<object, string> textureVariantTextureField;
        private static AccessTools.FieldRef<object, string> textureVariantOutlineField;
        private static AccessTools.FieldRef<object, object> textureVariantTextureVariantOverrideField;
        private static AccessTools.FieldRef<object, float> textureVariantChanceOverrideField;

        // TextureVariantOverride
        private static SyncType textureVariantOverrideType;
        private static AccessTools.FieldRef<object, float> textureVariantOverrideChanceField;
        private static AccessTools.FieldRef<object, string> textureVariantOverrideGroupNameField;
        private static AccessTools.FieldRef<object, string> textureVariantOverrideTexNameField;

        private static void PatchGraphicCustomizationDialog()
        {
            var type = graphicCustomizationDialogType = AccessTools.TypeByName("VEF.Graphics.Dialog_GraphicCustomization");
            graphicCustomizationCompField = AccessTools.FieldRefAccess<ThingComp>(type, "comp");
            graphicCustomizationGeneratedNamesCompField = AccessTools.FieldRefAccess<ThingComp>(type, "compGeneratedName");
            graphicCustomizationPawnField = AccessTools.FieldRefAccess<Pawn>(type, "pawn");
            graphicCustomizationCurrentVariantsField = AccessTools.FieldRefAccess<IList>(type, "currentVariants");
            graphicCustomizationCurrentNameField = AccessTools.FieldRefAccess<string>(type, "currentName");
            // Accept customization
            MpCompat.RegisterLambdaMethod(type, nameof(Window.DoWindowContents), 0);
            MP.RegisterSyncWorker<Window>(SyncGraphicCustomizationDialog, type, true);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "DrawConfirmButton"),
                prefix: new HarmonyMethod(CloseGraphicCustomizationDialogOnAccept));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(CloseGraphicCustomizationWhenNoLongerValid));

            type = AccessTools.TypeByName("VEF.Graphics.TextureVariant");
            variantsListType = typeof(List<>).MakeGenericType(type);
            textureVariantTexNameField = AccessTools.FieldRefAccess<string>(type, "texName");
            textureVariantTextureField = AccessTools.FieldRefAccess<string>(type, "texture");
            textureVariantOutlineField = AccessTools.FieldRefAccess<string>(type, "outline");
            textureVariantChanceOverrideField = AccessTools.FieldRefAccess<float>(type, "chanceOverride");
            textureVariantTextureVariantOverrideField = AccessTools.FieldRefAccess<object>(type, "textureVariantOverride");
            MP.RegisterSyncWorker<object>(SyncTextureVariant, type, shouldConstruct: true);

            textureVariantOverrideType = type = AccessTools.TypeByName("VEF.Graphics.TextureVariantOverride");
            textureVariantOverrideChanceField = AccessTools.FieldRefAccess<float>(type, "chance");
            textureVariantOverrideGroupNameField = AccessTools.FieldRefAccess<string>(type, "groupName");
            textureVariantOverrideTexNameField = AccessTools.FieldRefAccess<string>(type, "texName");
            MP.RegisterSyncWorker<object>(SyncTextureVariantOverride, type, shouldConstruct: true);
        }

        private static void CloseGraphicCustomizationDialogOnAccept(Window __instance, ref Action action)
        {
            // The action is a synced method, and it handles closing the dialog. Since
            // the method ends up being synced the closing does not happen. This will
            // ensure that the dialog is closed when the accept button is pressed
            // and the proper method will be synced as well.
            var nonRefAction = action;
            action = (() => __instance.Close()) + nonRefAction;
        }

        private static void CloseGraphicCustomizationWhenNoLongerValid(Window __instance, ThingComp ___comp, Pawn ___pawn)
        {
            // Since the dialog doesn't pause, ensure we close it if the comp's parent
            // or the pawn ever get destroyed, despawned, or end up on different maps.
            if (MP.IsInMultiplayer && !IsGraphicCustomizationDialogValid(___comp, ___pawn))
                __instance.Close();
        }

        private static bool CancelGraphicCustomizationExecutionIfNoLongerValid(ThingComp ___comp, Pawn ___pawn)
            => !MP.IsInMultiplayer || IsGraphicCustomizationDialogValid(___comp, ___pawn);

        private static bool IsGraphicCustomizationDialogValid(ThingComp comp, Pawn pawn)
            => comp.parent != null && pawn != null &&
               comp.parent.Spawned && pawn.Spawned &&
               !comp.parent.Destroyed && !pawn.Destroyed &&
               !pawn.Dead && comp.parent.Map == pawn.Map;

        private static void SyncGraphicCustomizationDialog(SyncWorker sync, ref Window dialog)
        {
            ThingComp comp = null;

            if (sync.isWriting)
            {
                sync.Write(graphicCustomizationCompField(dialog));
            }
            else
            {
                // Skip constructor since it has a bunch of initialization we don't care about.
                dialog = (Window)FormatterServices.GetUninitializedObject(graphicCustomizationDialogType);

                comp = sync.Read<ThingComp>();
                graphicCustomizationCompField(dialog) = comp;
            }

            SyncGraphicCustomizationDialog(sync, ref dialog, comp);
        }

        internal static void SyncGraphicCustomizationDialog(SyncWorker sync, ref Window dialog, ThingComp graphicCustomizationComp)
        {
            if (sync.isWriting)
            {
                sync.Write(graphicCustomizationPawnField(dialog));
                sync.Write(graphicCustomizationCurrentVariantsField(dialog), variantsListType);
                sync.Write(graphicCustomizationCurrentNameField(dialog));
            }
            else
            {
                graphicCustomizationGeneratedNamesCompField(dialog) = graphicCustomizationComp?.parent.GetComp<CompGeneratedNames>();
                graphicCustomizationPawnField(dialog) = sync.Read<Pawn>();
                graphicCustomizationCurrentVariantsField(dialog) = sync.Read<IList>(variantsListType);
                graphicCustomizationCurrentNameField(dialog) = sync.Read<string>();
            }
        }

        private static void SyncTextureVariant(SyncWorker sync, ref object variant)
        {
            if (sync.isWriting)
            {
                if (variant == null)
                {
                    sync.Write(false);
                    return;
                }

                sync.Write(true);

                sync.Write(textureVariantTexNameField(variant));
                sync.Write(textureVariantTextureField(variant));
                sync.Write(textureVariantOutlineField(variant));
                sync.Write(textureVariantTextureVariantOverrideField(variant), textureVariantOverrideType);
                sync.Write(textureVariantChanceOverrideField(variant));
            }
            else if (sync.Read<bool>())
            {
                textureVariantTexNameField(variant) = sync.Read<string>();
                textureVariantTextureField(variant) = sync.Read<string>();
                textureVariantOutlineField(variant) = sync.Read<string>();
                textureVariantTextureVariantOverrideField(variant) = sync.Read<object>(textureVariantOverrideType);
                textureVariantChanceOverrideField(variant) = sync.Read<float>();
            }
        }

        private static void SyncTextureVariantOverride(SyncWorker sync, ref object variantOverride)
        {
            if (sync.isWriting)
            {
                if (variantOverride == null)
                {
                    sync.Write(false);
                    return;
                }

                sync.Write(true);
                sync.Write(textureVariantOverrideChanceField(variantOverride));
                sync.Write(textureVariantOverrideGroupNameField(variantOverride));
                sync.Write(textureVariantOverrideTexNameField(variantOverride));
            }
            else if (sync.Read<bool>())
            {
                textureVariantOverrideChanceField(variantOverride) = sync.Read<float>();
                textureVariantOverrideGroupNameField(variantOverride) = sync.Read<string>();
                textureVariantOverrideTexNameField(variantOverride) = sync.Read<string>();
            }
        }

        #endregion

        #region Drafted AI

        private static FastInvokeHandler getDraftedActionDataMethod;
        private static FastInvokeHandler draftedActionDataGetPawnMethod;

        private static void PatchDraftedAi()
        {
            // Drafted AI is used by player controlled insectoids,
            // and allows the player to toggle hunt mode (search
            // and destroy) as well as toggling specific/all
            // abilities to be autocasted.

            getDraftedActionDataMethod = MethodInvoker.GetHandler(
                AccessTools.DeclaredMethod("VEF.AI.DraftedActionHolder:GetData"));
            draftedActionDataGetPawnMethod = MethodInvoker.GetHandler(
                AccessTools.DeclaredPropertyGetter("VEF.AI.DraftedActionData:Pawn"));

            var type = AccessTools.TypeByName("VEF.AI.DraftedActionData");
            MP.RegisterSyncMethod(type, "ToggleHuntMode");
            MP.RegisterSyncMethod(type, "ToggleAutoForAll");
            MP.RegisterSyncMethod(type, "ToggleAutoCastFor");
            MP.RegisterSyncWorker<object>(SyncDraftedActionData, type);
        }

        private static void SyncDraftedActionData(SyncWorker sync, ref object draftedActionData)
        {
            if (sync.isWriting)
            {
                if (draftedActionData == null)
                    sync.Write((Pawn)null);
                else
                    sync.Write((Pawn)draftedActionDataGetPawnMethod(draftedActionData));
            }
            else
            {
                var pawn = sync.Read<Pawn>();
                if (pawn != null)
                    draftedActionData = getDraftedActionDataMethod(null, pawn);
            }
        }

        #endregion

        #region Thing spawning on map generation (ObjectSpawnsDef)

        private static void PatchMapObjectGeneration()
        {
            // When calling "LongEventHandler.ExecuteWhenFinished" inside a
            // "MapGenerator:GenerateMap" call the seed will differ between
            // players. Is this something we should look into in MP itself?
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("VEF.Maps.VanillaExpandedFramework_MapGenerator_GenerateMap_Patch:DoMapSpawns"),
                prefix: new HarmonyMethod(PreDoSpawns),
                finalizer: new HarmonyMethod(PostDoSpawns));
        }

        private static void PreDoSpawns(Map map)
        {
            if (MP.IsInMultiplayer)
                Rand.PushState(Gen.HashCombineInt(Gen.HashCombineInt(map.uniqueID, map.Tile), Find.TickManager.TicksGame));
        }

        private static void PostDoSpawns()
        {
            if (MP.IsInMultiplayer)
                Rand.PopState();
        }

        #endregion

        #region Wave 2A VEF Determinism & Sync Fixes (VEF-1..VEF-12)

        internal static bool AutoDoorLockableRegistered;
        private static ConstructorInfo vefAutoDoorValueCtor;
        private static FieldInfo vefAutoDoorValueKeyField;

        private static AccessTools.FieldRef<UniqueIDsManager, int> nextThingIdRef;
        private static FieldInfo mpUseLocalIdsOverrideField;
        [ThreadStatic] private static bool inVefGenePostLoad;
        private static FieldInfo undergroundDispMapField;
        private static FieldInfo questGiverManagerDefField;
        private static FieldInfo questGiverDefOnlySpecifiedField;
        private static FieldInfo shieldBubbleFirstTimeField;
        private static FieldInfo shieldFieldByMapsField;
        private static FieldInfo caravansToFollowField;
        private static FieldInfo specialTerrainIndexField;
        private static FieldInfo specialTerrainCyclesField;
        private static FieldInfo specialTerrainDirtyField;
        private static FieldInfo specialTerrainDictField;
        private static FieldInfo specialTerrainArrayField;
        private static Type specialTerrainInstanceType;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MapComponent, System.Runtime.CompilerServices.StrongBox<int>> loadedSpecialTerrainIndex = new();

        private struct VefScalingRegenState
        {
            public float prevHealthMult;
            public bool wasComputed;
        }

        private static FieldInfo vefCacheCanBeRecalculatedField;
        private static Func<object, Pawn> vefGetScalingPawn;
        private static Func<object, float> vefGetScalingHealthMult;
        private static Func<object, bool> vefGetScalingComputed;
        private static Func<Pawn, bool, bool, object> vefGetPawnDataCacheFn;
        private static MethodInfo vefGetPawnDataCacheMethod;
        private static AccessTools.FieldRef<HediffSet, float> hediffSetCachedBleedRateRef;
        private static Type vefOutpostType;
        private static PropertyInfo vefOutpostAllPawnsProp;
        private static FieldInfo vefDirtySpawnedField;

        private static void PatchWave2AVefFixes()
        {
            var self = typeof(VanillaExpandedFramework);
            int patched = 0;

            // VEF-1: CompGlowerExtended.UpdateGlower ID-neutral DummyGlower creation with deterministic negative thingIDNumber
            var glowerExtT = AccessTools.TypeByName("VEF.Buildings.CompGlowerExtended");
            var nextThingIdF = AccessTools.DeclaredField(typeof(UniqueIDsManager), "nextThingID");
            if (glowerExtT != null && nextThingIdF != null)
            {
                nextThingIdRef = AccessTools.FieldRefAccess<UniqueIDsManager, int>(nextThingIdF);
                var mpUniqueIdsT = AccessTools.TypeByName("Multiplayer.Client.Patches.UniqueIdsPatch");
                mpUseLocalIdsOverrideField = mpUniqueIdsT == null ? null : AccessTools.Field(mpUniqueIdsT, "useLocalIdsOverride");

                var updateGlowerM = AccessTools.DeclaredMethod(glowerExtT, "UpdateGlower", new[] { typeof(int), typeof(bool) });
                if (Track2SMF.Patch(updateGlowerM, self, transpiler: nameof(TranspileGlowerUpdateDummyMake),
                    label: "VEF CompGlowerExtended.UpdateGlower"))
                    patched++;
            }

            // VEF-2: Guard VanillaExpandedFramework_Gene_ExposeData_Patch.Postfix during PostLoadInit so AddHediff/GainAbility do not mutate while caches rebuild
            var geneExposePost = AccessTools.DeclaredMethod("VEF.Genes.VanillaExpandedFramework_Gene_ExposeData_Patch:Postfix", new[] { typeof(Gene) });
            if (geneExposePost != null)
            {
                if (Track2SMF.Patch(geneExposePost, self, prefix: nameof(PreVefGeneExposePost), finalizer: nameof(FinVefGeneExposePost),
                    prefixPriority: Priority.First, label: "VEF Gene_ExposeData_Patch.Postfix"))
                    patched++;

                var addHediffM = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.AddHediff),
                    new[] { typeof(HediffDef), typeof(BodyPartRecord), typeof(DamageInfo?), typeof(DamageWorker.DamageResult) });
                if (Track2SMF.Patch(addHediffM, self, prefix: nameof(PreSkipHediffInVefGeneLoad), prefixPriority: Priority.First,
                    label: "VEF Pawn_HealthTracker.AddHediff gene PostLoad guard"))
                    patched++;

                var gainAbilityM = AccessTools.DeclaredMethod(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.GainAbility),
                    new[] { typeof(AbilityDef) });
                if (Track2SMF.Patch(gainAbilityM, self, prefix: nameof(PreSkipAbilityInVefGeneLoad), prefixPriority: Priority.First,
                    label: "VEF Pawn_AbilityTracker.GainAbility gene PostLoad guard"))
                    patched++;
            }

            // VEF-3: GaussProjectile.TickInterval isolated Rand.Range
            var gaussTickM = AccessTools.DeclaredMethod("VEF.Weapons.GaussProjectile:TickInterval", new[] { typeof(int) });
            if (Track2SMF.Patch(gaussTickM, typeof(Wave1PlatformDeterminism),
                transpiler: nameof(Wave1PlatformDeterminism.TranspileRandRangeToIsolated),
                label: "VEF GaussProjectile.TickInterval"))
                patched++;

            // VEF-4: MonsterAttributeUtility.PostPawnSpawn Find.CurrentMap -> pawn.Map
            var monsterPostSpawnM = AccessTools.DeclaredMethod("VEF.Monsters.MonsterAttributeUtility:PostPawnSpawn", new[] { typeof(Pawn) });
            if (Track2SMF.Patch(monsterPostSpawnM, self, transpiler: nameof(TranspileMonsterPostPawnSpawn),
                label: "VEF MonsterAttributeUtility.PostPawnSpawn"))
                patched++;

            // VEF-5: Plant_Blooming (0,1 debug; 2,3,4,5) & MinifiedFlower (0,1,2 debug) gizmos
            var bloomingT = AccessTools.TypeByName("VEF.Plants.Plant_Blooming");
            if (bloomingT != null)
            {
                MpCompat.RegisterLambdaMethod(bloomingT, "GetGizmos", 0, 1).SetDebugOnly();
                MpCompat.RegisterLambdaMethod(bloomingT, "GetGizmos", 2, 3, 4, 5);
                patched++;
            }
            var minifiedFlowerT = AccessTools.TypeByName("VEF.Plants.MinifiedFlower");
            if (minifiedFlowerT != null)
            {
                MpCompat.RegisterLambdaMethod(minifiedFlowerT, "GetGizmos", 0, 1, 2).SetDebugOnly();
                patched++;
            }

            // VEF-7: Register VEF.Buildings.Building_AutoDoorLockable unconditionally (guarded against double-registration with RimEffectCore)
            if (RegisterVefAutoDoorLockable())
                patched++;

            // VEF-8: KCSG.UndergroundRoom.UndergroundManager.Enter ExecuteWhenFinished lambda deterministic Rand seed
            var ugMgrT = AccessTools.TypeByName("KCSG.UndergroundRoom.UndergroundManager");
            if (ugMgrT != null)
            {
                MethodInfo enterLambda = null;
                try { enterLambda = MpMethodUtil.GetLambda(ugMgrT, "Enter", lambdaOrdinal: 2); }
                catch { }
                if (enterLambda != null)
                {
                    undergroundDispMapField = AccessTools.Field(enterLambda.DeclaringType, "map");
                    if (undergroundDispMapField != null && Track2SMF.Patch(enterLambda, self,
                        prefix: nameof(PreUndergroundEnterLambda), finalizer: nameof(FinUndergroundEnterLambda),
                        prefixPriority: Priority.First, label: "KCSG UndergroundManager.<Enter>b__2"))
                        patched++;
                }
            }

            // VEF-9: VEF.Storyteller.QuestWorker.GenerateQuests copy onlySpecifiedQuests before mutating
            var qwT = AccessTools.TypeByName("VEF.Storyteller.QuestWorker");
            var qgmT = AccessTools.TypeByName("VEF.Storyteller.QuestGiverManager");
            var qgdT = AccessTools.TypeByName("VEF.Storyteller.QuestGiverDef");
            if (qwT != null && qgmT != null && qgdT != null)
            {
                questGiverManagerDefField = AccessTools.Field(qgmT, "def");
                questGiverDefOnlySpecifiedField = AccessTools.Field(qgdT, "onlySpecifiedQuests");
                var genQuestsM = AccessTools.DeclaredMethod(qwT, "GenerateQuests", new[] { qgmT });
                if (genQuestsM != null && questGiverManagerDefField != null && questGiverDefOnlySpecifiedField != null)
                {
                    if (Track2SMF.Patch(genQuestsM, self, prefix: nameof(PreGenerateQuests), finalizer: nameof(FinGenerateQuests),
                        prefixPriority: Priority.First, label: "VEF QuestWorker.GenerateQuests"))
                        patched++;
                }
            }

            // VEF-10: CompShieldBubble.PostExposeData preserve firstTime during Scribe.mode == Saving
            var shieldBubbleT = AccessTools.TypeByName("VEF.Apparels.CompShieldBubble");
            if (shieldBubbleT != null)
            {
                shieldBubbleFirstTimeField = AccessTools.Field(shieldBubbleT, "firstTime");
                var bubbleExposeM = AccessTools.DeclaredMethod(shieldBubbleT, "PostExposeData", Type.EmptyTypes);
                if (bubbleExposeM != null && shieldBubbleFirstTimeField != null)
                {
                    if (Track2SMF.Patch(bubbleExposeM, self, transpiler: nameof(TranspileShieldBubbleExpose),
                        label: "VEF CompShieldBubble.PostExposeData"))
                        patched++;
                }
            }

            // VEF-11: Static cache resets (CompShieldField.listerShieldGensByMaps + Caravan_PathFollower_ExposeData_Patch.caravansToFollow)
            var shieldFieldT = AccessTools.TypeByName("VEF.Apparels.CompShieldField");
            shieldFieldByMapsField = shieldFieldT == null ? null : AccessTools.Field(shieldFieldT, "listerShieldGensByMaps");
            var caravanPatchT = AccessTools.TypeByName("VEF.Planet.VanillaExpandedFramework_Caravan_PathFollower_ExposeData_Patch");
            caravansToFollowField = caravanPatchT == null ? null : AccessTools.Field(caravanPatchT, "caravansToFollow");
            if (shieldFieldByMapsField != null || caravansToFollowField != null)
            {
                Track2SMF.RegisterReset(ResetVefWave2AStatics);
                patched++;
            }

            // VEF-12a: SpecialTerrainList.ExposeData scribe index & cycles in MP + restore index after FinalizeInit.Reset()
            var specialTerrainT = AccessTools.TypeByName("VEF.Maps.SpecialTerrainList");
            if (specialTerrainT != null)
            {
                specialTerrainIndexField = AccessTools.Field(specialTerrainT, "index");
                specialTerrainCyclesField = AccessTools.Field(specialTerrainT, "cycles");
                specialTerrainDirtyField = AccessTools.Field(specialTerrainT, "dirty");
                specialTerrainDictField = AccessTools.Field(specialTerrainT, "terrains");
                specialTerrainArrayField = AccessTools.Field(specialTerrainT, "terrainsArray");
                specialTerrainInstanceType = AccessTools.TypeByName("VEF.Maps.TerrainInstance");

                var stExposeM = AccessTools.DeclaredMethod(specialTerrainT, "ExposeData", Type.EmptyTypes);
                if (stExposeM != null && specialTerrainIndexField != null && specialTerrainCyclesField != null)
                {
                    if (Track2SMF.Patch(stExposeM, self, postfix: nameof(PostSpecialTerrainExpose),
                        label: "VEF SpecialTerrainList.ExposeData"))
                        patched++;
                }

                var stFinalizeM = AccessTools.DeclaredMethod(specialTerrainT, "FinalizeInit", Type.EmptyTypes);
                if (stFinalizeM != null && specialTerrainIndexField != null && specialTerrainDirtyField != null
                    && specialTerrainDictField != null && specialTerrainArrayField != null && specialTerrainInstanceType != null)
                {
                    if (Track2SMF.Patch(stFinalizeM, self, postfix: nameof(PostSpecialTerrainFinalizeInit),
                        label: "VEF SpecialTerrainList.FinalizeInit"))
                        patched++;
                }
            }

            // VEF-12b: Outposts.Outpost.Deliver_PackAnimal replace Faction.OfPlayer -> this.Faction ?? Faction.OfPlayer
            var outpostT = AccessTools.TypeByName("Outposts.Outpost");
            var deliverPackM = outpostT == null ? null : AccessTools.DeclaredMethod(outpostT, "Deliver_PackAnimal");
            if (deliverPackM != null && Track2SMF.Patch(deliverPackM, self, transpiler: nameof(TranspileOutpostDeliverPackAnimal),
                label: "VEF Outposts.Outpost.Deliver_PackAnimal"))
                patched++;

            // VEF-13: AestheticScaling CachedPawnData post-load & re-entrancy pain/consciousness cache parity.
            // During Game.LoadGame or re-entrant GetStatValue calls (cacheCanBeRecalculated == false),
            // CachedPawnData.RegenerateCache returns false leaving healthMultiplier == 1f; HediffSet.PainTotal and
            // PawnCapacitiesHandler can cache wrong pain/consciousness permanently unless invalidated when
            // healthMultiplier resolves and deterministically refreshed after Game.LoadGame.
            var cachedPawnDataT = AccessTools.TypeByName("VEF.AestheticScaling.CachedPawnData");
            var pawnDataCacheT = AccessTools.TypeByName("VEF.AestheticScaling.PawnDataCache");
            if (cachedPawnDataT != null && pawnDataCacheT != null)
            {
                vefCacheCanBeRecalculatedField = AccessTools.Field(cachedPawnDataT, "cacheCanBeRecalculated");
                var pawnF = AccessTools.Field(cachedPawnDataT, "pawn");
                var healthMultF = AccessTools.Field(cachedPawnDataT, "healthMultiplier");
                var computedF = AccessTools.Field(cachedPawnDataT, "computed");
                var regenM = AccessTools.DeclaredMethod(cachedPawnDataT, "RegenerateCache", Type.EmptyTypes);
                var markDirtyM = AccessTools.DeclaredMethod(cachedPawnDataT, "MarkDirty", Type.EmptyTypes);
                var slowUpdateT = AccessTools.TypeByName("VEF.AestheticScaling.CachedPawnDataSlowUpdate");
                var slowUpdateM = slowUpdateT == null ? null : AccessTools.DeclaredMethod(slowUpdateT, "GameComponentUpdate", Type.EmptyTypes);
                var slowTickM = slowUpdateT == null ? null : AccessTools.DeclaredMethod(slowUpdateT, "GameComponentTick", Type.EmptyTypes);
                vefDirtySpawnedField = slowUpdateT == null ? null : AccessTools.Field(slowUpdateT, "dirtySpawned");
                vefOutpostType = AccessTools.TypeByName("Outposts.Outpost");
                vefOutpostAllPawnsProp = vefOutpostType == null ? null : AccessTools.Property(vefOutpostType, "AllPawns");
                vefGetPawnDataCacheMethod = AccessTools.DeclaredMethod(pawnDataCacheT, "GetPawnDataCache",
                    new[] { typeof(Pawn), typeof(bool), typeof(bool) });
                var bleedF = AccessTools.DeclaredField(typeof(HediffSet), "cachedBleedRate");
                if (bleedF != null)
                    hediffSetCachedBleedRateRef = AccessTools.FieldRefAccess<HediffSet, float>(bleedF);

                if (pawnF != null && healthMultF != null && computedF != null && regenM != null && vefGetPawnDataCacheMethod != null)
                {
                    vefGetScalingPawn = BuildFieldGetter<Pawn>(cachedPawnDataT, pawnF);
                    vefGetScalingHealthMult = BuildFieldGetter<float>(cachedPawnDataT, healthMultF);
                    vefGetScalingComputed = BuildFieldGetter<bool>(cachedPawnDataT, computedF);
                    try
                    {
                        vefGetPawnDataCacheFn = (Func<Pawn, bool, bool, object>)Delegate.CreateDelegate(
                            typeof(Func<Pawn, bool, bool, object>), vefGetPawnDataCacheMethod);
                    }
                    catch
                    {
                        vefGetPawnDataCacheFn = null;
                    }

                    if (Track2SMF.Patch(regenM, self, prefix: nameof(PreVefRegenerateCache),
                        postfix: nameof(PostVefRegenerateCache), label: "VEF CachedPawnData.RegenerateCache"))
                        patched++;

                    if (markDirtyM != null && Track2SMF.Patch(markDirtyM, self,
                        postfix: nameof(PostVefScalingMarkDirty), label: "VEF CachedPawnData.MarkDirty"))
                        patched++;

                    if (slowUpdateM != null && Track2SMF.Patch(slowUpdateM, self,
                        prefix: nameof(PreSkipVefSlowUpdateInMp), label: "VEF CachedPawnDataSlowUpdate.GameComponentUpdate"))
                        patched++;

                    if (slowTickM != null && vefDirtySpawnedField != null && Track2SMF.Patch(slowTickM, self,
                        prefix: nameof(PreVefSlowTickDrainDirty), label: "VEF CachedPawnDataSlowUpdate.GameComponentTick"))
                        patched++;

                    var loadGameM = AccessTools.DeclaredMethod(typeof(Game), nameof(Game.LoadGame), Type.EmptyTypes);
                    if (Track2SMF.Patch(loadGameM, self, postfix: nameof(PostGameLoadRefreshVefScaling),
                        label: "VEF Game.LoadGame CachedPawnData refresh"))
                        patched++;
                }
            }

            Log.Message($"[MPCompat - VEF Wave2A] patched {patched} VEF-1..VEF-13 sites.");
        }

        private static Func<object, T> BuildFieldGetter<T>(Type ownerType, FieldInfo field)
        {
            var objParam = System.Linq.Expressions.Expression.Parameter(typeof(object), "o");
            var cast = System.Linq.Expressions.Expression.Convert(objParam, ownerType);
            var access = System.Linq.Expressions.Expression.Field(cast, field);
            var result = typeof(T) == field.FieldType
                ? (System.Linq.Expressions.Expression)access
                : System.Linq.Expressions.Expression.Convert(access, typeof(T));
            return System.Linq.Expressions.Expression.Lambda<Func<object, T>>(result, objParam).Compile();
        }

        private static void InvalidateVefScalingHealthCaches(Pawn pawn)
        {
            var health = pawn?.health;
            var hediffSet = health?.hediffSet;
            if (hediffSet == null)
                return;
            hediffSet.DirtyPainCache();
            if (hediffSetCachedBleedRateRef != null)
                hediffSetCachedBleedRateRef(hediffSet) = -1f;
            health.capacities?.Notify_CapacityLevelsDirty();
            health.summaryHealth?.Notify_HealthChanged();
        }

        private static bool PreSkipVefSlowUpdateInMp()
        {
            // Skip frame-rate-dependent GameComponentUpdate() draining in MP so peers never consume
            // dirtySpawned -> computed=true transitions on different frame boundaries; GameComponentTick drains deterministically.
            return !MP.IsInMultiplayer;
        }

        private static void PreVefSlowTickDrainDirty()
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive || vefDirtySpawnedField == null)
                return;
            if (vefDirtySpawnedField.GetValue(null) is not HashSet<Pawn> dirty || dirty.Count == 0)
                return;

            var ordered = new List<Pawn>(dirty.Count);
            foreach (var p in dirty)
            {
                if (p != null)
                    ordered.Add(p);
            }
            dirty.Clear();
            ordered.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));

            for (int i = 0; i < ordered.Count; i++)
            {
                var pawn = ordered[i];
                if (pawn.Discarded || pawn.Destroyed)
                    continue;
                if (vefGetPawnDataCacheFn != null)
                    vefGetPawnDataCacheFn(pawn, false, true);
                else
                    vefGetPawnDataCacheMethod?.Invoke(null, new object[] { pawn, false, true });
            }
        }

        private static void PostVefScalingMarkDirty(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.InInterface || Scribe.mode != LoadSaveMode.Inactive || __instance == null || vefGetScalingPawn == null)
                return;
            InvalidateVefScalingHealthCaches(vefGetScalingPawn(__instance));
        }

        private static void PreVefRegenerateCache(object __instance, out VefScalingRegenState __state)
        {
            if (__instance == null || vefGetScalingHealthMult == null || vefGetScalingComputed == null)
            {
                __state = default;
                return;
            }
            __state = new VefScalingRegenState
            {
                prevHealthMult = vefGetScalingHealthMult(__instance),
                wasComputed = vefGetScalingComputed(__instance),
            };
        }

        private static void PostVefRegenerateCache(object __instance, bool __result, VefScalingRegenState __state)
        {
            // Never mutate simulation health caches from render/UI (MP.InInterface) or mid-Scribe load;
            // GameComponentUpdate is skipped in MP and drained deterministically in GameComponentTick.
            if (!__result || !MP.IsInMultiplayer || MP.InInterface || Scribe.mode != LoadSaveMode.Inactive || __instance == null || vefGetScalingHealthMult == null || vefGetScalingPawn == null)
                return;
            float newMult = vefGetScalingHealthMult(__instance);
            if (!__state.wasComputed || Math.Abs(newMult - __state.prevHealthMult) > 1e-6f)
            {
                InvalidateVefScalingHealthCaches(vefGetScalingPawn(__instance));
            }
        }

        private static void PostGameLoadRefreshVefScaling()
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive || Current.Game == null)
                return;
            if (vefGetPawnDataCacheFn == null && vefGetPawnDataCacheMethod == null)
                return;

            // Root_Play.Start loads initial MP joins/replays via QueueLongEvent(..., doAsynchronously: true)
            // where UnityData.IsInMainThread is false, causing VEF's PawnScaling.ScalingData() and
            // PawnDataCache.GetPawnDataCache() to skip RegenerateCache() and leave healthMultiplier == 1f.
            // Dispatch onto the main thread via ExecuteWhenFinished (runs before Loader.PostLoad and before tick 1).
            if (!UnityData.IsInMainThread)
            {
                LongEventHandler.ExecuteWhenFinished(RunPostLoadRefreshVefScaling);
                return;
            }
            RunPostLoadRefreshVefScaling();
        }

        private static void RunPostLoadRefreshVefScaling()
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive || Current.Game == null)
                return;
            if (vefGetPawnDataCacheFn == null && vefGetPawnDataCacheMethod == null)
                return;

            var seen = new HashSet<Pawn>();
            var pawns = new List<Pawn>();
            void AddPawn(Pawn p)
            {
                if (p != null && seen.Add(p))
                    pawns.Add(p);
            }

            var maps = Find.Maps;
            if (maps != null)
            {
                var tmpMapPawns = new List<Pawn>();
                for (int i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map == null) continue;
                    var allMapPawns = map.mapPawns?.AllPawns;
                    if (allMapPawns != null)
                    {
                        for (int j = 0; j < allMapPawns.Count; j++)
                            AddPawn(allMapPawns[j]);
                    }
                    tmpMapPawns.Clear();
                    ThingOwnerUtility.GetAllThingsRecursively(map, ThingRequest.ForGroup(ThingRequestGroup.Pawn),
                        tmpMapPawns, allowUnreal: true);
                    for (int j = 0; j < tmpMapPawns.Count; j++)
                        AddPawn(tmpMapPawns[j]);
                    var corpses = map.listerThings?.ThingsInGroup(ThingRequestGroup.Corpse);
                    if (corpses != null)
                    {
                        for (int j = 0; j < corpses.Count; j++)
                        {
                            if (corpses[j] is Corpse c && c.InnerPawn != null)
                                AddPawn(c.InnerPawn);
                        }
                    }
                }
            }

            var worldPawns = Find.WorldPawns?.AllPawnsAliveOrDead;
            if (worldPawns != null)
            {
                for (int i = 0; i < worldPawns.Count; i++)
                    AddPawn(worldPawns[i]);
            }

            var caravans = Find.WorldObjects?.Caravans;
            if (caravans != null)
            {
                for (int i = 0; i < caravans.Count; i++)
                {
                    var cp = caravans[i]?.PawnsListForReading;
                    if (cp == null) continue;
                    for (int j = 0; j < cp.Count; j++)
                        AddPawn(cp[j]);
                }
            }

            // Cover boarded VehicleCaravan passengers, AerialVehicleInFlight, TravellingTransporters,
            // StashedVehicle, Settlement_TraderTracker, DownedRefugeeComp, PrisonerWillingToJoinComp, SitePart.things.
            var world = Find.World;
            if (world != null)
            {
                try
                {
                    var tmpWorldThings = new List<Thing>();
                    ThingOwnerUtility.GetAllThingsRecursively(world, tmpWorldThings, allowUnreal: true);
                    for (int i = 0; i < tmpWorldThings.Count; i++)
                    {
                        if (tmpWorldThings[i] is Pawn wp)
                            AddPawn(wp);
                        else if (tmpWorldThings[i] is Corpse wc && wc.InnerPawn != null)
                            AddPawn(wc.InnerPawn);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[MPCompat - VEF-13] World recursive pawn scan skipped due to modded holder error: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // Cover in-flight Odyssey Gravship pawns.
            try
            {
                var gravshipPawns = Find.CurrentGravship?.Pawns;
                if (gravshipPawns != null)
                {
                    foreach (var gp in gravshipPawns)
                        AddPawn(gp);
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[MPCompat - VEF-13] Gravship pawn scan skipped: {ex.GetType().Name}: {ex.Message}");
            }

            // Cover temporary world/quest pawns.
            var tempPawns = PawnsFinder.Temporary;
            if (tempPawns != null)
            {
                for (int i = 0; i < tempPawns.Count; i++)
                    AddPawn(tempPawns[i]);
            }

            // Cover VEF Outposts.Outpost occupants (removed from WorldPawns and stored in private List<Pawn>).
            var allWorldObjects = Find.WorldObjects?.AllWorldObjects;
            if (allWorldObjects != null && vefOutpostType != null && vefOutpostAllPawnsProp != null)
            {
                for (int i = 0; i < allWorldObjects.Count; i++)
                {
                    var wo = allWorldObjects[i];
                    if (wo == null || !vefOutpostType.IsInstanceOfType(wo))
                        continue;
                    try
                    {
                        if (vefOutpostAllPawnsProp.GetValue(wo) is IEnumerable<Pawn> opPawns)
                        {
                            foreach (var op in opPawns)
                                AddPawn(op);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[MPCompat - VEF-13] Outpost pawn scan skipped for {wo}: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            if (pawns.Count == 0)
                return;

            pawns.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));

            if (vefCacheCanBeRecalculatedField != null)
                vefCacheCanBeRecalculatedField.SetValue(null, true);

            int refreshed = 0;
            int scaledCount = 0;
            int dirtyCount = 0;
            int errorCount = 0;
            var woundedSamples = new List<string>(4);
            Rand.PushState(0x56454653);
            try
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var pawn = pawns[i];
                    if (pawn.Destroyed || pawn.def == null || pawn.RaceProps == null || pawn.ageTracker == null)
                        continue;
                    if (pawn.needs == null && !pawn.Dead)
                        continue;

                    try
                    {
                        object data = vefGetPawnDataCacheFn != null
                            ? vefGetPawnDataCacheFn(pawn, true, true)
                            : vefGetPawnDataCacheMethod.Invoke(null, new object[] { pawn, true, true });
                        refreshed++;
                        float mult = (data != null && vefGetScalingHealthMult != null) ? vefGetScalingHealthMult(data) : 1f;
                        bool isScaled = Math.Abs(mult - 1f) > 1e-6f;
                        if (isScaled)
                            scaledCount++;

                        var hediffSet = pawn.health?.hediffSet;
                        if (hediffSet?.hediffs != null && hediffSet.hediffs.Count > 0)
                        {
                            InvalidateVefScalingHealthCaches(pawn);
                            dirtyCount++;
                            if (isScaled && !pawn.Dead && woundedSamples.Count < 4)
                            {
                                bool hasInjury = false;
                                for (int h = 0; h < hediffSet.hediffs.Count; h++)
                                {
                                    if (hediffSet.hediffs[h] is Hediff_Injury)
                                    {
                                        hasInjury = true;
                                        break;
                                    }
                                }
                                if (hasInjury)
                                {
                                    float pain = hediffSet.PainTotal;
                                    float consc = pawn.health.capacities != null
                                        ? pawn.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness)
                                        : -1f;
                                    int mapId = pawn.Map != null ? pawn.Map.uniqueID : -1;
                                    woundedSamples.Add($"id={pawn.thingIDNumber}(map={mapId} mult={mult:F4} pain={pain:F4} consc={consc:F4})");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errorCount++;
                        if (errorCount <= 3)
                            Log.Warning($"[MPCompat - VEF-13] Refresh skipped for pawn {pawn.thingIDNumber}: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            finally
            {
                Rand.PopState();
            }
            string sampleStr = woundedSamples.Count > 0 ? " wounded_scaled=[" + string.Join(", ", woundedSamples) + "]" : "";
            Log.Message($"[MPCompat - VEF-13] Post-load scaling refresh: {refreshed} pawns refreshed ({scaledCount} scaled, {dirtyCount} health caches invalidated, errors={errorCount}).{sampleStr}");
        }

        internal static bool RegisterVefAutoDoorLockable()
        {
            if (AutoDoorLockableRegistered)
                return false;

            var autoDoorType = AccessTools.TypeByName("VEF.Buildings.Building_AutoDoorLockable");
            if (autoDoorType == null)
                return false;

            var method = MpMethodUtil.GetLambda(autoDoorType, "GetGizmos", lambdaOrdinal: 1);
            var field = AccessTools.Field(method.DeclaringType, "doorState");
            if (field == null)
                return false;

            var doorValueType = field.FieldType;
            var genericTypes = doorValueType.GetGenericArguments();
            if (genericTypes.Length != 2)
                return false;

            var ctor = AccessTools.DeclaredConstructor(doorValueType, new[] { genericTypes[0], genericTypes[1] });
            var keyField = AccessTools.Field(doorValueType, "key");
            if (ctor == null || keyField == null)
                return false;

            vefAutoDoorValueCtor = ctor;
            vefAutoDoorValueKeyField = keyField;
            AutoDoorLockableRegistered = true;

            MP.RegisterSyncDelegate(autoDoorType, method.DeclaringType.Name, method.Name);
            MP.RegisterSyncWorker<object>(SyncVefAutoDoorValue, doorValueType);
            return true;
        }

        private static void SyncVefAutoDoorValue(SyncWorker sync, ref object doorValue)
        {
            if (sync.isWriting)
                sync.Write((int)vefAutoDoorValueKeyField.GetValue(doorValue));
            else
                doorValue = vefAutoDoorValueCtor.Invoke(new object[] { sync.Read<int>(), string.Empty });
        }

        internal static Thing MakeDummyGlowerNeutral(ThingDef def, ThingDef stuff, ThingComp comp)
        {
            if (!MP.IsInMultiplayer)
                return ThingMaker.MakeThing(def, stuff);

            bool hasNextId = Find.UniqueIDsManager != null && nextThingIdRef != null;
            int prevNextId = hasNextId ? nextThingIdRef(Find.UniqueIDsManager) : 0;
            bool hasLocalOverride = mpUseLocalIdsOverrideField != null;
            bool prevLocalOverride = hasLocalOverride && (bool)mpUseLocalIdsOverrideField.GetValue(null);

            Thing dummy;
            if (hasLocalOverride)
                mpUseLocalIdsOverrideField.SetValue(null, true);
            try
            {
                dummy = ThingMaker.MakeThing(def, stuff);
            }
            finally
            {
                if (hasLocalOverride)
                    mpUseLocalIdsOverrideField.SetValue(null, prevLocalOverride);
                if (hasNextId)
                    nextThingIdRef(Find.UniqueIDsManager) = prevNextId;
            }

            // Deterministic negative ID in [int.MinValue, int.MinValue + 2^30 - 1] keyed to parent.thingIDNumber:
            // never equals -1, never collides with UniqueIdsPatch.localIds (-2, -3, ...), and never collides with
            // positive real Thing IDs in Map.glowGrid (which checks !isTerrain && !isCustom && glowLight.id == glower.parent.thingIDNumber).
            if (dummy != null && comp?.parent != null)
                dummy.thingIDNumber = int.MinValue + (comp.parent.thingIDNumber & 0x3FFFFFFF);

            return dummy;
        }

        private static IEnumerable<CodeInstruction> TranspileGlowerUpdateDummyMake(IEnumerable<CodeInstruction> instructions)
        {
            var makeThingM = AccessTools.Method(typeof(ThingMaker), nameof(ThingMaker.MakeThing), new[] { typeof(ThingDef), typeof(ThingDef) });
            var neutralM = AccessTools.Method(typeof(VanillaExpandedFramework), nameof(MakeDummyGlowerNeutral));
            int n = 0;
            foreach (var ci in instructions)
            {
                if (makeThingM != null && neutralM != null && ci.Calls(makeThingM))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return new CodeInstruction(OpCodes.Call, neutralM);
                    n++;
                }
                else yield return ci;
            }
            if (n == 0)
                Log.Warning("[MPCompat - VEF Wave2A] CompGlowerExtended.UpdateGlower: 0 ThingMaker.MakeThing calls replaced.");
        }

        private static void PreVefGeneExposePost(out bool __state)
        {
            if (MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                __state = !inVefGenePostLoad;
                inVefGenePostLoad = true;
            }
            else
            {
                __state = false;
            }
        }

        private static void FinVefGeneExposePost(bool __state)
        {
            if (__state)
                inVefGenePostLoad = false;
        }

        private static bool PreSkipHediffInVefGeneLoad(ref Hediff __result)
        {
            if (!inVefGenePostLoad)
                return true;
            __result = null;
            return false;
        }

        private static bool PreSkipAbilityInVefGeneLoad() => !inVefGenePostLoad;

        private static IEnumerable<CodeInstruction> TranspileMonsterPostPawnSpawn(IEnumerable<CodeInstruction> instructions)
        {
            var curMapGet = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var pawnMapGet = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Map));
            int n = 0;
            foreach (var ci in instructions)
            {
                if (curMapGet != null && pawnMapGet != null && ci.Calls(curMapGet))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return new CodeInstruction(OpCodes.Callvirt, pawnMapGet);
                    n++;
                }
                else yield return ci;
            }
            if (n == 0)
                Log.Warning("[MPCompat - VEF Wave2A] MonsterAttributeUtility.PostPawnSpawn: 0 Find.CurrentMap calls replaced.");
        }

        private static void PreUndergroundEnterLambda(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null || undergroundDispMapField == null)
                return;
            var map = undergroundDispMapField.GetValue(__instance) as Map;
            if (map == null)
                return;
            Rand.PushState(Gen.HashCombineInt(Gen.HashCombineInt(map.uniqueID, map.Tile), Find.World?.ConstantRandSeed ?? 0));
            __state = true;
        }

        private static void FinUndergroundEnterLambda(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static void PreGenerateQuests(object questGiverManager, out (object defObj, List<QuestScriptDef> origList) __state)
        {
            __state = default;
            if (questGiverManager == null || questGiverManagerDefField == null || questGiverDefOnlySpecifiedField == null)
                return;
            var defObj = questGiverManagerDefField.GetValue(questGiverManager);
            if (defObj == null)
                return;
            if (questGiverDefOnlySpecifiedField.GetValue(defObj) is List<QuestScriptDef> orig)
            {
                __state = (defObj, orig);
                questGiverDefOnlySpecifiedField.SetValue(defObj, new List<QuestScriptDef>(orig));
            }
        }

        private static void FinGenerateQuests((object defObj, List<QuestScriptDef> origList) __state)
        {
            if (__state.defObj != null && __state.origList != null && questGiverDefOnlySpecifiedField != null)
                questGiverDefOnlySpecifiedField.SetValue(__state.defObj, __state.origList);
        }

        internal static void ClearFirstTimeUnlessSaving(ThingComp comp)
        {
            if (comp == null || shieldBubbleFirstTimeField == null || MP.IsInMultiplayer)
                return;
            shieldBubbleFirstTimeField.SetValue(comp, false);
        }

        private static IEnumerable<CodeInstruction> TranspileShieldBubbleExpose(IEnumerable<CodeInstruction> instructions)
        {
            var clearM = AccessTools.Method(typeof(VanillaExpandedFramework), nameof(ClearFirstTimeUnlessSaving));
            var list = instructions.ToList();
            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (i + 1 < list.Count
                    && list[i].opcode == OpCodes.Ldc_I4_0
                    && list[i + 1].opcode == OpCodes.Stfld
                    && ReferenceEquals(list[i + 1].operand, shieldBubbleFirstTimeField))
                {
                    var call = new CodeInstruction(OpCodes.Call, clearM);
                    call.MoveLabelsFrom(list[i]);
                    call.MoveBlocksFrom(list[i]);
                    yield return call;
                    i++;
                    replaced++;
                    continue;
                }
                yield return list[i];
            }
            if (replaced == 0)
                Log.Warning("[MPCompat - VEF Wave2A] CompShieldBubble.PostExposeData: 0 stfld firstTime replaced.");
        }

        private static void ResetVefWave2AStatics()
        {
            Track2SMF.ClearFieldCollection(shieldFieldByMapsField);
            Track2SMF.ClearFieldCollection(caravansToFollowField);
        }

        private static void PostSpecialTerrainExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || specialTerrainIndexField == null || specialTerrainCyclesField == null)
                return;
            int idx = (int)specialTerrainIndexField.GetValue(__instance);
            int cyc = (int)specialTerrainCyclesField.GetValue(__instance);
            Scribe_Values.Look(ref idx, "mp_specialTerrainIndex", 0);
            Scribe_Values.Look(ref cyc, "mp_specialTerrainCycles", 1);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                specialTerrainIndexField.SetValue(__instance, idx);
                specialTerrainCyclesField.SetValue(__instance, cyc);
                if (__instance is MapComponent mc)
                    loadedSpecialTerrainIndex.AddOrUpdate(mc, new System.Runtime.CompilerServices.StrongBox<int>(idx));
            }
        }

        private static void PostSpecialTerrainFinalizeInit(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance is not MapComponent mc)
                return;
            if (!loadedSpecialTerrainIndex.TryGetValue(mc, out var box))
                return;
            loadedSpecialTerrainIndex.Remove(mc);

            if (specialTerrainDictField?.GetValue(__instance) is not IDictionary terrains || specialTerrainInstanceType == null)
                return;

            int count = terrains.Count;
            var arr = Array.CreateInstance(specialTerrainInstanceType, count);
            int i = 0;
            foreach (var val in terrains.Values)
                arr.SetValue(val, i++);

            specialTerrainArrayField?.SetValue(__instance, arr);
            specialTerrainDirtyField?.SetValue(__instance, false);
            int clamped = count > 0 ? Math.Clamp(box.Value, 0, count) : 0;
            specialTerrainIndexField?.SetValue(__instance, clamped);
        }

        internal static Faction ResolveOutpostFaction(WorldObject outpost)
            => outpost?.Faction ?? Faction.OfPlayer;

        private static IEnumerable<CodeInstruction> TranspileOutpostDeliverPackAnimal(IEnumerable<CodeInstruction> instructions)
        {
            var ofPlayerGet = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var resolveM = AccessTools.Method(typeof(VanillaExpandedFramework), nameof(ResolveOutpostFaction));
            int n = 0;
            foreach (var ci in instructions)
            {
                if (ofPlayerGet != null && resolveM != null && ci.Calls(ofPlayerGet))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return new CodeInstruction(OpCodes.Call, resolveM);
                    n++;
                }
                else yield return ci;
            }
            if (n == 0)
                Log.Warning("[MPCompat - VEF Wave2A] Outposts.Outpost.Deliver_PackAnimal: 0 Faction.OfPlayer calls replaced.");
        }

        #endregion

        #region Quest chain dev mode window

        // GameComponent_QuestChains
        private static AccessTools.FieldRef<GameComponent> questChainsGameCompInstanceField;
        private static AccessTools.FieldRef<GameComponent, IList> questChainsGameCompQuestsField;
        private static AccessTools.FieldRef<GameComponent, IList> questChainsGameCompFutureQuestsField;

        // QuestInfo
        private static FastInvokeHandler questInfoQuestGetter;

        // FutureQuestInfo
        private static AccessTools.FieldRef<object, QuestScriptDef> futureQuestInfoQuestDefField;

        private static void PatchQuestChainsDevMode()
        {
            // The window normally opens from debug actions menu, which
            // MP syncs by default. This patch basically makes sure the
            // dialog only opens for the player that attempted to open it.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("VEF.Storyteller.QuestChainsDevWindow:ViewQuestChains"),
                prefix: new HarmonyMethod(CancelDevModeWindowIfNotExecutingSelfCommand));

            // Prepare field access for our patches/synced methods
            var type = AccessTools.TypeByName("VEF.Storyteller.GameComponent_QuestChains");
            questChainsGameCompInstanceField = AccessTools.StaticFieldRefAccess<GameComponent>(
                AccessTools.DeclaredField(type, "Instance"));
            questChainsGameCompQuestsField = AccessTools.FieldRefAccess<IList>(type, "quests");
            questChainsGameCompFutureQuestsField = AccessTools.FieldRefAccess<IList>(type, "futureQuests");

            questInfoQuestGetter = MethodInvoker.GetHandler(AccessTools.DeclaredPropertyGetter("VEF.Storyteller.QuestInfo:Quest"));
            futureQuestInfoQuestDefField = AccessTools.FieldRefAccess<QuestScriptDef>("VEF.Storyteller.FutureQuestInfo:questDef");

            // Sync our button replacement methods
            MP.RegisterSyncMethod(MpMethodUtil.MethodOf(SyncedQuestChainDevForceEnd)).CancelIfAnyArgNull().SetDebugOnly();
            MP.RegisterSyncMethod(MpMethodUtil.MethodOf(SyncedQuestChainDevFireNow)).CancelIfAnyArgNull().SetDebugOnly();

            // Replace mod buttons with our own
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("VEF.Storyteller.QuestChainsDevWindow:DrawQuestInfo"),
                transpiler: new HarmonyMethod(ReplaceQuestChainsWindowSuccessFailButtons));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("VEF.Storyteller.QuestChainsDevWindow:DrawFutureQuestInfo"),
                transpiler: new HarmonyMethod(ReplaceQuestChainsWindowFireNowButton));
        }

        private static bool CancelDevModeWindowIfNotExecutingSelfCommand()
        {
            // Only allow the method to run if it's SP, not a synced
            // command, or a synced command issues by self.
            return !MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || MP.IsExecutingSyncCommandIssuedBySelf;
        }

        private static IEnumerable<CodeInstruction> ReplaceQuestChainsWindowSuccessFailButtons(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var target = AccessTools.DeclaredMethod(typeof(Widgets), nameof(Widgets.ButtonText),
                [typeof(Rect), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?)]);
            var forceSuccessReplacement = MpMethodUtil.MethodOf(ReplacedForceSuccessButton);
            var forceFailureReplacement = MpMethodUtil.MethodOf(ReplacedForceFailureButton);

            IEnumerable<CodeInstruction> ExtraInstructions(CodeInstruction _) =>
            [
                // Load the argument with index 2 (QuestInfo) to our method
                new CodeInstruction(OpCodes.Ldarg_2),
            ];

            return instr
                .ReplaceMethod(target, forceSuccessReplacement, baseMethod, ExtraInstructions, expectedReplacements: 1, targetText: "Force Success")
                .ReplaceMethod(target, forceFailureReplacement, baseMethod, ExtraInstructions, expectedReplacements: 1, targetText: "Force Fail");
        }

        private static IEnumerable<CodeInstruction> ReplaceQuestChainsWindowFireNowButton(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var target = AccessTools.DeclaredMethod(typeof(Widgets), nameof(Widgets.ButtonText),
                [typeof(Rect), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?)]);
            var replacement = MpMethodUtil.MethodOf(ReplacedFireNowButton);

            IEnumerable<CodeInstruction> ExtraInstructions(CodeInstruction _) =>
            [
                // Load the argument with index 2 (FutureQuestInfo) to our method
                new CodeInstruction(OpCodes.Ldarg_2),
            ];

            return instr.ReplaceMethod(target, replacement, baseMethod, ExtraInstructions, expectedReplacements: 1, targetText: "Fire Now");
        }

        private static bool ReplacedForceSuccessButton(Rect rect, string label, bool drawBackground, bool doMouseoverSound, bool active, TextAnchor? overrideTextAnchor, object questInfo)
        {
            var result = Widgets.ButtonText(rect, label, drawBackground, doMouseoverSound, active, overrideTextAnchor);
            // Return result out of MP and return early if not pressed in MP.
            if (!MP.IsInMultiplayer || !result)
                return result;

            // If pressed and in MP, redirect the button
            SyncedQuestChainDevForceEnd((Quest)questInfoQuestGetter(questInfo), QuestEndOutcome.Success);

            return false;
        }

        private static bool ReplacedForceFailureButton(Rect rect, string label, bool drawBackground, bool doMouseoverSound, bool active, TextAnchor? overrideTextAnchor, object questInfo)
        {
            var result = Widgets.ButtonText(rect, label, drawBackground, doMouseoverSound, active, overrideTextAnchor);
            // Return result out of MP and return early if not pressed in MP.
            if (!MP.IsInMultiplayer || !result)
                return result;

            // If pressed and in MP, redirect the button
            SyncedQuestChainDevForceEnd((Quest)questInfoQuestGetter(questInfo), QuestEndOutcome.Fail);

            return false;
        }

        private static bool ReplacedFireNowButton(Rect rect, string label, bool drawBackground, bool doMouseoverSound, bool active, TextAnchor? overrideTextAnchor, object futureQuestInfo)
        {
            var result = Widgets.ButtonText(rect, label, drawBackground, doMouseoverSound, active, overrideTextAnchor);
            // Return result out of MP and return early if not pressed in MP.
            if (!MP.IsInMultiplayer || !result)
                return result;

            var def = futureQuestInfoQuestDefField(futureQuestInfo);
            var index = questChainsGameCompFutureQuestsField(questChainsGameCompInstanceField()).IndexOf(futureQuestInfo);
            // If pressed and in MP, redirect the button
            SyncedQuestChainDevFireNow(def, index);

            return false;
        }

        private static void SyncedQuestChainDevForceEnd(Quest quest, QuestEndOutcome outcome)
        {
            if (quest.State != QuestState.Ongoing)
                return;

            // Find the QuestInfo in GameComponent_QuestChains.
            // Assume there's only 1 match, as it wouldn't make much sense
            // for multiple QuestInfos to have the same quest assigned.

            // This check may be a bit pointless, but let's take it safe here
            // and check if there's a QuestInfo with our quest in the list.
            foreach (var questInfo in questChainsGameCompQuestsField(questChainsGameCompInstanceField()))
            {
                if (questInfoQuestGetter(questInfo) == quest)
                {
                    quest.End(outcome, false);
                    return;
                }
            }

            // Error log for person syncing the command.
            if (MP.IsExecutingSyncCommandIssuedBySelf)
                Log.Error($"MPCompat :: Trying to find a quest chain's QuestInfo for quest with ID {quest.id} and name {quest.name}, but there was no matching QuestInfo. This should not happen.");
        }

        private static void SyncedQuestChainDevFireNow(QuestScriptDef def, int index)
        {
            // Make sure the index is 0 or bigger
            if (index < 0)
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Log.Error($"MPCompat :: Failed syncing FutureQuestInfo, index too small: index={index}, def={def}");
                return;
            }

            // Make sure the index is within the list bounds
            var list = questChainsGameCompFutureQuestsField(questChainsGameCompInstanceField());
            if (index >= list.Count)
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Log.Error($"MPCompat :: Failed syncing FutureQuestInfo, index too high: index={index}, count={list.Count}, def={def}");
                return;
            }

            // Make sure the FutureQuestInfo at the target index has the same target QuestScriptDef.
            // It could technically be a different one with the same quest, but we have no real
            // way to be able to distinguish them otherwise in here without doing much bigger patches.
            var futureQuestInfo = list[index];
            var localDef = futureQuestInfoQuestDefField(futureQuestInfo);
            if (localDef != def)
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Log.Error($"MPCompat :: Failed syncing FutureQuestInfo, QuestScriptDef mismatch: index={index}, count={list.Count}, syncedDef={def}, localDef={localDef}");
                return;
            }

            // Create the quest and (if needed) send the letter
            var quest = QuestUtility.GenerateQuestAndMakeAvailable(def, StorytellerUtility.DefaultThreatPointsNow(Find.World));
            if (def.sendAvailableLetter)
                QuestUtility.SendLetterQuestAvailable(quest);
            // Remove the future quest from the list since it just became an active one
            list.Remove(futureQuestInfo);
        }

        #endregion

        #region Moving Bases

        private static void PatchMovingBases()
        {
            var type = AccessTools.TypeByName("VEF.Planet.MovingBase");
            MP.RegisterSyncMethod(type, "Attack");

            // Temp gizmo graphic fix.
            var attackGraphicField = AccessTools.DeclaredField(type, "AttackCommand");
            if (attackGraphicField == null)
                Log.Warning("MPCompat :: VEF.Planet.MovingBase:AttackCommand does not exist, temporary patch needs to be updated or removed");
            else if (!attackGraphicField.IsStatic)
                Log.Warning("MPCompat :: VEF.Planet.MovingBase:AttackCommand is not static, temporary patch needs to be updated or removed");
            else if (attackGraphicField.FieldType != typeof(Texture2D))
                Log.Warning("MPCompat :: VEF.Planet.MovingBase:AttackCommand is not Texture2D, temporary patch needs to be updated or removed");
            else if (attackGraphicField.GetValue(null) != null)
                Log.Message("MPCompat :: VEF.Planet.MovingBase:AttackCommand is not null, temporary patch is no longer needed - if the graphic issue fix is included in MP itself");
            else
                attackGraphicField.SetValue(null, ContentFinder<Texture2D>.Get("UI/Commands/AttackSettlement", true));
        }

        #endregion
    }
}
