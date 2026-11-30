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
using UnityEngine;
using Verse;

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
                prefix: new HarmonyMethod(typeof(AuditPackFixes), nameof(PreAddMinifiedFor)) { priority = Priority.First });
            Log.Message($"{Tag}MinifyEverything: skipping non-buildable non-minifiable buildings before Blueprint_Install generation");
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
