using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Xml;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Early boot/engine/pack compatibility &amp; performance fixes installed in MpCompat ctor
    /// before ApplyPatches, DefGenerator, StaticConstructorOnStartup, and MainMenuOnGUI:
    ///   1. CharacterEditor: cache PresetObject.DicGunAndTurret (26,209 repeated full-def scans at Main Menu).
    ///   2. MinifyEverything: skip non-buildable, non-already-minifiable buildings before generating junk Blueprint_Install_* ThingDefs.
    ///   3. Infused: transpile gear-roll &amp; injection Log.Message calls to OpCodes.Pop (zero global Log.Message overhead).
    ///   4. BiomeDef.CommonalityOfAnimal: transpile Dictionary&lt;PawnKindDef, float&gt;.Add to indexer set_Item for ReGrowth/Giddy-Up 2 overlap.
    ///   5. NanoRepairTech + PolyamoryBeds: migrate stale Ogre_NanoApparelRate/Ogre_NanoWeaponsRate tags in statBases after ApplyPatches.
    ///   6. MIM - WH40k Weapons + Vehicle Framework: bridge WeaponHitPatches.ReplaceExplosionDamage over TakeDamageReroute.
    /// Plus [MpCompatFor("astryl.modernpsycastsui")] PsySet multiplayer sync.
    /// </summary>
    public static class AuditPackFixes
    {
        private const string Tag = "[MPCompat - PackFixes] ";
        private static bool earlyInstalled;

        // 1. CharacterEditor.PresetObject.DicGunAndTurret cache
        private static Dictionary<string, ThingDef> cachedCeGunAndTurret;
        private static int cachedCeThingDefCount;
        private static int ceBuildDepth;

        // 3. Infused Log.Message muting
        private static readonly MethodInfo VerseLogMessageString =
            AccessTools.Method(typeof(Log), nameof(Log.Message), new[] { typeof(string) });

        // 4. BiomeDef.CommonalityOfAnimal Dictionary.Add -> set_Item
        private static readonly MethodInfo DictAnimalAdd =
            AccessTools.Method(typeof(Dictionary<PawnKindDef, float>), nameof(Dictionary<PawnKindDef, float>.Add), new[] { typeof(PawnKindDef), typeof(float) });
        private static readonly MethodInfo DictAnimalSetItem =
            AccessTools.Method(typeof(Dictionary<PawnKindDef, float>), "set_Item", new[] { typeof(PawnKindDef), typeof(float) });
        private static int biomeAddReplacements;

        // 6. MIM - WH40k Weapons <-> VehicleFramework explosion bridge
        private delegate DamageWorker.DamageResult ApplyExplosionDamageDelegate(Thing target, DamageInfo damage, Explosion explosion);
        private delegate bool VehicleTryTakeDamageDelegate(Thing target, DamageInfo dinfo, IntVec3 cell, out DamageWorker.DamageResult result);

        private static readonly MethodInfo ThingTakeDamageMethod =
            AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage), new[] { typeof(DamageInfo) });
        private static readonly MethodInfo BridgeApplyExplosionDamageMethod =
            AccessTools.DeclaredMethod(typeof(AuditPackFixes), nameof(ApplyExplosionDamageWithVehicle));

        private static Type vehiclePawnType;
        private static MethodInfo vfTakeDamageRerouteMethod;
        private static ApplyExplosionDamageDelegate mimApplyExplosionDamage;
        private static VehicleTryTakeDamageDelegate vehicleTryTakeDamage;

        public static void InstallEarly(Harmony harmony)
        {
            if (earlyInstalled || harmony == null)
                return;
            earlyInstalled = true;

            RunStep("CharacterEditor DicGunAndTurret cache", () => InstallCharacterEditorCache(harmony));
            RunStep("MinifyEverything buildable filter", () => InstallMinifyEverythingFilter(harmony));
            RunStep("Infused roll-log mute", () => InstallInfusedLogMute(harmony));
            RunStep("BiomeDef.CommonalityOfAnimal dedup", () => InstallBiomeCommonalityFix(harmony));
            RunStep("NanoRepairTech XML migration", () => InstallNanoRepairStatMigration(harmony));
            RunStep("MIM-WH40k <-> VehicleFramework bridge", () => InstallMimWeaponsVehicleBridge(harmony));
            RunStep("DesignatorShapes <-> UIRethemed.Architect bridge", () => InstallDesignatorShapesBridge(harmony));
            RunStep("PsycastSynergies save prune", () => InstallPsycastSynergiesSavePrune(harmony));
            RunStep("Verb.TryCastNextBurstShot NRE shield", () => InstallVerbBurstNreGuard(harmony));
            RunStep("AnyPawnCanRepairMechs EverWork guard", () => InstallAnyPawnRepairMechsGuard(harmony));
            RunStep("HMDissection disabled-worktype guard", () => InstallHMDissectionGuard(harmony));
            RunStep("SimpleLeadership invalid-tile guard", () => InstallSimpleLeadershipTileGuard(harmony));
            RunStep("VEF.Weapons unspawned warcasket-drop guard", () => InstallVefApparelRemovedSpawnedGuard(harmony));
            RunStep("BetterAutocastVPE save-time AreaID guard", () => InstallBetterAutocastSaveAreaGuard(harmony));
            RunStep("Pawn_EquipmentTracker destroyed bondedWeapon cleanup", () => InstallBondedWeaponSaveCleanup(harmony));
            RunStep("Map/World ExposeComponents IDisposable cleanup", () => InstallExposeComponentsDisposeCleanup(harmony));
            RunStep("TyranidMod AdvancedBarrierCache native grid dispose", () => InstallTyranidBarrierDispose(harmony));
            RunStep("LordManager StencilDrawerForCells stale sourceLord cleanup", () => InstallLordStencilDrawerCleanup(harmony));
            RunStep("AlteredCarbon NeuralData discarded pawn save prune", () => InstallAlteredCarbonSavePrune(harmony));
            RunStep("GlittertechExpansion WorldComponent_GlittershipChunk singleton reset", () => InstallGlittershipChunkReset(harmony));
            RunStep("Pawn_FlightTracker.Notify_JobStarted null-job guard", () => InstallFlightTrackerNullJobGuard(harmony));
        }

        private static void RunStep(string name, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Log.Warning($"{Tag}{name} failed: {e.GetType().Name}: {e.Message}");
            }
        }

        #region 1. CharacterEditor DicGunAndTurret cache

        private static void InstallCharacterEditorCache(Harmony harmony)
        {
            var presetObjectType = AccessTools.TypeByName("CharacterEditor.PresetObject");
            if (presetObjectType == null)
                return;

            var getter = AccessTools.DeclaredPropertyGetter(presetObjectType, "DicGunAndTurret");
            if (getter == null)
            {
                Log.Warning($"{Tag}CharacterEditor.PresetObject.DicGunAndTurret getter not found");
                return;
            }

            harmony.Patch(
                getter,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreGetDicGunAndTurret)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PostGetDicGunAndTurret)),
                finalizer: new HarmonyMethod(typeof(AuditPackFixes), nameof(FinGetDicGunAndTurret)));
            Log.Message($"{Tag}CharacterEditor: cached PresetObject.DicGunAndTurret");
        }

        private static bool PreGetDicGunAndTurret(ref Dictionary<string, ThingDef> __result, out bool __state)
        {
            if (ceBuildDepth > 0)
            {
                __state = false;
                return true;
            }

            int defCount = DefDatabase<ThingDef>.DefCount;
            if (defCount > 0 && cachedCeGunAndTurret != null && cachedCeThingDefCount == defCount)
            {
                __result = cachedCeGunAndTurret;
                __state = false;
                return false;
            }

            if (defCount > 0)
            {
                ceBuildDepth++;
                __state = true;
            }
            else
            {
                __state = false;
            }
            return true;
        }

        private static void PostGetDicGunAndTurret(Dictionary<string, ThingDef> __result, bool __state)
        {
            if (!__state || __result == null)
                return;

            int defCount = DefDatabase<ThingDef>.DefCount;
            if (defCount > 0)
            {
                cachedCeGunAndTurret = __result;
                cachedCeThingDefCount = defCount;
            }
        }

        private static Exception FinGetDicGunAndTurret(Exception __exception, bool __state)
        {
            if (__state && ceBuildDepth > 0)
                ceBuildDepth--;
            return __exception;
        }

        #endregion

        #region 2. MinifyEverything non-buildable skip

        private static void InstallMinifyEverythingFilter(Harmony harmony)
        {
            var minifyType = AccessTools.TypeByName("MinifyEverything.MinifyEverything");
            if (minifyType == null)
                return;

            MethodInfo predicate = null;
            try
            {
                predicate = MpMethodUtil.GetLambda(minifyType, "GenerateImpliedDefsPostfix", MethodType.Normal, null, 0);
            }
            catch
            {
                // Fallback scan in case compiler-generated debug id differs across builds.
                predicate = minifyType
                    .GetNestedTypes(AccessTools.all)
                    .SelectMany(AccessTools.GetDeclaredMethods)
                    .FirstOrDefault(m =>
                        m.Name.Contains("GenerateImpliedDefsPostfix")
                        && m.ReturnType == typeof(bool)
                        && m.GetParameters().Length == 1
                        && m.GetParameters()[0].ParameterType == typeof(ThingDef));
            }

            var addMinifiedFor = AccessTools.DeclaredMethod(minifyType, "AddMinifiedFor", new[] { typeof(ThingDef), typeof(bool) });
            if (predicate == null || addMinifiedFor == null)
            {
                Log.Warning($"{Tag}MinifyEverything target methods not found (predicate={predicate != null}, AddMinifiedFor={addMinifiedFor != null})");
                return;
            }

            harmony.Patch(
                predicate,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreMinifyPredicate)) { priority = Priority.First });
            harmony.Patch(
                addMinifiedFor,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreAddMinifiedFor)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PostAddMinifiedFor)));
            Log.Message($"{Tag}MinifyEverything: skipping non-buildable non-minifiable buildings and resolving Blueprint_Install defNameHash");
        }

        private static bool PreMinifyPredicate(ThingDef __0, ref bool __result)
        {
            if (__0 != null && !__0.BuildableByPlayer && !__0.Minifiable)
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool PreAddMinifiedFor(ThingDef __0)
        {
            return __0 != null && (__0.BuildableByPlayer || __0.Minifiable);
        }

        private static void PostAddMinifiedFor(ThingDef __0)
        {
            ThingDef bp = __0?.installBlueprintDef;
            if (bp != null && !string.IsNullOrEmpty(bp.defName))
                bp.ResolveDefNameHash();
        }

        #endregion

        #region 3. Infused verbose Log.Message mute

        private static void InstallInfusedLogMute(Harmony harmony)
        {
            var infusedModType = AccessTools.TypeByName("Infused.InfusedMod");
            var compInfusedType = AccessTools.TypeByName("Infused.CompInfused");
            if (infusedModType == null && compInfusedType == null)
                return;

            if (VerseLogMessageString == null)
            {
                Log.Warning($"{Tag}Infused: Verse.Log.Message(string) not found");
                return;
            }

            var candidates = new HashSet<MethodInfo>();
            CollectInfusedLogCandidates(infusedModType, includeNestedIterators: true, candidates);
            CollectInfusedLogCandidates(compInfusedType, includeNestedIterators: true, candidates);

            int mutedMethods = 0;
            var transpiler = new HarmonyMethod(typeof(AuditPackFixes), nameof(TranspileMuteLogMessage));

            foreach (var method in candidates)
            {
                if (method.IsAbstract || method.IsGenericMethodDefinition || method.GetMethodBody() == null)
                    continue;

                var instructions = PatchProcessor.GetOriginalInstructions(method);
                bool hasLogCall = false;
                for (int i = 0; i < instructions.Count; i++)
                {
                    if (instructions[i].Calls(VerseLogMessageString))
                    {
                        hasLogCall = true;
                        break;
                    }
                }

                if (!hasLogCall)
                    continue;

                harmony.Patch(method, transpiler: transpiler);
                mutedMethods++;
            }

            Log.Message($"{Tag}Infused: muted Verse.Log.Message in {mutedMethods} method(s)");
        }

        private static void CollectInfusedLogCandidates(Type rootType, bool includeNestedIterators, HashSet<MethodInfo> target)
        {
            if (rootType == null)
                return;

            foreach (var m in AccessTools.GetDeclaredMethods(rootType))
                target.Add(m);

            if (!includeNestedIterators)
                return;

            foreach (var nested in rootType.GetNestedTypes(AccessTools.all))
            {
                if (!nested.Name.Contains("d__"))
                    continue;
                var moveNext = AccessTools.DeclaredMethod(nested, "MoveNext");
                if (moveNext != null)
                    target.Add(moveNext);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileMuteLogMessage(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (ci.Calls(VerseLogMessageString))
                {
                    ci.opcode = OpCodes.Pop;
                    ci.operand = null;
                }
                yield return ci;
            }
        }

        #endregion

        #region 4. BiomeDef.CommonalityOfAnimal duplicate animal fix

        private static void InstallBiomeCommonalityFix(Harmony harmony)
        {
            var method = AccessTools.DeclaredMethod(typeof(BiomeDef), nameof(BiomeDef.CommonalityOfAnimal), new[] { typeof(PawnKindDef) });
            if (method == null || DictAnimalAdd == null || DictAnimalSetItem == null)
            {
                Log.Warning($"{Tag}BiomeDef.CommonalityOfAnimal or Dictionary methods not found");
                return;
            }

            biomeAddReplacements = 0;
            harmony.Patch(method, transpiler: new HarmonyMethod(typeof(AuditPackFixes), nameof(TranspileBiomeCommonality)));
            Log.Message($"{Tag}BiomeDef.CommonalityOfAnimal: replaced Dictionary.Add -> set_Item ({biomeAddReplacements} call site(s))");
        }

        private static IEnumerable<CodeInstruction> TranspileBiomeCommonality(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (ci.Calls(DictAnimalAdd))
                {
                    ci.operand = DictAnimalSetItem;
                    biomeAddReplacements++;
                }
                yield return ci;
            }
        }

        #endregion

        #region 5. NanoRepairTech + PolyamoryBeds XML stat migration

        private static void InstallNanoRepairStatMigration(Harmony harmony)
        {
            var applyPatches = AccessTools.DeclaredMethod(
                typeof(LoadedModManager),
                nameof(LoadedModManager.ApplyPatches),
                new[] { typeof(XmlDocument), typeof(Dictionary<XmlNode, LoadableXmlAsset>) });
            if (applyPatches == null)
            {
                Log.Warning($"{Tag}LoadedModManager.ApplyPatches not found");
                return;
            }

            harmony.Patch(
                applyPatches,
                postfix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PostApplyPatches)) { priority = Priority.Last });
            Log.Message($"{Tag}NanoRepairTech: ApplyPatches stat migration hook active");
        }

        private static void PostApplyPatches(XmlDocument xmlDoc)
        {
            if (xmlDoc?.DocumentElement == null)
                return;

            if (xmlDoc.SelectSingleNode("/Defs/StatDef[defName='Ogre_NanoRepairRate']") == null)
                return;

            if (xmlDoc.SelectSingleNode("/Defs/StatDef[defName='Ogre_NanoApparelRate' or defName='Ogre_NanoWeaponsRate']") != null)
                return;

            XmlNodeList statBasesNodes = xmlDoc.SelectNodes("//statBases[Ogre_NanoApparelRate or Ogre_NanoWeaponsRate]");
            if (statBasesNodes == null || statBasesNodes.Count == 0)
                return;

            int migratedNodes = 0;
            int removedTags = 0;

            foreach (XmlNode statBases in statBasesNodes)
            {
                bool modified = false;
                for (int i = statBases.ChildNodes.Count - 1; i >= 0; i--)
                {
                    XmlNode child = statBases.ChildNodes[i];
                    if (child.NodeType == XmlNodeType.Element
                        && (child.Name == "Ogre_NanoApparelRate" || child.Name == "Ogre_NanoWeaponsRate"))
                    {
                        statBases.RemoveChild(child);
                        removedTags++;
                        modified = true;
                    }
                }

                if (modified)
                {
                    if (statBases["Ogre_NanoRepairRate"] == null)
                    {
                        XmlElement repairRate = xmlDoc.CreateElement("Ogre_NanoRepairRate");
                        repairRate.InnerText = "100";
                        statBases.AppendChild(repairRate);
                    }
                    migratedNodes++;
                }
            }

            if (migratedNodes > 0)
                Log.Message($"{Tag}NanoRepairTech: removed {removedTags} stale stat tags and ensured Ogre_NanoRepairRate across {migratedNodes} statBases node(s)");
        }

        #endregion

        #region 6. MIM - WH40k Weapons <-> VehicleFramework HitResolution bridge

        private static void InstallMimWeaponsVehicleBridge(Harmony harmony)
        {
            var weaponHitPatchesType = AccessTools.TypeByName("MIM40kFactions.Weapons.WeaponHitPatches");
            var patchCombatType = AccessTools.TypeByName("Vehicles.Patch_Combat");
            var foundVehiclePawnType = AccessTools.TypeByName("Vehicles.VehiclePawn");
            if (weaponHitPatchesType == null || patchCombatType == null || foundVehiclePawnType == null)
                return;

            var replaceExplosionDamage = AccessTools.DeclaredMethod(
                weaponHitPatchesType,
                "ReplaceExplosionDamage",
                new[] { typeof(IEnumerable<CodeInstruction>) });
            var applyExplosionDamage = AccessTools.DeclaredMethod(
                weaponHitPatchesType,
                "ApplyExplosionDamage",
                new[] { typeof(Thing), typeof(DamageInfo), typeof(Explosion) });
            var takeDamageReroute = AccessTools.DeclaredMethod(
                patchCombatType,
                "TakeDamageReroute",
                new[] { typeof(DamageInfo), typeof(Thing), typeof(IntVec3) });
            var tryTakeDamage = AccessTools.DeclaredMethod(
                foundVehiclePawnType,
                "TryTakeDamage",
                new[] { typeof(DamageInfo), typeof(IntVec3), typeof(DamageWorker.DamageResult).MakeByRefType() });

            if (replaceExplosionDamage == null
                || applyExplosionDamage == null
                || takeDamageReroute == null
                || tryTakeDamage == null
                || ThingTakeDamageMethod == null
                || BridgeApplyExplosionDamageMethod == null)
            {
                Log.Warning($"{Tag}MIM-WH40k <-> VehicleFramework: target method lookup failed, bridge not installed");
                return;
            }

            vehiclePawnType = foundVehiclePawnType;
            vfTakeDamageRerouteMethod = takeDamageReroute;
            mimApplyExplosionDamage = (ApplyExplosionDamageDelegate)Delegate.CreateDelegate(
                typeof(ApplyExplosionDamageDelegate),
                applyExplosionDamage);
            vehicleTryTakeDamage = BuildVehicleTryTakeDamageDelegate(foundVehiclePawnType, tryTakeDamage);

            harmony.Patch(
                replaceExplosionDamage,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreReplaceExplosionDamage)) { priority = Priority.First });
            Log.Message($"{Tag}MIM-WH40k <-> VehicleFramework: bridged WeaponHitPatches.ReplaceExplosionDamage over TakeDamageReroute");
        }

        private static VehicleTryTakeDamageDelegate BuildVehicleTryTakeDamageDelegate(Type targetVehicleType, MethodInfo tryTakeDamageMethod)
        {
            var dm = new DynamicMethod(
                "MPCompat_VehiclePawn_TryTakeDamage",
                typeof(bool),
                new[] { typeof(Thing), typeof(DamageInfo), typeof(IntVec3), typeof(DamageWorker.DamageResult).MakeByRefType() },
                typeof(AuditPackFixes),
                skipVisibility: true);

            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, targetVehicleType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(tryTakeDamageMethod.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, tryTakeDamageMethod);
            il.Emit(OpCodes.Ret);

            return (VehicleTryTakeDamageDelegate)dm.CreateDelegate(typeof(VehicleTryTakeDamageDelegate));
        }

        private static bool PreReplaceExplosionDamage(
            IEnumerable<CodeInstruction> __0,
            ref IEnumerable<CodeInstruction> __result)
        {
            if (__0 == null || vfTakeDamageRerouteMethod == null || BridgeApplyExplosionDamageMethod == null)
                return true;

            var list = new List<CodeInstruction>(__0);
            if (list.Any(ci => ci.Calls(ThingTakeDamageMethod)))
                return true;

            int idx = list.FindIndex(ci => ci.Calls(vfTakeDamageRerouteMethod));
            if (idx < 0 || list.FindLastIndex(ci => ci.Calls(vfTakeDamageRerouteMethod)) != idx)
                return true;

            // Vehicles.Patch_Combat.TakeDamageReroute already placed (DamageInfo dinfo, Thing thing, IntVec3 cell)
            // on the stack; push Explosion (arg 1 of DamageWorker.ExplosionDamageThing) right after them.
            CodeInstruction callInstr = list[idx];
            var ldExplosion = new CodeInstruction(OpCodes.Ldarg_1);
            ldExplosion.labels.AddRange(callInstr.labels);
            ldExplosion.blocks.AddRange(callInstr.blocks);
            callInstr.labels.Clear();
            callInstr.blocks.Clear();

            list.Insert(idx, ldExplosion);
            callInstr.opcode = OpCodes.Call;
            callInstr.operand = BridgeApplyExplosionDamageMethod;

            __result = list;
            return false;
        }

        private static DamageWorker.DamageResult ApplyExplosionDamageWithVehicle(
            DamageInfo dinfo,
            Thing target,
            IntVec3 cell,
            Explosion explosion)
        {
            if (target != null
                && vehiclePawnType != null
                && vehiclePawnType.IsInstanceOfType(target)
                && vehicleTryTakeDamage != null
                && vehicleTryTakeDamage(target, dinfo, cell, out DamageWorker.DamageResult vehicleResult))
            {
                return vehicleResult;
            }

            if (mimApplyExplosionDamage != null)
                return mimApplyExplosionDamage(target, dinfo, explosion);

            return target != null ? target.TakeDamage(dinfo) : new DamageWorker.DamageResult();
        }

        #endregion

        #region 8. DesignatorShapes <-> UIRethemed.Architect two-way bridge & drag bounds guard

        private static bool preferVanillaDrawStyle = true;
        internal static bool PreferVanillaDrawStyle => preferVanillaDrawStyle;
        private static int inDesignatorSelectDepth;
        private static int inDsAutoSelectDepth;
        private static FieldInfo draggerLastUpdateFrameField;

        private static void InstallDesignatorShapesBridge(Harmony harmony)
        {
            // Always guard DesignationDragger.TryAddDragCell against out-of-bounds cells (e.g. (-1,0,-1) from DesignatorShapes + MedievalOverhaul)
            var tryAddDragCell = AccessTools.Method(typeof(DesignationDragger), "TryAddDragCell", new[] { typeof(IntVec3) });
            if (tryAddDragCell != null)
            {
                harmony.Patch(
                    tryAddDragCell,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreTryAddDragCellBounds)) { priority = Priority.First });
            }

            var dsMainType = AccessTools.TypeByName("Merthsoft.DesignatorShapes.DesignatorShapes");
            var dsDraggerPatchType = AccessTools.TypeByName("Merthsoft.DesignatorShapes.Patches.DesignationDragger_UpdateDragCellsIfNeeded");
            var dsDraggerOnGuiType = AccessTools.TypeByName("Merthsoft.DesignatorShapes.Patches.DesignationDragger_DraggerOnGUI");
            var dsSelectPatchType = AccessTools.TypeByName("Merthsoft.DesignatorShapes.Patches.DesignatorManager_Select");
            var dsChangeStylePatchType = AccessTools.TypeByName("Merthsoft.DesignatorShapes.ChangeNativePaletteStyle");
            var dsExtraGuiPatchType = AccessTools.TypeByName("Merthsoft.DesignatorShapes.Patches.Designator_DoExtraGuiControls");
            if (dsMainType == null || dsDraggerPatchType == null)
                return;

            var selectDesignator = AccessTools.Method(typeof(DesignatorManager), nameof(DesignatorManager.Select), new[] { typeof(Designator) });
            var setSelectedStyle = AccessTools.PropertySetter(typeof(DesignatorManager), nameof(DesignatorManager.SelectedStyle));
            var dsSelectTool = AccessTools.DeclaredMethod(dsMainType, "SelectTool");
            var dsDraggerPrefix = AccessTools.DeclaredMethod(dsDraggerPatchType, "Prefix");
            var dsDraggerOnGuiPrefix = dsDraggerOnGuiType != null ? AccessTools.DeclaredMethod(dsDraggerOnGuiType, "Prefix") : null;
            var dsSelectPostfix = dsSelectPatchType != null ? AccessTools.DeclaredMethod(dsSelectPatchType, "Postfix") : null;
            var dsChangeStylePrefix = dsChangeStylePatchType != null ? AccessTools.DeclaredMethod(dsChangeStylePatchType, "Prefix") : null;
            var dsExtraGuiPrefix = dsExtraGuiPatchType != null ? AccessTools.DeclaredMethod(dsExtraGuiPatchType, "Prefix") : null;
            draggerLastUpdateFrameField = AccessTools.Field(typeof(DesignationDragger), "lastUpdateFrame");

            if (setSelectedStyle == null || dsSelectTool == null || dsDraggerPrefix == null)
            {
                Log.Warning($"{Tag}DesignatorShapes bridge: target method lookup incomplete, skipped");
                return;
            }

            if (selectDesignator != null)
            {
                harmony.Patch(
                    selectDesignator,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreDesignatorSelectDepth)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(AuditPackFixes), nameof(FinDesignatorSelectDepth)) { priority = Priority.Last });
            }

            harmony.Patch(
                setSelectedStyle,
                postfix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PostSetSelectedStyle)));

            harmony.Patch(
                dsSelectTool,
                postfix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PostDsSelectTool)));

            if (dsSelectPostfix != null)
            {
                harmony.Patch(
                    dsSelectPostfix,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreDsAutoSelectPostfix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(AuditPackFixes), nameof(FinDsAutoSelectPostfix)) { priority = Priority.Last });
            }

            // Note: in DesignatorShapes 1.6+, DesignationDragger_UpdateDragCellsIfNeeded.Prefix and DraggerOnGUI.Prefix
            // return bool (true = run vanilla DesignationDragger, false = skip vanilla). Must set __result = true when bypassing!
            string draggerPrefixMethod = dsDraggerPrefix.ReturnType == typeof(bool)
                ? nameof(PreDsBoolPrefixPassThroughToVanilla)
                : nameof(PreDsVoidPrefixSkip);
            harmony.Patch(
                dsDraggerPrefix,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), draggerPrefixMethod) { priority = Priority.First });

            if (dsDraggerOnGuiPrefix != null && dsDraggerOnGuiPrefix.ReturnType == typeof(bool))
            {
                harmony.Patch(
                    dsDraggerOnGuiPrefix,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreDsBoolPrefixPassThroughToVanilla)) { priority = Priority.First });
            }

            // Fix Architect shape < [Q] / [E] > buttons & Q/E DrawStyle cycling (Line -> Angled Line -> Rectangle -> Oval).
            // Merthsoft.DesignatorShapes.ChangeNativePaletteStyle.Prefix returns !UseCustomGeometry (false while showControls=true),
            // silently cancelling DesignatorManager.ChangeDrawStyle(int) on both clicks and Q/E keys.
            if (dsChangeStylePrefix != null && dsChangeStylePrefix.ReturnType == typeof(bool))
            {
                harmony.Patch(
                    dsChangeStylePrefix,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreDsChangeDrawStylePassThrough)) { priority = Priority.First });
            }

            if (dsExtraGuiPrefix != null && dsExtraGuiPrefix.ReturnType == typeof(bool))
            {
                harmony.Patch(
                    dsExtraGuiPrefix,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreDsBoolPrefixPassThroughToVanilla)) { priority = Priority.First });
            }

            Log.Message($"{Tag}DesignatorShapes <-> UIRethemed.Architect: two-way shape bridge, Q/E DrawStyle cycling & drag bounds guard active (draggerReturn={dsDraggerPrefix.ReturnType.Name}, changeStyle={dsChangeStylePrefix != null})");
        }

        private static bool PreTryAddDragCellBounds(IntVec3 c)
        {
            Map map = Find.CurrentMap;
            return map != null && c.InBounds(map);
        }

        private static void PreDesignatorSelectDepth() => inDesignatorSelectDepth++;
        private static void FinDesignatorSelectDepth() { if (inDesignatorSelectDepth > 0) inDesignatorSelectDepth--; }

        private static void PostSetSelectedStyle(DesignatorManager __instance, DrawStyleDef value)
        {
            if (inDesignatorSelectDepth > 0 || value == null)
                return;

            preferVanillaDrawStyle = true;
            if (__instance?.Dragger != null && draggerLastUpdateFrameField != null)
            {
                draggerLastUpdateFrameField.SetValue(__instance.Dragger, -1);
                if (__instance.Dragger.Dragging)
                    __instance.Dragger.UpdateDragCellsIfNeeded();
            }
        }

        private static void PreDsAutoSelectPostfix()
        {
            inDsAutoSelectDepth++;
        }

        private static void FinDsAutoSelectPostfix()
        {
            if (inDsAutoSelectDepth > 0)
                inDsAutoSelectDepth--;
        }

        private static void PostDsSelectTool(object __0)
        {
            if (inDsAutoSelectDepth > 0 || __0 == null)
                return;

            preferVanillaDrawStyle = false;
            var dragger = Find.DesignatorManager?.Dragger;
            if (dragger != null && draggerLastUpdateFrameField != null)
            {
                draggerLastUpdateFrameField.SetValue(dragger, -1);
                if (dragger.Dragging)
                    dragger.UpdateDragCellsIfNeeded();
            }
        }

        private static bool PreDsBoolPrefixPassThroughToVanilla(ref bool __result)
        {
            if (!preferVanillaDrawStyle)
                return true;
            __result = true;
            return false;
        }

        private static bool PreDsChangeDrawStylePassThrough(ref bool __result)
        {
            // When user explicitly selected a DesignatorShapes tool, still let Q/E keydown rotate that custom shape;
            // clicking the Architect < [Q] / [E] > buttons (EventType.Used/Mouse) ALWAYS passes through to vanilla ChangeDrawStyle
            // (which updates SelectedStyle and flips preferVanillaDrawStyle back to true).
            if (!preferVanillaDrawStyle && Event.current != null && Event.current.type == EventType.KeyDown)
                return true;
            __result = true;
            return false;
        }

        private static bool PreDsVoidPrefixSkip() => !preferVanillaDrawStyle;

        #endregion

        #region 9. PsycastSynergies save prune (126x null-key load errors)

        private static FieldInfo psySpecsField;
        private static FieldInfo psyMedDataField;

        private static void InstallPsycastSynergiesSavePrune(Harmony harmony)
        {
            var gcType = AccessTools.TypeByName("PsycastSynergies.GameComponent_PsycastSynergies");
            if (gcType == null)
                return;

            var exposeData = AccessTools.DeclaredMethod(gcType, "ExposeData");
            psySpecsField = AccessTools.Field(gcType, "specs");
            psyMedDataField = AccessTools.Field(gcType, "medData");
            if (exposeData == null || (psySpecsField == null && psyMedDataField == null))
                return;

            harmony.Patch(
                exposeData,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PrePsycastSynergiesExposeData)) { priority = Priority.First });
            Log.Message($"{Tag}PsycastSynergies: pruning null/destroyed pawn keys from specs & medData before saving");
        }

        private static void PrePsycastSynergiesExposeData(object __instance)
        {
            if (__instance == null || Scribe.mode != LoadSaveMode.Saving)
                return;

            PruneDeadPawnKeys(psySpecsField?.GetValue(__instance) as IDictionary);
            PruneDeadPawnKeys(psyMedDataField?.GetValue(__instance) as IDictionary);
        }

        private static void PruneDeadPawnKeys(IDictionary dict)
        {
            if (dict == null || dict.Count == 0)
                return;

            List<object> toRemove = null;
            foreach (DictionaryEntry kv in dict)
            {
                if (!(kv.Key is Pawn p) || p.Destroyed || p.Discarded)
                {
                    if (toRemove == null) toRemove = new List<object>();
                    toRemove.Add(kv.Key);
                }
            }

            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                    dict.Remove(toRemove[i]);
            }
        }

        #endregion

        #region 10. Verb.TryCastNextBurstShot NRE shield (protects RedThirst hediff & melee attacks)

        private static bool syncTraceLooked;
        private static Action<string, string, Exception, bool> syncTracePoison;

        private static void PoisonSyncTrace(string site, string subject, Exception e)
        {
            try
            {
                if (!syncTraceLooked)
                {
                    syncTraceLooked = true;
                    var t = AccessTools.TypeByName("Multiplayer.Client.Desyncs.SyncTrace");
                    var m = t == null ? null : AccessTools.DeclaredMethod(t, "Poison",
                        new[] { typeof(string), typeof(string), typeof(Exception), typeof(bool) });
                    if (m != null)
                        syncTracePoison = (Action<string, string, Exception, bool>)Delegate.CreateDelegate(
                            typeof(Action<string, string, Exception, bool>), m);
                }
                syncTracePoison?.Invoke(site, subject, e, true);
            }
            catch
            {
                // Never escalate inside finalizer
            }
        }

        private static void InstallVerbBurstNreGuard(Harmony harmony)
        {
            var tryCastNext = AccessTools.Method(typeof(Verb), "TryCastNextBurstShot");
            if (tryCastNext == null)
                return;

            harmony.Patch(
                tryCastNext,
                finalizer: new HarmonyMethod(typeof(AuditPackFixes), nameof(FinVerbTryCastNextBurstShot)) { priority = Priority.Last });
            Log.Message($"{Tag}Verb.TryCastNextBurstShot: NRE shield active (resets verb state to prevent hediff deletion)");
        }

        private static Exception FinVerbTryCastNextBurstShot(Verb __instance, Exception __exception)
        {
            if (__exception == null)
                return null;

            if (__exception is NullReferenceException)
            {
                try
                {
                    string owner = __instance?.DirectOwner?.GetType().FullName ?? "null";
                    string caster = __instance?.Caster?.LabelShortCap ?? "null";
                    string verbType = __instance?.GetType().FullName ?? "null";
                    string eq = __instance?.EquipmentSource?.def?.defName ?? "null";
                    string target = __instance?.CurrentTarget.ToString() ?? "null";
                    // Row 595 (1e): include throw site, tool, hediffDef, and top stack lines; key WarningOnce by verb+site+tool.
                    var site = __exception.TargetSite != null
                        ? $"{__exception.TargetSite.DeclaringType?.FullName}.{__exception.TargetSite.Name}"
                        : "null";
                    var toolType = __instance?.tool?.GetType().Name ?? "null";
                    var toolLabel = __instance?.tool?.label ?? "null";
                    var hediffDef = __instance?.DirectOwner is HediffComp hc
                        ? (hc.parent?.def?.defName ?? "null")
                        : "null";
                    string stackExcerpt = "null";
                    if (!string.IsNullOrEmpty(__exception.StackTrace))
                    {
                        var lines = __exception.StackTrace.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        int take = Math.Min(lines.Length, 6);
                        var trimmed = new string[take];
                        for (int i = 0; i < take; i++)
                            trimmed[i] = lines[i].Trim();
                        stackExcerpt = string.Join(" | ", trimmed);
                    }
                    int warningKey = unchecked(0x5A3F19 ^ verbType.GetHashCode() ^ (site.GetHashCode() * 397) ^ (toolType.GetHashCode() * 17));
                    Log.WarningOnce(
                        $"{Tag}Verb.TryCastNextBurstShot NRE caught & verb reset (verb={verbType}, site={site}, owner={owner}, hediffDef={hediffDef}, caster={caster}, eq={eq}, tool={toolType}:{toolLabel}, target={target}): {__exception.Message} | stack={stackExcerpt}",
                        warningKey);
                    if (MP.IsInMultiplayer)
                        PoisonSyncTrace("Verb.TryCastNextBurstShot", $"{verbType}|{eq}", __exception);
                    __instance?.Reset();
                }
                catch
                {
                    // Never escalate inside finalizer
                }
                return null;
            }

            return __exception;
        }

        #endregion

        #region 11. Leo.AnyPawnCanRepairMechs EverWork guard

        private static void InstallAnyPawnRepairMechsGuard(Harmony harmony)
        {
            var patchType = AccessTools.TypeByName("Leo.AnyPawnCanRepairMechs.Patch_StatWorker_Mechanitor_ShouldShowFor");
            var postfix = patchType != null ? AccessTools.DeclaredMethod(patchType, "Postfix") : null;
            if (postfix == null)
                return;

            harmony.Patch(
                postfix,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreAnyPawnRepairMechsPostfix)) { priority = Priority.First });
            Log.Message($"{Tag}AnyPawnCanRepairMechs: guarded WorkIsActive with EverWork check");
        }

        private static bool PreAnyPawnRepairMechsPostfix(ref bool __0, StatRequest __1)
        {
            if (__0)
                return false;

            if (__1.Thing is Pawn p && p.workSettings != null && !p.workSettings.EverWork)
            {
                if (p.RaceProps != null && p.RaceProps.IsMechanoid && p.RaceProps.mechEnabledWorkTypes != null
                    && p.RaceProps.mechEnabledWorkTypes.Contains(WorkTypeDefOf.Smithing))
                {
                    __0 = true;
                }
                return false;
            }
            return true;
        }

        #endregion

        #region 12. HMDissection MedicalTraining disabled-worktype guard

        private static FieldInfo hmDissectionMedicalTrainingField;

        private static void InstallHMDissectionGuard(Harmony harmony)
        {
            var patchType = AccessTools.TypeByName("HMDissection.WorkSettingsPatches");
            var defOfType = AccessTools.TypeByName("HMDissection.DissectionDefOf");
            var target = patchType != null ? AccessTools.DeclaredMethod(patchType, "SetDissectionPriorityForPassionatedPawns", new[] { typeof(Pawn) }) : null;
            hmDissectionMedicalTrainingField = defOfType != null ? AccessTools.Field(defOfType, "MedicalTraining") : null;
            if (target == null || hmDissectionMedicalTrainingField == null)
                return;

            harmony.Patch(
                target,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreHMDissectionSetPriority)) { priority = Priority.First });
            Log.Message($"{Tag}HMDissection: guarded MedicalTraining priority against disabled worktypes");
        }

        private static bool PreHMDissectionSetPriority(Pawn pawn)
        {
            if (pawn?.workSettings == null || !pawn.workSettings.EverWork)
                return false;
            var wt = hmDissectionMedicalTrainingField?.GetValue(null) as WorkTypeDef;
            return wt != null && !pawn.WorkTypeIsDisabled(wt);
        }

        #endregion

        #region 13. SimpleLeadership invalid-tile (-1) guard

        private static void InstallSimpleLeadershipTileGuard(Harmony harmony)
        {
            var patchType = AccessTools.TypeByName("SimpleLeadership.PawnGroupMakerUtility_GeneratePawns_Patch");
            var prefix = patchType != null ? AccessTools.DeclaredMethod(patchType, "Prefix") : null;
            if (prefix == null)
                return;

            harmony.Patch(
                prefix,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreSimpleLeadershipGeneratePawns)) { priority = Priority.First });
            Log.Message($"{Tag}SimpleLeadership: guarded GeneratePawns prefix against invalid tile (-1)");
        }

        private static bool PreSimpleLeadershipGeneratePawns(PawnGroupMakerParms parms)
        {
            return parms != null && parms.tile.Valid;
        }

        #endregion

        #region 14. VEF.Weapons unspawned world-pawn warcasket-drop guard

        private static void InstallVefApparelRemovedSpawnedGuard(Harmony harmony)
        {
            var patchType = AccessTools.TypeByName("VEF.Weapons.VanillaExpandedFramework_Pawn_ApparelTracker_Notify_ApparelRemoved_Patch");
            var postfix = patchType != null ? AccessTools.DeclaredMethod(patchType, "Postfix") : null;
            if (postfix == null)
                return;

            harmony.Patch(
                postfix,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreVefNotifyApparelRemoved)) { priority = Priority.First });
            Log.Message($"{Tag}VEF.Weapons: guarded Notify_ApparelRemoved heavy-weapon drop for unspawned world pawns");
        }

        private static bool PreVefNotifyApparelRemoved(Pawn_ApparelTracker __instance)
        {
            Pawn p = __instance?.pawn;
            return p != null && p.Spawned && p.Map != null && p.Position.IsValid;
        }

        #endregion

        #region 15. BetterAutocastVPE save-time Area_ColdZone / UniqueIDsManager guard

        private static void InstallBetterAutocastSaveAreaGuard(Harmony harmony)
        {
            var patchType = AccessTools.TypeByName("BetterAutocastVPE.Patches.AddMissingAreas");
            var postfix = patchType != null ? AccessTools.DeclaredMethod(patchType, "Postfix") : null;
            if (postfix == null)
                return;

            harmony.Patch(
                postfix,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreBetterAutocastAddMissingAreas)) { priority = Priority.First });
            Log.Message($"{Tag}BetterAutocastVPE: restricted AddMissingAreas to LoadSaveMode.PostLoadInit (no save-time AreaID allocation)");
        }

        private static bool PreBetterAutocastAddMissingAreas() => Scribe.mode == LoadSaveMode.PostLoadInit;

        #endregion

        #region 16. Pawn_EquipmentTracker destroyed bondedWeapon cleanup on save

        private static void InstallBondedWeaponSaveCleanup(Harmony harmony)
        {
            var exposeData = AccessTools.Method(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.ExposeData));
            if (exposeData == null)
                return;

            harmony.Patch(
                exposeData,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PrePawnEquipmentTrackerExposeData)) { priority = Priority.First });
            Log.Message($"{Tag}Pawn_EquipmentTracker: clearing destroyed/discarded bondedWeapon refs before saving");
        }

        private static void PrePawnEquipmentTrackerExposeData(Pawn_EquipmentTracker __instance)
        {
            if (Scribe.mode == LoadSaveMode.Saving
                && __instance?.bondedWeapon != null
                && (__instance.bondedWeapon.Destroyed || __instance.bondedWeapon.Discarded))
            {
                __instance.bondedWeapon = null;
            }
        }

        #endregion

        #region 17. Universal Map/World.ExposeComponents IDisposable cleanup on LoadingVars

        private static void InstallExposeComponentsDisposeCleanup(Harmony harmony)
        {
            var mapExpose = AccessTools.DeclaredMethod(typeof(Map), "ExposeComponents");
            var worldExpose = AccessTools.DeclaredMethod(typeof(World), nameof(World.ExposeComponents));

            if (mapExpose != null)
            {
                harmony.Patch(
                    mapExpose,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreMapExposeComponentsDispose)) { priority = Priority.First });
            }

            if (worldExpose != null)
            {
                harmony.Patch(
                    worldExpose,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreWorldExposeComponentsDispose)) { priority = Priority.First });
            }

            Log.Message($"{Tag}Map/World.ExposeComponents: disposing throwaway IDisposable components before LoadingVars overwrite");
        }

        private static void PreMapExposeComponentsDispose(Map __instance)
        {
            if (Scribe.mode != LoadSaveMode.LoadingVars || __instance?.components == null)
                return;

            for (int i = __instance.components.Count - 1; i >= 0; i--)
            {
                MapComponent comp = __instance.components[i];
                if (comp is IDisposable disposable)
                {
                    try { disposable.Dispose(); }
                    catch (Exception e) { Log.Warning($"{Tag}Map.ExposeComponents dispose {comp.GetType().FullName} failed: {e.Message}"); }
                    __instance.components.RemoveAt(i);
                }
            }
        }

        private static void PreWorldExposeComponentsDispose(World __instance)
        {
            if (Scribe.mode != LoadSaveMode.LoadingVars)
                return;

            ClearGlittershipChunkInstance();

            if (__instance?.components == null)
                return;

            for (int i = __instance.components.Count - 1; i >= 0; i--)
            {
                WorldComponent comp = __instance.components[i];
                if (comp is IDisposable disposable)
                {
                    try { disposable.Dispose(); }
                    catch (Exception e) { Log.Warning($"{Tag}World.ExposeComponents dispose {comp.GetType().FullName} failed: {e.Message}"); }
                    __instance.components.RemoveAt(i);
                }
            }
        }

        #endregion

        #region 18. TyranidMod.MapComponent_AdvancedBarrierCache native grid dispose on Map.Dispose

        private static Type tyranidBarrierCacheType;
        private static AccessTools.FieldRef<object, NativeArray<ushort>> tyranidBarrierGridField;
        private static FieldInfo tyranidActiveCachesField;

        private static void InstallTyranidBarrierDispose(Harmony harmony)
        {
            tyranidBarrierCacheType = AccessTools.TypeByName("TyranidMod.MapComponent_AdvancedBarrierCache");
            if (tyranidBarrierCacheType == null)
                return;

            if (AccessTools.DeclaredField(tyranidBarrierCacheType, "enemyPathOffsetGrid") == null)
                return;

            tyranidBarrierGridField = AccessTools.FieldRefAccess<NativeArray<ushort>>(tyranidBarrierCacheType, "enemyPathOffsetGrid");
            tyranidActiveCachesField = AccessTools.DeclaredField(tyranidBarrierCacheType, "activeCaches");

            var mapDispose = AccessTools.DeclaredMethod(typeof(Map), nameof(Map.Dispose));
            if (mapDispose == null)
                return;

            harmony.Patch(
                mapDispose,
                postfix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PostMapDisposeTyranidBarrier)));
            Log.Message($"{Tag}TyranidMod: disposing MapComponent_AdvancedBarrierCache.enemyPathOffsetGrid on Map.Dispose");
        }

        private static void PostMapDisposeTyranidBarrier(Map __instance)
        {
            if (__instance == null || tyranidBarrierCacheType == null)
                return;

            try
            {
                if (tyranidActiveCachesField?.GetValue(null) is IDictionary activeCaches)
                    activeCaches.Remove(__instance);

                MapComponent comp = __instance.GetComponent(tyranidBarrierCacheType);
                if (comp != null && tyranidBarrierGridField != null)
                {
                    ref NativeArray<ushort> grid = ref tyranidBarrierGridField(comp);
                    if (grid.IsCreated)
                        grid.Dispose();
                }
            }
            catch (Exception e)
            {
                Log.Warning($"{Tag}TyranidMod barrier cache dispose failed: {e.Message}");
            }
        }

        #endregion

        #region 19. LordManager StencilDrawerForCells stale sourceLord cleanup

        private static void InstallLordStencilDrawerCleanup(Harmony harmony)
        {
            var removeLord = AccessTools.DeclaredMethod(typeof(LordManager), nameof(LordManager.RemoveLord), new[] { typeof(Lord) });
            var exposeData = AccessTools.DeclaredMethod(typeof(LordManager), nameof(LordManager.ExposeData));

            if (removeLord != null)
            {
                harmony.Patch(
                    removeLord,
                    postfix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PostLordManagerRemoveLord)));
            }

            if (exposeData != null)
            {
                harmony.Patch(
                    exposeData,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreLordManagerExposeData)) { priority = Priority.First });
            }

            Log.Message($"{Tag}LordManager: clearing stale StencilDrawerForCells.sourceLord refs on RemoveLord and save");
        }

        private static void PostLordManagerRemoveLord(LordManager __instance, Lord oldLord)
        {
            if (__instance?.stencilDrawers == null || oldLord == null)
                return;

            var drawers = __instance.stencilDrawers;
            for (int i = 0; i < drawers.Count; i++)
            {
                var sd = drawers[i];
                if (sd != null && sd.sourceLord == oldLord)
                    sd.sourceLord = null;
            }
        }

        private static void PreLordManagerExposeData(LordManager __instance)
        {
            if (Scribe.mode != LoadSaveMode.Saving || __instance?.stencilDrawers == null)
                return;

            var drawers = __instance.stencilDrawers;
            var lords = __instance.lords;
            for (int i = 0; i < drawers.Count; i++)
            {
                var sd = drawers[i];
                if (sd?.sourceLord != null && (lords == null || !lords.Contains(sd.sourceLord)))
                    sd.sourceLord = null;
            }
        }

        #endregion

        #region 20. AlteredCarbon.NeuralData discarded pawn save prune

        private static FieldInfo acRelationsField;
        private static FieldInfo acOtherPawnRelationsField;
        private static FieldInfo acRelatedPawnsField;
        private static FieldInfo acHostPawnField;
        private static FieldInfo acRelativeRescueField;

        private static void InstallAlteredCarbonSavePrune(Harmony harmony)
        {
            var ndType = AccessTools.TypeByName("AlteredCarbon.NeuralData");
            if (ndType == null)
                return;

            var exposeData = AccessTools.DeclaredMethod(ndType, "ExposeData");
            if (exposeData == null)
                return;

            acRelationsField = AccessTools.Field(ndType, "relations");
            acOtherPawnRelationsField = AccessTools.Field(ndType, "otherPawnRelations");
            acRelatedPawnsField = AccessTools.Field(ndType, "relatedPawns");
            acHostPawnField = AccessTools.Field(ndType, "hostPawn");
            acRelativeRescueField = AccessTools.Field(ndType, "relativeInvolvedInRescueQuest");

            harmony.Patch(
                exposeData,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreAlteredCarbonNeuralDataExposeData)) { priority = Priority.First });
            Log.Message($"{Tag}AlteredCarbon: pruning discarded pawn references from NeuralData before saving");
        }

        private static void PreAlteredCarbonNeuralDataExposeData(object __instance)
        {
            if (Scribe.mode != LoadSaveMode.Saving || __instance == null)
                return;

            if (acRelationsField?.GetValue(__instance) is List<DirectPawnRelation> relations)
            {
                for (int i = relations.Count - 1; i >= 0; i--)
                {
                    var r = relations[i];
                    if (r == null || r.otherPawn == null || r.otherPawn.Discarded)
                        relations.RemoveAt(i);
                }
            }

            if (acOtherPawnRelationsField?.GetValue(__instance) is Dictionary<DirectPawnRelation, Pawn> otherRels && otherRels.Count > 0)
            {
                List<DirectPawnRelation> toRemove = null;
                foreach (var kv in otherRels)
                {
                    if (kv.Key == null || kv.Key.otherPawn == null || kv.Key.otherPawn.Discarded
                        || kv.Value == null || kv.Value.Discarded)
                    {
                        toRemove ??= new List<DirectPawnRelation>();
                        toRemove.Add(kv.Key);
                    }
                }
                if (toRemove != null)
                {
                    for (int i = 0; i < toRemove.Count; i++)
                        otherRels.Remove(toRemove[i]);
                }
            }

            if (acRelatedPawnsField?.GetValue(__instance) is List<Pawn> relatedPawns)
            {
                for (int i = relatedPawns.Count - 1; i >= 0; i--)
                {
                    var p = relatedPawns[i];
                    if (p == null || p.Discarded)
                        relatedPawns.RemoveAt(i);
                }
            }

            if (acHostPawnField != null && acHostPawnField.GetValue(__instance) is Pawn hostPawn && hostPawn.Discarded)
                acHostPawnField.SetValue(__instance, null);

            if (acRelativeRescueField != null && acRelativeRescueField.GetValue(__instance) is Pawn relPawn && relPawn.Discarded)
                acRelativeRescueField.SetValue(__instance, null);
        }

        #endregion

        #region 21. USH_GE.WorldComponent_GlittershipChunk singleton reset

        private static MethodInfo glitterChunkInstanceGetter;
        private static MethodInfo glitterChunkInstanceSetter;

        private static void InstallGlittershipChunkReset(Harmony harmony)
        {
            var chunkType = AccessTools.TypeByName("USH_GE.WorldComponent_GlittershipChunk");
            if (chunkType == null)
                return;

            glitterChunkInstanceGetter = AccessTools.PropertyGetter(chunkType, "Instance");
            glitterChunkInstanceSetter = AccessTools.PropertySetter(chunkType, "Instance");
            if (glitterChunkInstanceSetter == null)
                return;

            var clearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
            {
                harmony.Patch(
                    clearAll,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(ClearGlittershipChunkInstance)));
            }

            var ctor = AccessTools.DeclaredConstructor(chunkType, new[] { typeof(World) });
            if (ctor != null)
            {
                harmony.Patch(
                    ctor,
                    prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreGlittershipChunkCtor)) { priority = Priority.First });
            }

            Log.Message($"{Tag}GlittertechExpansion: clearing stale WorldComponent_GlittershipChunk.Instance across world loads/unloads");
        }

        private static void ClearGlittershipChunkInstance()
        {
            if (glitterChunkInstanceSetter == null)
                return;
            try { glitterChunkInstanceSetter.Invoke(null, new object[] { null }); }
            catch { }
        }

        private static void PreGlittershipChunkCtor(World world)
        {
            if (glitterChunkInstanceGetter == null || glitterChunkInstanceSetter == null)
                return;

            try
            {
                if (glitterChunkInstanceGetter.Invoke(null, null) is WorldComponent existing
                    && (existing.world != world || Scribe.mode == LoadSaveMode.LoadingVars))
                {
                    glitterChunkInstanceSetter.Invoke(null, new object[] { null });
                }
            }
            catch { }
        }

        #endregion

        #region 22. Pawn_FlightTracker.Notify_JobStarted null-job guard

        private static void InstallFlightTrackerNullJobGuard(Harmony harmony)
        {
            var notifyJobStarted = AccessTools.DeclaredMethod(typeof(Pawn_FlightTracker), nameof(Pawn_FlightTracker.Notify_JobStarted), new[] { typeof(Job) });
            if (notifyJobStarted == null)
                return;

            harmony.Patch(
                notifyJobStarted,
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreFlightTrackerNotifyJobStarted)) { priority = Priority.First });
            Log.Message($"{Tag}Pawn_FlightTracker.Notify_JobStarted: silent null-job guard active");
        }

        private static bool PreFlightTrackerNotifyJobStarted(Job job) => job != null && job.def != null;

        #endregion
    }

    #region 7. Modern Psycasts UI (astryl.modernpsycastsui) PsySet MP sync

    [MpCompatFor("astryl.modernpsycastsui")]
    public class ModernPsycastsUICompat
    {
        private const string Tag = "[MPCompat - ModernPsycastsUI] ";

        private static Type psysetType;
        private static AccessTools.FieldRef<object, IEnumerable> psysetAbilitiesField;
        private static AccessTools.FieldRef<object, string> psysetNameField;
        private static AccessTools.FieldRef<object, IList> hediffPsysetsList;
        private static FastInvokeHandler removePsysetMethod;

        private static FastInvokeHandler abilityDefHashSetClearMethod;
        private static FastInvokeHandler abilityDefHashSetAddMethod;
        private static Type abilityDefHashSetType;

        private static AccessTools.FieldRef<Hediff> drawerHediffField;
        private static AccessTools.FieldRef<object> drawerEditingSetField;
        private static AccessTools.FieldRef<object, object> renamePsysetField;

        private static readonly ConditionalWeakTable<object, Hediff> RenameDialogHediffs = new ConditionalWeakTable<object, Hediff>();

        public ModernPsycastsUICompat(ModContentPack mod)
        {
            var drawerType = AccessTools.TypeByName("ModernPsycastsUI.ModernPsycastsDrawer");
            var dialogRenameType = AccessTools.TypeByName("ModernPsycastsUI.Dialog_ModernRename");
            var foundPsysetType = AccessTools.TypeByName("VanillaPsycastsExpanded.PsySet");
            var hediffType = AccessTools.TypeByName("VanillaPsycastsExpanded.Hediff_PsycastAbilities");
            var abilityDefType = AccessTools.TypeByName("VEF.Abilities.AbilityDef");

            if (drawerType == null || dialogRenameType == null || foundPsysetType == null || hediffType == null || abilityDefType == null)
            {
                Log.Warning($"{Tag}required ModernPsycastsUI/VPE types not found; PsySet sync skipped");
                return;
            }

            var hediffField = AccessTools.DeclaredField(drawerType, "hediff");
            var editingSetField = AccessTools.DeclaredField(drawerType, "editingSet");
            var drawPsysetList = AccessTools.DeclaredMethod(drawerType, "DrawPsysetList", new[] { typeof(Rect) });
            var drawPsysetEditor = AccessTools.DeclaredMethod(drawerType, "DrawPsysetEditor", new[] { typeof(Rect) });
            var removePsySet = AccessTools.DeclaredMethod(hediffType, "RemovePsySet", new[] { foundPsysetType });
            var dialogRenameCtor = AccessTools.DeclaredConstructor(dialogRenameType, new[] { foundPsysetType });
            var dialogRenameDrawBody = AccessTools.DeclaredMethod(dialogRenameType, "DrawBody", new[] { typeof(Rect) });

            if (hediffField == null
                || editingSetField == null
                || drawPsysetList == null
                || drawPsysetEditor == null
                || removePsySet == null
                || dialogRenameCtor == null
                || dialogRenameDrawBody == null)
            {
                Log.Warning($"{Tag}required ModernPsycastsUI/VPE members not found; PsySet sync skipped");
                return;
            }

            psysetType = foundPsysetType;
            psysetAbilitiesField = AccessTools.FieldRefAccess<IEnumerable>(foundPsysetType, "Abilities");
            psysetNameField = AccessTools.FieldRefAccess<string>(foundPsysetType, "Name");
            hediffPsysetsList = AccessTools.FieldRefAccess<IList>(hediffType, "psysets");
            removePsysetMethod = MethodInvoker.GetHandler(removePsySet);

            abilityDefHashSetType = typeof(HashSet<>).MakeGenericType(abilityDefType);
            abilityDefHashSetClearMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(abilityDefHashSetType, "Clear"));
            abilityDefHashSetAddMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(abilityDefHashSetType, "Add", new[] { abilityDefType }));

            drawerHediffField = AccessTools.StaticFieldRefAccess<Hediff>(hediffField);
            drawerEditingSetField = AccessTools.StaticFieldRefAccess<object>(editingSetField);
            renamePsysetField = AccessTools.FieldRefAccess<object>(dialogRenameType, "psyset");

            MP.RegisterSyncMethod(typeof(ModernPsycastsUICompat), nameof(SyncCreatePsyset));
            MP.RegisterSyncMethod(typeof(ModernPsycastsUICompat), nameof(SyncUpdatePsysetAbilities));
            MP.RegisterSyncMethod(typeof(ModernPsycastsUICompat), nameof(SyncRemovePsyset));
            MP.RegisterSyncMethod(typeof(ModernPsycastsUICompat), nameof(SyncRenamePsyset));

            var self = typeof(ModernPsycastsUICompat);
            MpCompat.harmony.Patch(
                drawPsysetList,
                prefix: new HarmonyMethod(self, nameof(PreDrawPsysetList)),
                postfix: new HarmonyMethod(self, nameof(PostDrawPsysetList)));
            MpCompat.harmony.Patch(
                drawPsysetEditor,
                prefix: new HarmonyMethod(self, nameof(PreDrawPsysetEditor)),
                postfix: new HarmonyMethod(self, nameof(PostDrawPsysetEditor)));
            MpCompat.harmony.Patch(
                removePsySet,
                prefix: new HarmonyMethod(self, nameof(PreRemovePsySet)));
            MpCompat.harmony.Patch(
                dialogRenameCtor,
                postfix: new HarmonyMethod(self, nameof(PostDialogRenameCtor)));
            MpCompat.harmony.Patch(
                dialogRenameDrawBody,
                prefix: new HarmonyMethod(self, nameof(PreRenameDrawBody)),
                postfix: new HarmonyMethod(self, nameof(PostRenameDrawBody)));

            Log.Message($"{Tag}PsySet create/edit/remove/rename sync active");
        }

        private static void PreDrawPsysetList(out int __state)
        {
            if (!MP.IsInMultiplayer)
            {
                __state = -1;
                return;
            }

            Hediff hediff = drawerHediffField();
            IList list = hediff != null ? hediffPsysetsList(hediff) : null;
            __state = list?.Count ?? -1;
        }

        private static void PostDrawPsysetList(int __state)
        {
            if (!MP.IsInMultiplayer || __state < 0)
                return;

            Hediff hediff = drawerHediffField();
            IList list = hediff != null ? hediffPsysetsList(hediff) : null;
            if (list != null && list.Count > __state)
                SyncCreatePsyset(hediff, list.Count);
        }

        private static void SyncCreatePsyset(Hediff hediff, int expectedCount)
        {
            if (hediff == null)
                return;

            IList list = hediffPsysetsList(hediff);
            if (list == null || list.Count >= expectedCount)
                return;

            object psyset = Activator.CreateInstance(psysetType);
            psysetNameField(psyset) = "VPE.Untitled".Translate();
            list.Add(psyset);
        }

        private static void PreDrawPsysetEditor(out (object set, int count) __state)
        {
            if (!MP.IsInMultiplayer)
            {
                __state = default;
                return;
            }

            object set = drawerEditingSetField();
            int count = set != null ? psysetAbilitiesField(set).EnumerableCount() : -1;
            __state = (set, count);
        }

        private static void PostDrawPsysetEditor((object set, int count) __state)
        {
            if (!MP.IsInMultiplayer || __state.set == null || __state.count < 0)
                return;

            Hediff hediff = drawerHediffField();
            object currentSet = drawerEditingSetField();
            if (hediff == null || currentSet == null || !ReferenceEquals(currentSet, __state.set))
                return;

            Def[] defs = psysetAbilitiesField(currentSet).Cast<Def>().ToArray();
            if (defs.Length == __state.count)
                return;

            IList list = hediffPsysetsList(hediff);
            int index = list != null ? list.IndexOf(currentSet) : -1;
            if (index >= 0)
                SyncUpdatePsysetAbilities(hediff, index, defs);
        }

        private static void SyncUpdatePsysetAbilities(Hediff hediff, int psysetIndex, Def[] defs)
        {
            if (hediff == null)
                return;

            IList list = hediffPsysetsList(hediff);
            if (list == null || psysetIndex < 0 || psysetIndex >= list.Count)
                return;

            object psyset = list[psysetIndex];
            if (psyset == null)
                return;

            IEnumerable existingSet = psysetAbilitiesField(psyset);
            if (existingSet == null || !abilityDefHashSetType.IsInstanceOfType(existingSet))
            {
                existingSet = (IEnumerable)Activator.CreateInstance(abilityDefHashSetType);
                psysetAbilitiesField(psyset) = existingSet;
            }
            else
            {
                abilityDefHashSetClearMethod(existingSet);
            }

            if (defs != null)
            {
                for (int i = 0; i < defs.Length; i++)
                {
                    if (defs[i] != null)
                        abilityDefHashSetAddMethod(existingSet, defs[i]);
                }
            }
        }

        private static bool PreRemovePsySet(Hediff __instance, object __0)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;

            if (__instance == null || __0 == null)
                return false;

            IList list = hediffPsysetsList(__instance);
            int index = list != null ? list.IndexOf(__0) : -1;
            if (index >= 0)
                SyncRemovePsyset(__instance, index);

            return false;
        }

        private static void SyncRemovePsyset(Hediff hediff, int psysetIndex)
        {
            if (hediff == null)
                return;

            IList list = hediffPsysetsList(hediff);
            if (list == null || psysetIndex < 0 || psysetIndex >= list.Count)
                return;

            object psyset = list[psysetIndex];
            if (psyset != null)
                removePsysetMethod(hediff, psyset);
        }

        private static void PostDialogRenameCtor(object __instance)
        {
            if (__instance == null)
                return;

            Hediff hediff = drawerHediffField();
            if (hediff != null)
            {
                RenameDialogHediffs.Remove(__instance);
                RenameDialogHediffs.Add(__instance, hediff);
            }
        }

        private static void PreRenameDrawBody(object __instance, out string __state)
        {
            if (!MP.IsInMultiplayer || __instance == null)
            {
                __state = null;
                return;
            }

            object psyset = renamePsysetField(__instance);
            __state = psyset != null ? psysetNameField(psyset) : null;
        }

        private static void PostRenameDrawBody(object __instance, string __state)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;

            object psyset = renamePsysetField(__instance);
            if (psyset == null)
                return;

            string newName = psysetNameField(psyset);
            if (string.Equals(newName, __state, StringComparison.Ordinal))
                return;

            if (!RenameDialogHediffs.TryGetValue(__instance, out Hediff hediff) || hediff == null)
                hediff = drawerHediffField();

            IList list = hediff != null ? hediffPsysetsList(hediff) : null;
            int index = list != null ? list.IndexOf(psyset) : -1;
            if (hediff != null && index >= 0 && newName != null)
            {
                psysetNameField(psyset) = __state;
                SyncRenamePsyset(hediff, index, newName);
            }
        }

        private static void SyncRenamePsyset(Hediff hediff, int psysetIndex, string newName)
        {
            if (hediff == null || newName == null)
                return;

            IList list = hediffPsysetsList(hediff);
            if (list == null || psysetIndex < 0 || psysetIndex >= list.Count)
                return;

            object psyset = list[psysetIndex];
            if (psyset != null)
                psysetNameField(psyset) = newName;
        }
    }

    #endregion
}
