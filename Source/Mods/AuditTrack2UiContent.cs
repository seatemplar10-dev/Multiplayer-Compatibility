using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Track 2 UI->Sim desync fixes for Vehicles, Gravships, VEF, Outposts, 40k, Psycasts, and Content Mods.
    /// Every patch is strictly no-op in single-player, null-safe on startup, and uses only natively
    /// MP-serializable parameter types so zero SyncValidation warnings occur.
    /// </summary>
    internal static class Track2UiLog
    {
        public const string Tag = "[MPCompat - Track2UiCnt] ";

        public static void Ok(string mod, string detail) => Log.Message(Tag + mod + ": " + detail);
        public static void Warn(string mod, string detail) => Log.Warning(Tag + mod + ": " + detail);
        public static void Fail(string mod, string detail, Exception e) => Log.Error(Tag + mod + ": " + detail + " failed: " + e);

        public static bool ShouldSyncUi() => MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand;
        public static bool ShouldSyncDirect() => ShouldSyncUi();

        public static ThingComp FindCompByType(Thing thing, Type compType)
        {
            if (thing is not ThingWithComps twc || compType == null || twc.AllComps == null)
                return null;
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
                if (compType.IsInstanceOfType(comps[i]))
                    return comps[i];
            return null;
        }

        public static Hediff FindHediffByLoadId(Pawn pawn, int loadId)
        {
            var hediffs = pawn?.health?.hediffSet?.hediffs;
            if (hediffs == null) return null;
            for (int i = 0; i < hediffs.Count; i++)
                if (hediffs[i].loadID == loadId)
                    return hediffs[i];
            return null;
        }

        public static object FindVefAbility(Pawn pawn, string defName, Type abilityType)
        {
            if (pawn == null || string.IsNullOrEmpty(defName)) return null;
            var compAbType = AccessTools.TypeByName("VEF.Abilities.CompAbilities");
            if (compAbType == null) return null;
            var comp = FindCompByType(pawn, compAbType);
            if (comp == null) return null;
            var learnedF = AccessTools.Field(compAbType, "learnedAbilities");
            if (learnedF?.GetValue(comp) is not IEnumerable list) return null;
            foreach (var ab in list)
            {
                if (ab == null) continue;
                if (abilityType != null && !abilityType.IsInstanceOfType(ab)) continue;
                var def = AccessTools.Field(ab.GetType(), "def")?.GetValue(ab) as Def;
                if (def != null && def.defName == defName)
                    return ab;
            }
            return null;
        }

        public static RimWorld.Ability FindVanillaAbility(Pawn pawn, string defName)
        {
            var list = pawn?.abilities?.abilities;
            if (list == null || string.IsNullOrEmpty(defName)) return null;
            for (int i = 0; i < list.Count; i++)
                if (list[i]?.def?.defName == defName)
                    return list[i];
            return null;
        }
    }

    // =========================================================================
    // 1. Vanilla Expanded Framework (oskarpotocki.vanillafactionsexpanded.core)
    // Note: Outposts.Outpost_ChooseResult.GetGizmos lambda 2 is ALREADY synced
    // in Source_Referenced/VanillaExpandedFrameworkReferenced.cs:57.
    // Missing 1.7 gap fixed here: VEF.Weapons.CompMultiVerbWeapon.ActiveVerb
    // (covers all 4 switch modes in CompGetSwitchModeGizmo).
    // =========================================================================
    [MpCompatFor("oskarpotocki.vanillafactionsexpanded.core")]
    public class AuditT2_VefCore
    {
        private static Type multiVerbType;
        private static FieldInfo equippableField;
        private static MethodInfo setActiveVerbM;

        public AuditT2_VefCore(ModContentPack mod)
        {
            try
            {
                multiVerbType = AccessTools.TypeByName("VEF.Weapons.CompMultiVerbWeapon");
                if (multiVerbType == null)
                {
                    Track2UiLog.Warn("VEF Core", "VEF.Weapons.CompMultiVerbWeapon not found, skipping");
                    return;
                }
                equippableField = AccessTools.Field(multiVerbType, "equippable");
                setActiveVerbM = AccessTools.PropertySetter(multiVerbType, "ActiveVerb");
                if (equippableField == null || setActiveVerbM == null)
                {
                    Track2UiLog.Warn("VEF Core", "CompMultiVerbWeapon members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_VefCore), nameof(SyncSetMultiVerb)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(setActiveVerbM,
                    prefix: new HarmonyMethod(typeof(AuditT2_VefCore), nameof(PreSetActiveVerb)));
                Track2UiLog.Ok("VEF Core", "CompMultiVerbWeapon.ActiveVerb synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VEF Core", "setup", e);
            }
        }

        private static bool PreSetActiveVerb(ThingComp __instance, Verb value)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || value?.verbProps == null)
                return true;
            var label = value.verbProps.untranslatedLabel;
            if (string.IsNullOrEmpty(label))
                return true;
            SyncSetMultiVerb(__instance, label);
            return false;
        }

        private static void SyncSetMultiVerb(ThingComp comp, string verbLabel)
        {
            if (comp == null || !multiVerbType.IsInstanceOfType(comp) || string.IsNullOrEmpty(verbLabel))
                return;
            var eq = equippableField.GetValue(comp) as CompEquippable;
            var verbs = eq?.AllVerbs;
            if (verbs == null) return;
            for (int i = 0; i < verbs.Count; i++)
            {
                var v = verbs[i];
                if (v?.verbProps != null && v.verbProps.untranslatedLabel == verbLabel)
                {
                    setActiveVerbM.Invoke(comp, new object[] { v });
                    return;
                }
            }
        }
    }

    // =========================================================================
    // 2. Vanilla Gravship Expanded Ch1 (vanillaexpanded.gravship)
    // Note: Building_Agrocell, CompGravheatAbsorber.AbsorbGravheat,
    // Dialog_ConfigureVacuumRequirement.SetSelectedVacCheckpointsTo, and
    // Window_SetDesiredMaintenance are ALREADY synced in
    // Source_Referenced/VanillaGravshipExpanded.cs.
    // Missing gap fixed here: CompScannerCluster ActiveModule/PassiveModule +
    // DeepScannerModule/LongRangeMineralScannerModule FloatMenuSelectMineable.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship")]
    public class AuditT2_Vge1
    {
        private static Type clusterType, deepModType, longModType, iModType;
        private static PropertyInfo componentsProp, moduleKeyProp, scannerClusterProp;
        private static MethodInfo setActiveM, setPassiveM;
        private static FieldInfo deepTargetField, longTargetField;

        public AuditT2_Vge1(ModContentPack mod)
        {
            try
            {
                clusterType = AccessTools.TypeByName("VanillaGravshipExpanded.CompScannerCluster");
                if (clusterType == null)
                {
                    Track2UiLog.Warn("VGE Ch1", "CompScannerCluster not found, skipping");
                    return;
                }

                iModType = AccessTools.Inner(clusterType, "IScannerClusterModule");
                componentsProp = AccessTools.Property(clusterType, "Components");
                setActiveM = AccessTools.PropertySetter(clusterType, "ActiveModule");
                setPassiveM = AccessTools.PropertySetter(clusterType, "PassiveModule");
                moduleKeyProp = iModType == null ? null : AccessTools.Property(iModType, "ScannerModuleKey");
                scannerClusterProp = iModType == null ? null : AccessTools.Property(iModType, "ScannerCluster");

                deepModType = AccessTools.TypeByName("VanillaGravshipExpanded.CompScannerCluster_DeepScannerModule");
                longModType = AccessTools.TypeByName("VanillaGravshipExpanded.CompScannerCluster_LongRangeMineralScannerModule");
                deepTargetField = deepModType == null ? null : AccessTools.Field(deepModType, "targetMineable");
                longTargetField = longModType == null ? null : AccessTools.Field(longModType, "targetMineable");

                int patched = 0;
                if (setActiveM != null && moduleKeyProp != null && componentsProp != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_Vge1), nameof(SyncSetClusterModule)).CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(setActiveM, prefix: new HarmonyMethod(typeof(AuditT2_Vge1), nameof(PreSetActiveModule)));
                    patched++;
                }
                if (setPassiveM != null && moduleKeyProp != null && componentsProp != null)
                {
                    MpCompat.harmony.Patch(setPassiveM, prefix: new HarmonyMethod(typeof(AuditT2_Vge1), nameof(PreSetPassiveModule)));
                    patched++;
                }

                var deepSelectM = deepModType == null ? null : AccessTools.DeclaredMethod(deepModType, "FloatMenuSelectMineable", new[] { typeof(ThingDef) });
                var longSelectM = longModType == null ? null : AccessTools.DeclaredMethod(longModType, "FloatMenuSelectMineable", new[] { typeof(ThingDef) });
                if ((deepSelectM != null || longSelectM != null) && scannerClusterProp != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_Vge1), nameof(SyncSelectMineable));
                    if (deepSelectM != null)
                    {
                        MpCompat.harmony.Patch(deepSelectM, prefix: new HarmonyMethod(typeof(AuditT2_Vge1), nameof(PreDeepSelectMineable)));
                        patched++;
                    }
                    if (longSelectM != null)
                    {
                        MpCompat.harmony.Patch(longSelectM, prefix: new HarmonyMethod(typeof(AuditT2_Vge1), nameof(PreLongSelectMineable)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("VGE Ch1", $"CompScannerCluster synced ({patched} hooks)");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VGE Ch1", "setup", e);
            }
        }

        private static bool PreSetActiveModule(ThingComp __instance, object value)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            var key = value == null ? "" : (moduleKeyProp.GetValue(value) as string ?? "");
            SyncSetClusterModule(__instance, key, false);
            return false;
        }

        private static bool PreSetPassiveModule(ThingComp __instance, object value)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            var key = value == null ? "" : (moduleKeyProp.GetValue(value) as string ?? "");
            SyncSetClusterModule(__instance, key, true);
            return false;
        }

        private static void SyncSetClusterModule(ThingComp clusterComp, string moduleKey, bool passive)
        {
            if (clusterComp == null || !clusterType.IsInstanceOfType(clusterComp)) return;
            object found = null;
            if (!string.IsNullOrEmpty(moduleKey) && componentsProp.GetValue(clusterComp) is IEnumerable list)
            {
                foreach (var item in list)
                {
                    if (item != null && (moduleKeyProp.GetValue(item) as string) == moduleKey)
                    {
                        found = item;
                        break;
                    }
                }
            }
            if (passive) setPassiveM?.Invoke(clusterComp, new[] { found });
            else setActiveM?.Invoke(clusterComp, new[] { found });
        }

        private static bool PreDeepSelectMineable(ThingDef mineable) => InterceptSelectMineable(mineable, false);
        private static bool PreLongSelectMineable(ThingDef mineable) => InterceptSelectMineable(mineable, true);

        private static bool InterceptSelectMineable(ThingDef mineable, bool longRange)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            var modType = longRange ? longModType : deepModType;
            var things = new List<Thing>();
            if (Find.Selector?.SelectedObjects != null && modType != null)
            {
                foreach (var obj in Find.Selector.SelectedObjects)
                    if (obj is ThingWithComps twc && Track2UiLog.FindCompByType(twc, modType) != null)
                        things.Add(twc);
            }
            if (things.Count > 0)
                SyncSelectMineable(things, mineable, longRange);
            return false;
        }

        private static void SyncSelectMineable(List<Thing> things, ThingDef mineable, bool longRange)
        {
            if (things == null) return;
            var modType = longRange ? longModType : deepModType;
            var targetField = longRange ? longTargetField : deepTargetField;
            if (modType == null || targetField == null || setActiveM == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                var comp = Track2UiLog.FindCompByType(things[i], modType);
                if (comp == null) continue;
                targetField.SetValue(comp, mineable);
                var cluster = scannerClusterProp.GetValue(comp);
                if (cluster != null)
                    setActiveM.Invoke(cluster, new object[] { comp });
            }
        }
    }

    // =========================================================================
    // 3. Vanilla Gravship Expanded Ch2 (vanillaexpanded.gravship2)
    // Fixes: CompEscapePod (autoRebuild, EvacuationActive, ClaimIfNeeded),
    // CompLaunchable_Warpod (LaunchHellpodTo, LaunchWarpodTo),
    // Dialog_VacuumWarningLight OK, WorldComponent_GravshipCombat tribute
    // dialog (PayTribute, Postpone, SpawnActiveWarplatform) & JobDriver_CallSalvagerStation,
    // Designator_GenerateEmptyOrbit (explicit PlanetTile).
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship2")]
    public class AuditT2_Vge2
    {
        // CompEscapePod
        private static Type escapePodType, escapeMapCompType, cmdNoInheritType;
        private static FieldInfo epAutoRebuildF, epMapCompF;
        private static PropertyInfo mcEvacActiveProp;
        private static MethodInfo epClaimM, epActivateSustainerM;

        // CompLaunchable_Warpod
        private static Type warpodType;
        private static MethodInfo launchHellpodM, launchWarpodM;

        // Dialog_VacuumWarningLight
        private static Type vacLightDialogType, vacLightCompType;
        private static PropertyInfo vacLevelProp, vacEvacProp;
        private static FieldInfo vacDlgCurValF, vacDlgEvacF, vacDlgEvacCfgF;

        // WorldComponent_GravshipCombat
        private static Type combatWcType, gravEngineTrackerType;
        private static PropertyInfo combatWcInstProp;
        private static FieldInfo combatWcInstField;
        private static MethodInfo payTributeM, spawnWarplatformM, getPlayerEngineM;
        private static FieldInfo engineLockedF, tributeDemandTickF, salvagerDelayDaysF;
        private static System.WeakReference<Dialog_NodeTree> trackedTributeDialog;

        private static object GetCombatWcInstance()
            => combatWcInstProp != null ? combatWcInstProp.GetValue(null) : combatWcInstField?.GetValue(null);

        // Designator_GenerateEmptyOrbit
        private static Type genEmptyOrbitType, internalDefOfType;
        private static FieldInfo emptySpaceObjDefF, emptySpaceMapGenF;

        private sealed class VacLightSnap
        {
            public List<(Thing thing, ThingComp comp, float level, bool evac)> entries = new();
        }

        public AuditT2_Vge2(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                // 3a) CompEscapePod
                escapePodType = AccessTools.TypeByName("VanillaGravshipExpanded2.CompEscapePod");
                if (escapePodType != null)
                {
                    epAutoRebuildF = AccessTools.Field(escapePodType, "autoRebuild");
                    epMapCompF = AccessTools.Field(escapePodType, "mapComp");
                    epClaimM = AccessTools.DeclaredMethod(escapePodType, "ClaimIfNeeded");
                    epActivateSustainerM = AccessTools.DeclaredMethod(escapePodType, "ActivateAndMaintainSustainer");
                    escapeMapCompType = epMapCompF?.FieldType;
                    mcEvacActiveProp = escapeMapCompType == null ? null : AccessTools.Property(escapeMapCompType, "EvacuationActive");
                    cmdNoInheritType = AccessTools.TypeByName("VanillaGravshipExpanded2.Command_Toggle_NoInheritInteractions");

                    if (epClaimM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncEscapePodClaim)).CancelIfAnyArgNull();
                        h.Patch(epClaimM, prefix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PreEscapePodClaim)));
                        patched++;
                    }

                    var getGizmos = AccessTools.DeclaredMethod(escapePodType, "CompGetGizmosExtra");
                    if (getGizmos != null && epAutoRebuildF != null && mcEvacActiveProp != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncEscapePodAutoRebuild)).CancelIfAnyArgNull();
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncEscapePodEvacuation));
                        h.Patch(getGizmos, postfix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PostEscapePodGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                // 3b) CompLaunchable_Warpod
                warpodType = AccessTools.TypeByName("VanillaGravshipExpanded2.CompLaunchable_Warpod");
                if (warpodType != null)
                {
                    launchHellpodM = AccessTools.DeclaredMethod(warpodType, "LaunchHellpodTo");
                    launchWarpodM = AccessTools.DeclaredMethod(warpodType, "LaunchWarpodTo");
                    if (launchHellpodM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncLaunchHellpodTo));
                        h.Patch(launchHellpodM, prefix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PreLaunchHellpodTo)));
                        patched++;
                    }
                    if (launchWarpodM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncLaunchWarpodTo));
                        h.Patch(launchWarpodM, prefix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PreLaunchWarpodTo)));
                        patched++;
                    }
                }

                // 3c) Dialog_VacuumWarningLight
                vacLightDialogType = AccessTools.TypeByName("VanillaGravshipExpanded2.Dialog_VacuumWarningLight");
                vacLightCompType = AccessTools.TypeByName("VanillaGravshipExpanded2.CompVacuumWarningLight");
                if (vacLightDialogType != null && vacLightCompType != null)
                {
                    vacLevelProp = AccessTools.Property(vacLightCompType, "ConcerningVacuumLevel");
                    vacEvacProp = AccessTools.Property(vacLightCompType, "EvacuatePawns");
                    vacDlgCurValF = AccessTools.Field(vacLightDialogType, "curValue");
                    vacDlgEvacF = AccessTools.Field(vacLightDialogType, "evacuatePawns");
                    vacDlgEvacCfgF = AccessTools.Field(vacLightDialogType, "evacuatePawnsConfigurable");
                    var doWin = AccessTools.DeclaredMethod(vacLightDialogType, "DoWindowContents", new[] { typeof(Rect) });
                    if (doWin != null && vacLevelProp != null && vacEvacProp != null && vacDlgCurValF != null && vacDlgEvacF != null && vacDlgEvacCfgF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncVacWarningLights));
                        h.Patch(doWin,
                            prefix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PreVacLightDialog)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(FinalVacLightDialog)));
                        patched++;
                    }
                }

                // 3d) WorldComponent_GravshipCombat
                combatWcType = AccessTools.TypeByName("VanillaGravshipExpanded2.WorldComponent_GravshipCombat");
                if (combatWcType != null)
                {
                    combatWcInstProp = AccessTools.Property(combatWcType, "Instance");
                    combatWcInstField = AccessTools.Field(combatWcType, "Instance");
                    payTributeM = AccessTools.DeclaredMethod(combatWcType, "PayTribute", new[] { typeof(Map) });
                    spawnWarplatformM = AccessTools.DeclaredMethod(combatWcType, "SpawnActiveWarplatform");
                    engineLockedF = AccessTools.Field(combatWcType, "engineLockedRemotely");
                    tributeDemandTickF = AccessTools.Field(combatWcType, "tributeDemandTick");
                    salvagerDelayDaysF = AccessTools.Field(combatWcType, "salvagerDelayDays");
                    gravEngineTrackerType = AccessTools.TypeByName("VanillaGravshipExpanded.GravEngineTracker")
                        ?? AccessTools.TypeByName("VanillaGravshipExpanded2.GravEngineTracker");
                    getPlayerEngineM = gravEngineTrackerType == null ? null : AccessTools.Method(gravEngineTrackerType, "GetPlayerGravEngine");

                    if (payTributeM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncPayTribute));
                        h.Patch(payTributeM, prefix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PrePayTribute)));
                        patched++;
                    }
                    if (spawnWarplatformM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncSpawnActiveWarplatform));
                        h.Patch(spawnWarplatformM, prefix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PreSpawnActiveWarplatform)));
                        patched++;
                    }
                    var showTributeM = AccessTools.DeclaredMethod(combatWcType, "ShowTributeDemandDialog", new[] { typeof(bool) });
                    if (showTributeM != null && engineLockedF != null && tributeDemandTickF != null && salvagerDelayDaysF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncPostponeTribute));
                        h.Patch(showTributeM, postfix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PostShowTributeDialog)));
                        patched++;
                    }
                }

                // 3e) Designator_GenerateEmptyOrbit (explicit PlanetTile)
                genEmptyOrbitType = AccessTools.TypeByName("VanillaGravshipExpanded2.Designator_GenerateEmptyOrbit");
                internalDefOfType = AccessTools.TypeByName("VanillaGravshipExpanded2.InternalDefOf");
                if (genEmptyOrbitType != null && internalDefOfType != null)
                {
                    emptySpaceObjDefF = AccessTools.Field(internalDefOfType, "VGE_EmptySpaceObj");
                    emptySpaceMapGenF = AccessTools.Field(internalDefOfType, "VGE_EmptySpace");
                    var procInput = AccessTools.DeclaredMethod(genEmptyOrbitType, "ProcessInput", new[] { typeof(Event) });
                    if (procInput != null && emptySpaceObjDefF != null && emptySpaceMapGenF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Vge2), nameof(SyncGenerateEmptyOrbit)).SetDebugOnly();
                        h.Patch(procInput, prefix: new HarmonyMethod(typeof(AuditT2_Vge2), nameof(PreGenerateEmptyOrbit)) { priority = Priority.First + 2 });
                        patched++;
                    }
                }

                Track2UiLog.Ok("VGE Ch2", $"synced {patched} UI->Sim entrypoints");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VGE Ch2", "setup", e);
            }
        }

        private static bool PreEscapePodClaim(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncEscapePodClaim(__instance);
            return false;
        }

        private static void SyncEscapePodClaim(ThingComp comp)
        {
            if (comp != null && escapePodType.IsInstanceOfType(comp))
                epClaimM.Invoke(comp, null);
        }

        private static IEnumerable<Gizmo> PostEscapePodGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null)
                {
                    var comp = __instance;
                    if (cmdNoInheritType != null && cmdNoInheritType.IsInstanceOfType(toggle))
                    {
                        var orig = toggle.toggleAction;
                        toggle.toggleAction = () =>
                        {
                            if (!Track2UiLog.ShouldSyncDirect())
                            {
                                orig();
                                return;
                            }
                            var mapComp = epMapCompF?.GetValue(comp);
                            var map = comp?.parent?.Map;
                            if (mapComp == null || map == null) return;
                            bool active = (bool)mcEvacActiveProp.GetValue(mapComp);
                            if (active)
                            {
                                SyncEscapePodEvacuation(map, false, new List<Thing>());
                                return;
                            }
                            var winBefore = Find.WindowStack?.Windows?.Count ?? 0;
                            orig();
                            var windows = Find.WindowStack?.Windows;
                            if (windows != null && windows.Count > winBefore && windows[windows.Count - 1] is Dialog_MessageBox box && box.buttonAAction != null)
                            {
                                box.buttonAAction = () =>
                                {
                                    var selected = new List<Thing>();
                                    if (Find.Selector?.SelectedObjects != null)
                                    {
                                        foreach (var o in Find.Selector.SelectedObjects)
                                            if (o is ThingWithComps twc && Track2UiLog.FindCompByType(twc, escapePodType) != null)
                                                selected.Add(twc);
                                    }
                                    SyncEscapePodEvacuation(map, true, selected);
                                };
                            }
                        };
                    }
                    else
                    {
                        var orig = toggle.toggleAction;
                        toggle.toggleAction = () =>
                        {
                            if (!Track2UiLog.ShouldSyncDirect())
                            {
                                orig();
                                return;
                            }
                            bool cur = (bool)epAutoRebuildF.GetValue(comp);
                            SyncEscapePodAutoRebuild(comp, !cur);
                        };
                    }
                }
                yield return g;
            }
        }

        private static void SyncEscapePodAutoRebuild(ThingComp comp, bool value)
        {
            if (comp == null || !escapePodType.IsInstanceOfType(comp)) return;
            epAutoRebuildF.SetValue(comp, value);
            epClaimM?.Invoke(comp, null);
        }

        private static void SyncEscapePodEvacuation(Map map, bool active, List<Thing> selectedPods)
        {
            if (map == null || escapeMapCompType == null) return;
            var mapComp = map.GetComponent(escapeMapCompType);
            if (mapComp == null) return;
            mcEvacActiveProp.SetValue(mapComp, active);
            if (!active || selectedPods == null) return;
            for (int i = 0; i < selectedPods.Count; i++)
            {
                var comp = Track2UiLog.FindCompByType(selectedPods[i], escapePodType);
                if (comp == null) continue;
                epClaimM?.Invoke(comp, null);
                epActivateSustainerM?.Invoke(comp, null);
            }
        }

        private static List<Thing> ExtractWarpodParents(IList comps)
        {
            var list = new List<Thing>();
            if (comps == null) return list;
            for (int i = 0; i < comps.Count; i++)
                if (comps[i] is ThingComp tc && tc.parent != null)
                    list.Add(tc.parent);
            return list;
        }

        private static object RebuildWarpodList(List<Thing> things)
        {
            var listType = typeof(List<>).MakeGenericType(warpodType);
            var list = (IList)Activator.CreateInstance(listType);
            if (things == null) return list;
            for (int i = 0; i < things.Count; i++)
            {
                var comp = Track2UiLog.FindCompByType(things[i], warpodType);
                if (comp != null && !things[i].Destroyed && things[i].Spawned)
                    list.Add(comp);
            }
            return list;
        }

        private static bool PreLaunchHellpodTo(ThingComp __instance, MapParent mapParent, PawnsArrivalModeDef arrivalMode, IList selectedWarpodsToLaunch)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance?.parent == null || mapParent == null) return true;
            SyncLaunchHellpodTo(__instance.parent, mapParent, arrivalMode, ExtractWarpodParents(selectedWarpodsToLaunch));
            return false;
        }

        private static void SyncLaunchHellpodTo(Thing selfThing, WorldObject mapParentObj, PawnsArrivalModeDef arrivalMode, List<Thing> podThings)
        {
            var selfComp = Track2UiLog.FindCompByType(selfThing, warpodType);
            if (selfComp == null || mapParentObj is not MapParent mp || arrivalMode == null) return;
            var pods = RebuildWarpodList(podThings);
            if (((IList)pods).Count == 0) return;
            launchHellpodM.Invoke(selfComp, new object[] { mp, arrivalMode, pods });
        }

        private static bool PreLaunchWarpodTo(ThingComp __instance, MapParent destination, PlanetTile destTile, IntVec3 destCell, IList selectedWarpodsToLaunch)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance?.parent == null || destination == null) return true;
            SyncLaunchWarpodTo(__instance.parent, destination, destTile, destCell, ExtractWarpodParents(selectedWarpodsToLaunch));
            return false;
        }

        private static void SyncLaunchWarpodTo(Thing selfThing, WorldObject destObj, PlanetTile destTile, IntVec3 destCell, List<Thing> podThings)
        {
            var selfComp = Track2UiLog.FindCompByType(selfThing, warpodType);
            if (selfComp == null || destObj is not MapParent mp) return;
            var pods = RebuildWarpodList(podThings);
            if (((IList)pods).Count == 0) return;
            launchWarpodM.Invoke(selfComp, new object[] { mp, destTile, destCell, pods });
        }

        private static void PreVacLightDialog(out VacLightSnap __state)
        {
            __state = null;
            if (!Track2UiLog.ShouldSyncDirect() || Find.Selector?.SelectedObjects == null) return;
            var snap = new VacLightSnap();
            foreach (var obj in Find.Selector.SelectedObjects)
            {
                if (obj is ThingWithComps twc)
                {
                    var comp = Track2UiLog.FindCompByType(twc, vacLightCompType);
                    if (comp != null)
                        snap.entries.Add((twc, comp, (float)vacLevelProp.GetValue(comp), (bool)vacEvacProp.GetValue(comp)));
                }
            }
            if (snap.entries.Count > 0)
                __state = snap;
        }

        private static void FinalVacLightDialog(object __instance, VacLightSnap __state)
        {
            if (__state == null) return;
            bool changed = false;
            var things = new List<Thing>();
            for (int i = 0; i < __state.entries.Count; i++)
            {
                var e = __state.entries[i];
                float curL = (float)vacLevelProp.GetValue(e.comp);
                bool curE = (bool)vacEvacProp.GetValue(e.comp);
                if (!Mathf.Approximately(curL, e.level) || curE != e.evac)
                {
                    changed = true;
                    vacLevelProp.SetValue(e.comp, e.level);
                    vacEvacProp.SetValue(e.comp, e.evac);
                }
                things.Add(e.thing);
            }
            if (changed)
            {
                float newVal = (float)vacDlgCurValF.GetValue(__instance);
                bool setEvac = (bool)vacDlgEvacCfgF.GetValue(__instance);
                bool newEvac = (bool)vacDlgEvacF.GetValue(__instance);
                SyncVacWarningLights(things, newVal, setEvac, newEvac);
            }
        }

        private static void SyncVacWarningLights(List<Thing> things, float level, bool setEvac, bool evac)
        {
            if (things == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                var comp = Track2UiLog.FindCompByType(things[i], vacLightCompType);
                if (comp == null) continue;
                vacLevelProp.SetValue(comp, level);
                if (setEvac)
                    vacEvacProp.SetValue(comp, evac);
            }
        }

        // B28: Close ONLY the tracked VGE2 tribute dialog (never unrelated Dialog_NodeTree windows).
        private static void CloseTributeDialogs()
        {
            var dlgRef = trackedTributeDialog;
            trackedTributeDialog = null;
            if (dlgRef != null && dlgRef.TryGetTarget(out var dlg) && dlg != null)
            {
                var windows = Find.WindowStack?.Windows;
                if (windows != null && windows.Contains(dlg))
                    dlg.Close(false);
            }
        }

        private static bool PrePayTribute(Map map)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            if (map != null) SyncPayTribute(map);
            return false;
        }

        private static void SyncPayTribute(Map map)
        {
            var wc = GetCombatWcInstance();
            if (wc == null || map == null) return;
            CloseTributeDialogs();
            payTributeM.Invoke(wc, new object[] { map });
        }

        private static bool PreSpawnActiveWarplatform()
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            SyncSpawnActiveWarplatform();
            return false;
        }

        private static void SyncSpawnActiveWarplatform()
        {
            var wc = GetCombatWcInstance();
            if (wc == null) return;
            CloseTributeDialogs();
            spawnWarplatformM.Invoke(wc, null);
        }

        private static void PostShowTributeDialog(bool postponed)
        {
            if (!MP.IsInMultiplayer) return;
            var windows = Find.WindowStack?.Windows;
            if (windows == null || windows.Count == 0) return;
            if (windows[windows.Count - 1] is not Dialog_NodeTree dlg) return;
            trackedTributeDialog = new System.WeakReference<Dialog_NodeTree>(dlg);
            if (postponed) return;
            var curNode = AccessTools.Field(typeof(Dialog_NodeTree), "curNode")?.GetValue(dlg) as DiaNode;
            if (curNode?.options == null || curNode.options.Count < 3) return;
            // Option 0 = Pay (already calls PayTribute -> synced), Option 1 = Postpone, Option 2 = Refuse (calls SpawnActiveWarplatform -> synced)
            var postponeOpt = curNode.options[1];
            if (postponeOpt?.action != null)
            {
                postponeOpt.action = () =>
                {
                    SyncPostponeTribute();
                };
            }
        }

        private static void SyncPostponeTribute()
        {
            var wc = GetCombatWcInstance();
            if (wc == null) return;
            CloseTributeDialogs();
            int delayDays = (int)salvagerDelayDaysF.GetValue(wc);
            int delayTicks = delayDays * 60000;
            int now = Find.TickManager.TicksGame;
            engineLockedF.SetValue(wc, true);
            if (getPlayerEngineM?.Invoke(null, null) is Building_GravEngine engine && engine.cooldownCompleteTick < now)
                engine.cooldownCompleteTick = now + delayTicks;
            tributeDemandTickF.SetValue(wc, now + delayTicks);
        }

        private static bool PreGenerateEmptyOrbit()
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            var curMap = Find.CurrentMap;
            if (curMap == null) return false;
            var tile = curMap.Tile;
            var orbit = Find.WorldGrid.Orbit;
            var orbitTile = tile.LayerDef != PlanetLayerDefOf.Orbit ? orbit.GetClosestTile_NewTemp(tile, false) : tile;
            SyncGenerateEmptyOrbit(orbitTile);
            return false;
        }

        // B27: Capture issuing Faction.OfPlayer BEFORE QueueLongEvent; set owner and push/pop around GenerateMap in try/finally.
        private static void SyncGenerateEmptyOrbit(PlanetTile orbitTile)
        {
            var objDef = emptySpaceObjDefF?.GetValue(null) as WorldObjectDef;
            var mapGen = emptySpaceMapGenF?.GetValue(null) as MapGeneratorDef;
            if (objDef == null || mapGen == null) return;
            var owner = Faction.OfPlayer;
            LongEventHandler.QueueLongEvent(() =>
            {
                var mp = WorldObjectMaker.MakeWorldObject(objDef) as MapParent;
                if (mp == null) return;
                mp.Tile = orbitTile;
                mp.SetFaction(owner);
                Find.WorldObjects.Add(mp);
                if (owner != null) FullCust3.Push(null, owner);
                try
                {
                    MapGenerator.GenerateMap(new IntVec3(250, 1, 250), mp, mapGen, null, null, false, false);
                }
                finally
                {
                    if (owner != null) FullCust3.Pop(null);
                }
            }, "GeneratingMap", true, null, true, false, null);
        }
    }

    // =========================================================================
    // 4. Imperial Knights of the Rim (toxicbuckle565.imperialknightsoftherim)
    // Fixes: Hangar (OrderRefit, assembly order, CancelOrder, pilotStaysAboard,
    // DockKnight, OrderDock, Release, KnightPaint.Apply), Dialog_KnightDrop
    // (Board, OrbitalDropUtil.ChoseTile), OrbitMove, and all 7 Knight combat
    // gizmos (GroundAttack, ProtectHome, IonShield, Meltdown, RocketToggle,
    // Seek, WeaponModeUtil.Swap).
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    public class AuditT2_ImperialKnights
    {
        private static Type hangarType, orderType, winCfgType, classDefType, paintType, paintChoiceType;
        private static Type moduleDefType, stickerType;
        private static Type dropDlgType, orbitalDropType, orbitMoveType, compHeadType;
        private static Type groundAttackType, meltdownMcType, rocketPatchType, seekGcType, seekMcType, weaponModeType, dockProviderType;

        private static MethodInfo cancelOrderM, dockKnightM, orderDockM, releaseM, orderRefitM, paintApplyM, knightCellM, setEndRotM;
        private static int orderRefitParamCount;
        private static MethodInfo pilotSeatM, boardM, choseTileM, launchGroupM;
        private static MethodInfo groundSetM, startOverloadM, cancelOverloadM, startClimbM, rocketToggleM, seekSetM, seekToggledM, weaponSwapM;
        private static PropertyInfo hangarGeoProp, geoRot8Prop, vehicleDefProp, vehiclePatherProp;

        private static FieldInfo pilotStaysAboardF, hangarOrderF, winCfgHangarF;
        private static FieldInfo ordClsF, ordSkinF, ordHeadIdxF, ordLsF, ordVsF, ordTurretKeysF, ordPaintF, ordPaint1F, ordPaint2F, ordPaint3F, ordModulesF;
        private static FieldInfo pcOneF, pcTwoF, pcThreeF, pcStickersF;

        public sealed class KnightOrderExposableBox : IExposable
        {
            public IExposable order;
            public void ExposeData()
            {
                Scribe_Deep.Look(ref order, "order");
            }
        }

        public sealed class KnightStickerListBox : IExposable
        {
            public List<IExposable> stickers = new List<IExposable>();
            public void ExposeData()
            {
                Scribe_Collections.Look(ref stickers, "stickers", LookMode.Deep);
                if (Scribe.mode == LoadSaveMode.PostLoadInit && stickers == null)
                    stickers = new List<IExposable>();
            }
        }
        private static FieldInfo dropGroupF, omPendingConsoleF, omPendingSurfaceF, omPendingConfirmedF;
        private static FieldInfo protectHomeF, ionModeF;

        public AuditT2_ImperialKnights(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                hangarType = AccessTools.TypeByName("LIK.Building_KnightHangar");
                orderType = AccessTools.TypeByName("LIK.HangarOrder");
                winCfgType = AccessTools.TypeByName("LIK.Window_ConfigureKnight");
                classDefType = AccessTools.TypeByName("LIK.KnightClassDef");
                moduleDefType = AccessTools.TypeByName("LIK.KnightModuleDef");
                stickerType = AccessTools.TypeByName("LIK.KnightSticker");
                paintType = AccessTools.TypeByName("LIK.KnightPaint");
                paintChoiceType = AccessTools.TypeByName("LIK.PaintChoice");
                dropDlgType = AccessTools.TypeByName("LIK.Dialog_KnightDrop");
                orbitalDropType = AccessTools.TypeByName("LIK.OrbitalDropUtil");
                orbitMoveType = AccessTools.TypeByName("LIK.OrbitMove");
                compHeadType = AccessTools.TypeByName("LIK.CompKnightHead");
                groundAttackType = AccessTools.TypeByName("LIK.GroundAttack");
                meltdownMcType = AccessTools.TypeByName("LIK.MapComponent_Meltdown");
                rocketPatchType = AccessTools.TypeByName("LIK.Patch_RocketToggleGizmo");
                seekGcType = AccessTools.TypeByName("LIK.GameComponent_Seek");
                seekMcType = AccessTools.TypeByName("LIK.MapComponent_KnightSeek");
                weaponModeType = AccessTools.TypeByName("LIK.WeaponModeUtil");
                dockProviderType = AccessTools.TypeByName("LIK.FloatMenuOptionProvider_DockKnight");

                // 4a) Building_KnightHangar
                if (hangarType != null)
                {
                    cancelOrderM = AccessTools.DeclaredMethod(hangarType, "CancelOrder");
                    dockKnightM = AccessTools.DeclaredMethod(hangarType, "DockKnight");
                    orderDockM = AccessTools.DeclaredMethod(hangarType, "OrderDock");
                    releaseM = AccessTools.DeclaredMethod(hangarType, "Release");
                    orderRefitM = AccessTools.DeclaredMethod(hangarType, "OrderRefit");
                    pilotStaysAboardF = AccessTools.Field(hangarType, "pilotStaysAboard");
                    hangarOrderF = AccessTools.Field(hangarType, "order");

                    if (cancelOrderM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncCancelOrder)).CancelIfAnyArgNull();
                        h.Patch(cancelOrderM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreCancelOrder)));
                        patched++;
                    }
                    if (dockKnightM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncDockKnight)).CancelIfAnyArgNull();
                        h.Patch(dockKnightM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreDockKnight)));
                        patched++;
                    }
                    if (orderDockM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncOrderDock)).CancelIfAnyArgNull();
                        h.Patch(orderDockM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreOrderDock)));
                        patched++;
                    }
                    if (releaseM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncRelease)).CancelIfAnyArgNull();
                        h.Patch(releaseM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreRelease)));
                        patched++;
                    }
                    if (orderRefitM != null && classDefType != null)
                    {
                        orderRefitParamCount = orderRefitM.GetParameters().Length;
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncOrderRefit));
                        h.Patch(orderRefitM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreOrderRefit)));
                        patched++;
                    }
                    var dropGizmosM = AccessTools.DeclaredMethod(hangarType, "DropGizmos");
                    if (dropGizmosM != null && pilotStaysAboardF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncPilotStaysAboard)).CancelIfAnyArgNull();
                        h.Patch(dropGizmosM, postfix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PostDropGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                // 4b) Window_ConfigureKnight (assembly order assignment)
                if (winCfgType != null && orderType != null && hangarOrderF != null)
                {
                    winCfgHangarF = AccessTools.Field(winCfgType, "hangar");
                    ordClsF = AccessTools.Field(orderType, "cls");
                    ordSkinF = AccessTools.Field(orderType, "skin");
                    ordHeadIdxF = AccessTools.Field(orderType, "headIndex");
                    ordLsF = AccessTools.Field(orderType, "lifeSupport");
                    ordVsF = AccessTools.Field(orderType, "voidShield");
                    ordTurretKeysF = AccessTools.Field(orderType, "turretKeys");
                    ordPaintF = AccessTools.Field(orderType, "paint");
                    ordPaint1F = AccessTools.Field(orderType, "paintOne");
                    ordPaint2F = AccessTools.Field(orderType, "paintTwo");
                    ordPaint3F = AccessTools.Field(orderType, "paintThree");
                    ordModulesF = AccessTools.Field(orderType, "modules");
                    var doWin = AccessTools.DeclaredMethod(winCfgType, "DoWindowContents", new[] { typeof(Rect) });
                    if (doWin != null && winCfgHangarF != null && ordClsF != null && ordTurretKeysF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncSetAssemblyOrder));
                        MP.RegisterSyncMethod(AccessTools.Method(typeof(AuditT2_ImperialKnights), nameof(SyncSetAssemblyOrderExposable))).ExposeParameter(1);
                        h.Patch(doWin,
                            prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreCfgWindow)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(FinalCfgWindow)));
                        patched++;
                    }
                }

                // 4c) KnightPaint.Apply
                if (paintType != null && paintChoiceType != null)
                {
                    paintApplyM = AccessTools.DeclaredMethod(paintType, "Apply");
                    pcOneF = AccessTools.Field(paintChoiceType, "one");
                    pcTwoF = AccessTools.Field(paintChoiceType, "two");
                    pcThreeF = AccessTools.Field(paintChoiceType, "three");
                    pcStickersF = AccessTools.Field(paintChoiceType, "stickers");
                    if (paintApplyM != null && pcOneF != null && pcTwoF != null && pcThreeF != null)
                    {
                        MP.RegisterSyncMethod(AccessTools.Method(typeof(AuditT2_ImperialKnights), nameof(SyncApplyPaint))).ExposeParameter(10);
                        h.Patch(paintApplyM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreApplyPaint)));
                        patched++;
                    }
                }

                // 4d) Dialog_KnightDrop.Board & OrbitalDropUtil.ChoseTile
                if (dropDlgType != null)
                {
                    pilotSeatM = AccessTools.DeclaredMethod(dropDlgType, "PilotSeat");
                    boardM = AccessTools.DeclaredMethod(dropDlgType, "Board");
                    if (pilotSeatM != null && boardM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncKnightDropBoard)).CancelIfAnyArgNull();
                        h.Patch(boardM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreKnightDropBoard)));
                        patched++;
                    }
                }
                if (orbitalDropType != null)
                {
                    choseTileM = AccessTools.DeclaredMethod(orbitalDropType, "ChoseTile");
                    launchGroupM = AccessTools.DeclaredMethod(orbitalDropType, "LaunchGroup");
                    dropGroupF = AccessTools.Field(orbitalDropType, "group");
                    if (choseTileM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncOrbitalDropChoseTile));
                        h.Patch(choseTileM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreOrbitalDropChoseTile)));
                        patched++;
                    }
                    if (launchGroupM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncOrbitalDropLaunchGroup));
                        h.Patch(launchGroupM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreOrbitalDropLaunchGroup)));
                        patched++;
                    }
                }

                // 4e) OrbitMove pending state
                if (orbitMoveType != null)
                {
                    omPendingConsoleF = AccessTools.Field(orbitMoveType, "pendingConsole");
                    omPendingSurfaceF = AccessTools.Field(orbitMoveType, "pendingSurface");
                    omPendingConfirmedF = AccessTools.Field(orbitMoveType, "pendingConfirmed");
                    var omChoseM = AccessTools.DeclaredMethod(orbitMoveType, "Chose");
                    if (omChoseM != null && omPendingConsoleF != null && omPendingSurfaceF != null && omPendingConfirmedF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncOrbitMovePending));
                        h.Patch(omChoseM, postfix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PostOrbitMoveChose)));
                        patched++;
                    }
                }

                // 4f) 7 Knight combat/behavior gizmos
                if (groundAttackType != null)
                {
                    groundSetM = AccessTools.DeclaredMethod(groundAttackType, "Set");
                    if (groundSetM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncGroundAttack)).CancelIfAnyArgNull();
                        h.Patch(groundSetM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreGroundAttack)));
                        patched++;
                    }
                }
                if (compHeadType != null)
                {
                    protectHomeF = AccessTools.Field(compHeadType, "protectHome");
                    ionModeF = AccessTools.Field(compHeadType, "ionMode");
                    var homePatch = AccessTools.TypeByName("LIK.Patch_HomeProtectionGizmo");
                    var homePost = homePatch == null ? null : AccessTools.DeclaredMethod(homePatch, "Postfix");
                    if (homePost != null && protectHomeF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncProtectHome)).CancelIfAnyArgNull();
                        h.Patch(homePost, postfix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PostProtectHomeGizmo)));
                        patched++;
                    }
                    var ionPatch = AccessTools.TypeByName("LIK.Patch_IonShieldTorsoGizmo");
                    var ionPost = ionPatch == null ? null : AccessTools.DeclaredMethod(ionPatch, "Postfix");
                    if (ionPost != null && ionModeF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncIonMode)).CancelIfAnyArgNull();
                        h.Patch(ionPost, postfix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PostIonShieldGizmo)));
                        patched++;
                    }
                }
                if (meltdownMcType != null)
                {
                    startOverloadM = AccessTools.DeclaredMethod(meltdownMcType, "StartOverload");
                    cancelOverloadM = AccessTools.DeclaredMethod(meltdownMcType, "CancelOverload");
                    startClimbM = AccessTools.DeclaredMethod(meltdownMcType, "StartClimb");
                    if (startOverloadM != null && cancelOverloadM != null && startClimbM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncMeltdown)).CancelIfAnyArgNull();
                        h.Patch(startOverloadM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreStartOverload)));
                        h.Patch(cancelOverloadM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreCancelOverload)));
                        h.Patch(startClimbM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreStartClimb)));
                        patched++;
                    }
                }
                if (rocketPatchType != null)
                {
                    rocketToggleM = AccessTools.DeclaredMethod(rocketPatchType, "Toggle");
                    if (rocketToggleM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncRocketToggle)).CancelIfAnyArgNull();
                        h.Patch(rocketToggleM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreRocketToggle)));
                        patched++;
                    }
                }
                if (seekGcType != null)
                {
                    seekSetM = AccessTools.DeclaredMethod(seekGcType, "Set");
                    if (seekSetM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncKnightSeek)).CancelIfAnyArgNull();
                        h.Patch(seekSetM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreKnightSeek)));
                        patched++;
                    }
                }
                // Vlad List 2 Row 65: sync MapComponent_KnightSeek.Toggled (clears paths / ends jobs)
                if (seekMcType != null)
                {
                    seekToggledM = AccessTools.DeclaredMethod(seekMcType, "Toggled");
                    if (seekToggledM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncKnightSeekToggled)).CancelIfAnyArgNull();
                        h.Patch(seekToggledM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreKnightSeekToggled)));
                        patched++;
                    }
                }
                // Vlad List 2 Row 102: FloatMenuOptionProvider_DockKnight checks TryTakeOrderedJob return value (false in MP UI)
                // so SetEndRotation and OrderDock were never reached. Route the float menu option through one synced call.
                if (dockProviderType != null && hangarType != null && orderDockM != null)
                {
                    knightCellM = AccessTools.DeclaredMethod(hangarType, "KnightCell");
                    hangarGeoProp = AccessTools.Property(hangarType, "Geo");
                    geoRot8Prop = hangarGeoProp == null ? null : AccessTools.Property(hangarGeoProp.PropertyType, "Rot8");
                    var vpType = AccessTools.TypeByName("Vehicles.VehiclePawn");
                    vehicleDefProp = vpType == null ? null : AccessTools.Property(vpType, "VehicleDef");
                    var vpPatherF = vpType == null ? null : AccessTools.Field(vpType, "vehiclePather");
                    vehiclePatherProp = vpType == null ? null : AccessTools.Property(vpType, "vehiclePather");
                    var patherT = vpPatherF?.FieldType ?? vehiclePatherProp?.PropertyType ?? AccessTools.TypeByName("Vehicles.VehiclePathFollower");
                    setEndRotM = patherT == null ? null : AccessTools.DeclaredMethod(patherT, "SetEndRotation");
                    var mDockOpt = AccessTools.DeclaredMethod(dockProviderType, "GetSingleOptionFor");
                    if (mDockOpt != null && knightCellM != null && hangarGeoProp != null && geoRot8Prop != null && vehicleDefProp != null && setEndRotM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncFloatMenuDockKnight))
                            .SetContext(SyncContext.QueueOrder_Down)
                            .CancelIfAnyArgNull();
                        h.Patch(mDockOpt, postfix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PostDockKnightOption)));
                        patched++;
                    }
                }
                if (weaponModeType != null)
                {
                    weaponSwapM = AccessTools.DeclaredMethod(weaponModeType, "Swap");
                    if (weaponSwapM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ImperialKnights), nameof(SyncWeaponSwap));
                        h.Patch(weaponSwapM, prefix: new HarmonyMethod(typeof(AuditT2_ImperialKnights), nameof(PreWeaponSwap)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Imperial Knights", $"synced {patched} hangar/drop/orbit/combat hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Imperial Knights", "setup", e);
            }
        }

        private static bool PreCancelOrder(Thing __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncCancelOrder(__instance);
            return false;
        }
        private static void SyncCancelOrder(Thing hangar)
        {
            if (hangar != null && hangarType.IsInstanceOfType(hangar)) cancelOrderM.Invoke(hangar, null);
        }

        private static bool PreDockKnight(Thing __instance, Pawn v)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || v == null) return true;
            SyncDockKnight(__instance, v);
            return false;
        }
        private static void SyncDockKnight(Thing hangar, Pawn knight)
        {
            if (hangar != null && knight != null && hangarType.IsInstanceOfType(hangar))
                dockKnightM.Invoke(hangar, new object[] { knight });
        }

        private static bool PreOrderDock(Thing __instance, Pawn v)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || v == null) return true;
            SyncOrderDock(__instance, v);
            return false;
        }
        private static void SyncOrderDock(Thing hangar, Pawn knight)
        {
            if (hangar != null && knight != null && hangarType.IsInstanceOfType(hangar))
                orderDockM.Invoke(hangar, new object[] { knight });
        }

        private static bool PreRelease(Thing __instance, bool forced)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncRelease(__instance, forced);
            return false;
        }
        private static void SyncRelease(Thing hangar, bool forced)
        {
            if (hangar != null && hangarType.IsInstanceOfType(hangar))
                releaseM.Invoke(hangar, new object[] { forced });
        }

        private static bool PreOrderRefit(Thing __instance, object[] __args, ref bool __result)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || __args == null || __args.Length < 6) return true;
            var v = __args[0] as Pawn;
            var cls = __args[1] as Def;
            if (v == null || cls == null) return true;
            var keys = __args[2] as IList<string>;
            int headIdx = (int)__args[3];
            bool ls = (bool)__args[4];
            bool vs = (bool)__args[5];

            bool hasMods = false;
            var modNames = new List<string>();
            if (__args.Length >= 7 && __args[6] is IList modsList)
            {
                hasMods = true;
                for (int i = 0; i < modsList.Count; i++)
                    if (modsList[i] is Def d && !string.IsNullOrEmpty(d.defName))
                        modNames.Add(d.defName);
            }

            SyncOrderRefit(__instance, v, cls.defName, keys != null ? new List<string>(keys) : new List<string>(), headIdx, ls, vs, hasMods, modNames);
            __result = true;
            return false;
        }
        private static void SyncOrderRefit(Thing hangar, Pawn knight, string clsDefName, List<string> keys, int headIdx, bool ls, bool vs, bool hasMods, List<string> modDefNames)
        {
            if (hangar == null || knight == null || !hangarType.IsInstanceOfType(hangar)) return;
            var cls = GenDefDatabase.GetDefSilentFail(classDefType, clsDefName, false);
            if (cls == null) return;
            if (orderRefitParamCount >= 7)
            {
                object modsArg = null;
                if (hasMods && moduleDefType != null)
                {
                    var typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(moduleDefType));
                    if (modDefNames != null)
                    {
                        for (int i = 0; i < modDefNames.Count; i++)
                        {
                            var md = GenDefDatabase.GetDefSilentFail(moduleDefType, modDefNames[i], false);
                            if (md != null) typedList.Add(md);
                        }
                    }
                    modsArg = typedList;
                }
                orderRefitM.Invoke(hangar, new object[] { knight, cls, keys ?? new List<string>(), headIdx, ls, vs, modsArg });
            }
            else
            {
                orderRefitM.Invoke(hangar, new object[] { knight, cls, keys ?? new List<string>(), headIdx, ls, vs });
            }
        }

        private static IEnumerable<Gizmo> PostDropGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null)
                {
                    var hangar = __instance;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        bool cur = (bool)pilotStaysAboardF.GetValue(hangar);
                        SyncPilotStaysAboard(hangar, !cur);
                    };
                }
                yield return g;
            }
        }
        private static void SyncPilotStaysAboard(Thing hangar, bool val)
        {
            if (hangar != null && hangarType.IsInstanceOfType(hangar))
                pilotStaysAboardF.SetValue(hangar, val);
        }

        private static void PreCfgWindow(object __instance, out (Thing hangar, object beforeOrder) __state)
        {
            __state = (null, null);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            var hangar = winCfgHangarF.GetValue(__instance) as Thing;
            if (hangar != null)
                __state = (hangar, hangarOrderF.GetValue(hangar));
        }

        private static void FinalCfgWindow((Thing hangar, object beforeOrder) __state)
        {
            if (__state.hangar == null) return;
            var after = hangarOrderF.GetValue(__state.hangar);
            if (after == null || ReferenceEquals(after, __state.beforeOrder)) return;
            hangarOrderF.SetValue(__state.hangar, __state.beforeOrder);
            if (ordModulesF != null && after is IExposable expOrder)
            {
                SyncSetAssemblyOrderExposable(__state.hangar, new KnightOrderExposableBox { order = expOrder });
                return;
            }
            var cls = ordClsF.GetValue(after) as Def;
            if (cls == null) return;
            var skin = ordSkinF?.GetValue(after) as Def;
            int headIdx = ordHeadIdxF != null ? (int)ordHeadIdxF.GetValue(after) : 0;
            bool ls = ordLsF != null && (bool)ordLsF.GetValue(after);
            bool vs = ordVsF != null && (bool)ordVsF.GetValue(after);
            var keys = ordTurretKeysF.GetValue(after) as List<string> ?? new List<string>();
            bool paint = ordPaintF != null && (bool)ordPaintF.GetValue(after);
            Color c1 = ordPaint1F != null ? (Color)ordPaint1F.GetValue(after) : Color.white;
            Color c2 = ordPaint2F != null ? (Color)ordPaint2F.GetValue(after) : Color.white;
            Color c3 = ordPaint3F != null ? (Color)ordPaint3F.GetValue(after) : Color.white;
            SyncSetAssemblyOrder(__state.hangar, cls.defName, skin?.defName ?? "", headIdx, ls, vs, new List<string>(keys), paint,
                c1.r, c1.g, c1.b, c2.r, c2.g, c2.b, c3.r, c3.g, c3.b);
        }

        private static void SyncSetAssemblyOrderExposable(Thing hangar, KnightOrderExposableBox box)
        {
            if (hangar == null || !hangarType.IsInstanceOfType(hangar) || box?.order == null || !orderType.IsInstanceOfType(box.order))
                return;
            hangarOrderF.SetValue(hangar, box.order);
        }

        private static void SyncSetAssemblyOrder(Thing hangar, string clsDefName, string skinDefName, int headIdx, bool ls, bool vs,
            List<string> turretKeys, bool paint, float r1, float g1, float b1, float r2, float g2, float b2, float r3, float g3, float b3)
        {
            if (hangar == null || !hangarType.IsInstanceOfType(hangar)) return;
            var cls = GenDefDatabase.GetDefSilentFail(classDefType, clsDefName, false);
            if (cls == null) return;
            var order = Activator.CreateInstance(orderType);
            ordClsF.SetValue(order, cls);
            if (ordSkinF != null && !string.IsNullOrEmpty(skinDefName))
                ordSkinF.SetValue(order, GenDefDatabase.GetDefSilentFail(ordSkinF.FieldType, skinDefName, false));
            ordHeadIdxF?.SetValue(order, headIdx);
            ordLsF?.SetValue(order, ls);
            ordVsF?.SetValue(order, vs);
            if (ordTurretKeysF.GetValue(order) is List<string> list && turretKeys != null)
            {
                list.Clear();
                list.AddRange(turretKeys);
            }
            ordPaintF?.SetValue(order, paint);
            ordPaint1F?.SetValue(order, new Color(r1, g1, b1));
            ordPaint2F?.SetValue(order, new Color(r2, g2, b2));
            ordPaint3F?.SetValue(order, new Color(r3, g3, b3));
            hangarOrderF.SetValue(hangar, order);
        }

        private static bool PreApplyPaint(Pawn v, object p)
        {
            if (!Track2UiLog.ShouldSyncUi() || v == null || p == null) return true;
            var c1 = (Color)pcOneF.GetValue(p);
            var c2 = (Color)pcTwoF.GetValue(p);
            var c3 = (Color)pcThreeF.GetValue(p);
            var box = new KnightStickerListBox();
            if (pcStickersF?.GetValue(p) is IList stList)
            {
                for (int i = 0; i < stList.Count; i++)
                    if (stList[i] is IExposable exp)
                        box.stickers.Add(exp);
            }
            SyncApplyPaint(v, c1.r, c1.g, c1.b, c2.r, c2.g, c2.b, c3.r, c3.g, c3.b, box);
            return false;
        }
        private static void SyncApplyPaint(Pawn knight, float r1, float g1, float b1, float r2, float g2, float b2, float r3, float g3, float b3, KnightStickerListBox stickerBox)
        {
            if (knight == null || knight.Destroyed) return;
            var choice = Activator.CreateInstance(paintChoiceType);
            pcOneF.SetValue(choice, new Color(r1, g1, b1));
            pcTwoF.SetValue(choice, new Color(r2, g2, b2));
            pcThreeF.SetValue(choice, new Color(r3, g3, b3));
            if (pcStickersF != null && stickerType != null)
            {
                var typedStickers = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(stickerType));
                if (stickerBox?.stickers != null)
                {
                    for (int i = 0; i < stickerBox.stickers.Count; i++)
                        if (stickerType.IsInstanceOfType(stickerBox.stickers[i]))
                            typedStickers.Add(stickerBox.stickers[i]);
                }
                pcStickersF.SetValue(choice, typedStickers);
            }
            paintApplyM.Invoke(null, new object[] { knight, choice });
        }

        private static bool PreKnightDropBoard(Pawn v, Pawn p)
        {
            if (!Track2UiLog.ShouldSyncDirect() || v == null || p == null) return true;
            SyncKnightDropBoard(v, p);
            return false;
        }
        private static void SyncKnightDropBoard(Pawn knight, Pawn pilot)
        {
            if (knight == null || pilot == null || pilot.Destroyed) return;
            var seat = pilotSeatM.Invoke(null, new object[] { knight });
            if (seat != null)
                boardM.Invoke(null, new object[] { knight, seat, pilot });
        }

        private static bool PreOrbitalDropChoseTile(Thing hangar, GlobalTargetInfo t, ref bool __result)
        {
            if (!Track2UiLog.ShouldSyncDirect() || hangar == null || !t.IsValid) return true;
            var groupThings = new List<Thing>();
            if (dropGroupF?.GetValue(null) is IList grp)
                for (int i = 0; i < grp.Count; i++)
                    if (grp[i] is Thing th) groupThings.Add(th);
            SyncOrbitalDropChoseTile(hangar, t.Tile, groupThings);
            __result = true;
            return false;
        }
        private static void SyncOrbitalDropChoseTile(Thing hangar, PlanetTile tile, List<Thing> groupThings)
        {
            if (hangar == null || !hangarType.IsInstanceOfType(hangar)) return;
            if (dropGroupF != null && groupThings != null)
            {
                var listType = typeof(List<>).MakeGenericType(hangarType);
                var list = (IList)Activator.CreateInstance(listType);
                for (int i = 0; i < groupThings.Count; i++)
                    if (hangarType.IsInstanceOfType(groupThings[i])) list.Add(groupThings[i]);
                dropGroupF.SetValue(null, list);
            }
            choseTileM.Invoke(null, new object[] { hangar, new GlobalTargetInfo(tile) });
        }

        private static bool PreOrbitalDropLaunchGroup(IList hangars, Map map, List<IntVec3> spots, ref bool __result)
        {
            if (!Track2UiLog.ShouldSyncDirect() || hangars == null || map == null || spots == null) return true;
            var hThings = new List<Thing>();
            for (int i = 0; i < hangars.Count; i++)
                if (hangars[i] is Thing th) hThings.Add(th);
            SyncOrbitalDropLaunchGroup(hThings, map, new List<IntVec3>(spots));
            __result = true;
            return false;
        }
        private static void SyncOrbitalDropLaunchGroup(List<Thing> hangarThings, Map map, List<IntVec3> spots)
        {
            if (hangarThings == null || map == null || spots == null || hangarType == null) return;
            var listType = typeof(List<>).MakeGenericType(hangarType);
            var list = (IList)Activator.CreateInstance(listType);
            for (int i = 0; i < hangarThings.Count; i++)
                if (hangarType.IsInstanceOfType(hangarThings[i])) list.Add(hangarThings[i]);
            if (list.Count > 0)
                launchGroupM.Invoke(null, new object[] { list, map, spots });
        }

        private static void PostOrbitMoveChose(bool __result)
        {
            if (!Track2UiLog.ShouldSyncDirect() || !__result) return;
            var console = omPendingConsoleF.GetValue(null) as ThingComp;
            var tile = (PlanetTile)omPendingSurfaceF.GetValue(null);
            if (console?.parent != null && tile.Valid)
                SyncOrbitMovePending(console.parent, tile, true);
        }
        private static void SyncOrbitMovePending(Thing consoleParent, PlanetTile surfaceTile, bool confirmed)
        {
            var console = consoleParent is ThingWithComps twc ? twc.GetComp<CompPilotConsole>() : null;
            if (console == null) return;
            omPendingConsoleF.SetValue(null, console);
            omPendingSurfaceF.SetValue(null, surfaceTile);
            omPendingConfirmedF.SetValue(null, confirmed);
        }

        private static bool PreGroundAttack(Pawn v, bool on)
        {
            if (!Track2UiLog.ShouldSyncUi() || v == null) return true;
            SyncGroundAttack(v, on);
            return false;
        }
        private static void SyncGroundAttack(Pawn knight, bool allow)
        {
            if (knight != null && !knight.Destroyed)
                groundSetM.Invoke(null, new object[] { knight, allow });
        }

        private static void PostProtectHomeGizmo(Pawn __0, ref IEnumerable<Gizmo> __1)
        {
            if (!MP.IsInMultiplayer || __0 == null || __1 == null) return;
            var comp = Track2UiLog.FindCompByType(__0, compHeadType);
            if (comp == null) return;
            __1 = WrapProtectHome(__1, comp);
        }
        private static IEnumerable<Gizmo> WrapProtectHome(IEnumerable<Gizmo> source, ThingComp comp)
        {
            foreach (var g in source)
            {
                if (g is Command_Toggle toggle && toggle.defaultLabel == "Protect home" && toggle.toggleAction != null)
                {
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncProtectHome(comp, !(bool)protectHomeF.GetValue(comp));
                    };
                }
                yield return g;
            }
        }
        private static void SyncProtectHome(ThingComp comp, bool val)
        {
            if (comp != null && compHeadType.IsInstanceOfType(comp))
                protectHomeF.SetValue(comp, val);
        }

        private static void PostIonShieldGizmo(Pawn __0, ref IEnumerable<Gizmo> __1)
        {
            if (!MP.IsInMultiplayer || __0 == null || __1 == null) return;
            var comp = Track2UiLog.FindCompByType(__0, compHeadType);
            if (comp == null) return;
            __1 = WrapIonShield(__1, comp);
        }
        private static IEnumerable<Gizmo> WrapIonShield(IEnumerable<Gizmo> source, ThingComp comp)
        {
            foreach (var g in source)
            {
                if (g is Command_Action cmd && cmd.defaultLabel != null && cmd.defaultLabel.StartsWith("Ion shield:") && cmd.action != null)
                {
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        int beforeWin = Find.WindowStack?.Windows?.Count ?? 0;
                        orig();
                        var windows = Find.WindowStack?.Windows;
                        if (windows != null && windows.Count > beforeWin && windows[windows.Count - 1] is FloatMenu menu && menu.options != null)
                        {
                            for (int i = 0; i < menu.options.Count; i++)
                            {
                                int modeIdx = i;
                                var opt = menu.options[i];
                                if (opt?.action != null)
                                    opt.action = () => SyncIonMode(comp, modeIdx);
                            }
                        }
                    };
                }
                yield return g;
            }
        }
        private static void SyncIonMode(ThingComp comp, int mode)
        {
            if (comp != null && compHeadType.IsInstanceOfType(comp))
                ionModeF.SetValue(comp, mode);
        }

        private static bool PreStartOverload(Pawn __0) => InterceptMeltdown(__0, 0);
        private static bool PreCancelOverload(Pawn __0) => InterceptMeltdown(__0, 1);
        private static bool PreStartClimb(Pawn __0) => InterceptMeltdown(__0, 2);
        private static bool InterceptMeltdown(Pawn v, int kind)
        {
            if (!Track2UiLog.ShouldSyncUi() || v == null) return true;
            SyncMeltdown(v, kind);
            return false;
        }
        private static void SyncMeltdown(Pawn knight, int kind)
        {
            if (knight?.Map == null || knight.Destroyed) return;
            var mc = knight.Map.GetComponent(meltdownMcType);
            if (mc == null) return;
            if (kind == 0) startOverloadM.Invoke(mc, new object[] { knight });
            else if (kind == 1) cancelOverloadM.Invoke(mc, new object[] { knight });
            else if (kind == 2) startClimbM.Invoke(mc, new object[] { knight });
        }

        private static bool PreRocketToggle(Pawn __0)
        {
            if (!Track2UiLog.ShouldSyncUi() || __0 == null) return true;
            SyncRocketToggle(__0);
            return false;
        }
        private static void SyncRocketToggle(Pawn knight)
        {
            if (knight == null || knight.Destroyed) return;
            var comp = Track2UiLog.FindCompByType(knight, compHeadType);
            if (comp != null)
                rocketToggleM.Invoke(null, new object[] { knight, comp });
        }

        private static bool PreKnightSeek(Thing __0, bool __1)
        {
            if (!Track2UiLog.ShouldSyncUi() || __0 == null) return true;
            SyncKnightSeek(__0, __1);
            return false;
        }
        private static void SyncKnightSeek(Thing knight, bool val)
        {
            if (knight == null || knight.Destroyed) return;
            var gc = Current.Game?.GetComponent(seekGcType);
            if (gc != null)
                seekSetM.Invoke(gc, new object[] { knight, val });
        }

        private static bool PreKnightSeekToggled(MapComponent __instance, Pawn v, bool on)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance?.map == null || v == null) return true;
            SyncKnightSeekToggled(__instance.map, v, on);
            return false;
        }
        private static void SyncKnightSeekToggled(Map map, Thing knight, bool on)
        {
            if (map == null || knight == null || knight.Destroyed || !knight.Spawned) return;
            var mc = map.GetComponent(seekMcType);
            if (mc != null)
                seekToggledM.Invoke(mc, new object[] { knight, on });
        }

        private static void PostDockKnightOption(Thing clickedThing, FloatMenuContext context, FloatMenuOption __result)
        {
            if (!MP.IsInMultiplayer || __result == null || __result.action == null || clickedThing == null || context?.FirstSelectedPawn == null)
                return;
            if (!hangarType.IsInstanceOfType(clickedThing))
                return;
            var hangar = clickedThing;
            var knight = context.FirstSelectedPawn;
            var origAction = __result.action;
            __result.action = () =>
            {
                if (Track2UiLog.ShouldSyncUi())
                    SyncFloatMenuDockKnight(hangar, knight);
                else
                    origAction();
            };
        }

        private static void SyncFloatMenuDockKnight(Thing hangar, Pawn knight)
        {
            if (hangar == null || hangar.Destroyed || !hangar.Spawned || knight == null || knight.Destroyed || !knight.Spawned || knight.jobs == null)
                return;
            if (!hangarType.IsInstanceOfType(hangar)) return;
            var vDef = vehicleDefProp.GetValue(knight);
            if (vDef == null) return;
            var dest = (IntVec3)knightCellM.Invoke(hangar, new[] { vDef });
            var job = JobMaker.MakeJob(JobDefOf.Goto, dest);
            job.locomotionUrgency = LocomotionUrgency.Walk;
            if (knight.jobs.TryTakeOrderedJob(job, JobTag.Misc))
            {
                var pather = AccessTools.Field(knight.GetType(), "vehiclePather")?.GetValue(knight) ?? vehiclePatherProp?.GetValue(knight);
                var geo = hangarGeoProp.GetValue(hangar);
                var rot8 = geo == null ? null : geoRot8Prop.GetValue(geo);
                if (pather != null && rot8 != null)
                    setEndRotM.Invoke(pather, new[] { rot8 });
                orderDockM.Invoke(hangar, new object[] { knight });
            }
        }

        private static bool PreWeaponSwap(Pawn __0, string __1, string __2, bool __3)
        {
            if (!Track2UiLog.ShouldSyncUi() || __0 == null) return true;
            SyncWeaponSwap(__0, __1 ?? "", __2 ?? "", __3);
            return false;
        }
        private static void SyncWeaponSwap(Pawn knight, string fromKey, string toKey, bool message)
        {
            if (knight != null && !knight.Destroyed)
                weaponSwapM.Invoke(null, new object[] { knight, fromKey, toKey, message });
        }
    }

    // =========================================================================
    // 5. Vanilla Quests Expanded - Drone Factory (vanillaquestsexpanded.dronefactory)
    // Fixes: Building_DroneStandby reactivate designation, CompDrone shutdown
    // designation, CompAutobroadcaster mode switch, PawnColumnWorker_AutoRepair,
    // PawnColumnWorker_Standby, Dialog_RenameDrone.
    // =========================================================================
    [MpCompatFor("vanillaquestsexpanded.dronefactory")]
    public class AuditT2_DroneFactory
    {
        private static Type standbyType, compDroneType, broadcasterType, defOfType, colAutoRepairType, colStandbyType, renameDlgType;
        private static FieldInfo reactivateDesigF, shutdownDesigF, droneStandbyDefF, enterStandbyJobF;
        private static FieldInfo autoRepairF, curModeF, availModesF, standbyDroneF, renamePawnF;
        private static FieldInfo hWorkF, hRelaxF, hRecruitF, hConvertF, sWorkF, sRelaxF, sRecruitF, sConvertF;
        private static MethodInfo endSustainerM, removeHediffsM, initSustainerM;

        // Wave 3A DroneFactory fixes
        private static FieldInfo fDroneStaticCapacityLabels, fPreceptMechLabor, fDroneSpawnedDrones;
        private static FieldInfo fDormantBattleDef, fDormantRaiderDef, fDormantHornetDef, fDroneCoreDef;
        private static MethodInfo mClearTransmitterCache, mActivateDormantDrone, mKillDroneWithEmp;

        public AuditT2_DroneFactory(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                standbyType = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.Building_DroneStandby");
                compDroneType = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.CompDrone");
                broadcasterType = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.CompAutobroadcaster");
                defOfType = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.InternalDefOf");
                colAutoRepairType = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.PawnColumnWorker_AutoRepair");
                colStandbyType = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.PawnColumnWorker_Standby");
                renameDlgType = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.Dialog_RenameDrone");

                if (defOfType != null)
                {
                    reactivateDesigF = AccessTools.Field(defOfType, "VQE_ReactivateDrone_Designation");
                    shutdownDesigF = AccessTools.Field(defOfType, "VQE_ShutdownDrone_Designation");
                    droneStandbyDefF = AccessTools.Field(defOfType, "VQE_DroneStandby");
                    enterStandbyJobF = AccessTools.Field(defOfType, "VQE_EnterStandby");
                    hWorkF = AccessTools.Field(defOfType, "VQE_Broadcaster_WorkMode");
                    hRelaxF = AccessTools.Field(defOfType, "VQE_Broadcaster_Relax");
                    hRecruitF = AccessTools.Field(defOfType, "VQE_Broadcaster_Recruitment");
                    hConvertF = AccessTools.Field(defOfType, "VQE_Broadcaster_Conversion");
                    sWorkF = AccessTools.Field(defOfType, "VQE_AutobroadcasterSustainer_Work");
                    sRelaxF = AccessTools.Field(defOfType, "VQE_AutobroadcasterSustainer_Relax");
                    sRecruitF = AccessTools.Field(defOfType, "VQE_AutobroadcasterSustainer_Recruitment");
                    sConvertF = AccessTools.Field(defOfType, "VQE_AutobroadcasterSustainer_Conversion");
                }

                if (standbyType != null && reactivateDesigF != null)
                {
                    standbyDroneF = AccessTools.Field(standbyType, "drone");
                    var getGiz = AccessTools.DeclaredMethod(standbyType, "GetGizmos");
                    if (getGiz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_DroneFactory), nameof(SyncDroneReactivateDesig)).CancelIfAnyArgNull();
                        h.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PostStandbyGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (compDroneType != null && shutdownDesigF != null)
                {
                    autoRepairF = AccessTools.Field(compDroneType, "autoRepair");
                    var getGiz = AccessTools.DeclaredMethod(compDroneType, "CompGetGizmosExtra");
                    if (getGiz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_DroneFactory), nameof(SyncDroneShutdownDesig)).CancelIfAnyArgNull();
                        h.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PostCompDroneGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (broadcasterType != null)
                {
                    curModeF = AccessTools.Field(broadcasterType, "curBroadcasterMode");
                    availModesF = AccessTools.Field(broadcasterType, "availableModes");
                    endSustainerM = AccessTools.DeclaredMethod(broadcasterType, "EndSustainer");
                    removeHediffsM = AccessTools.DeclaredMethod(broadcasterType, "RemoveHediffs");
                    initSustainerM = AccessTools.DeclaredMethod(broadcasterType, "InitializeSustainer");
                    var getGiz = AccessTools.DeclaredMethod(broadcasterType, "CompGetGizmosExtra");
                    if (getGiz != null && curModeF != null && availModesF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_DroneFactory), nameof(SyncBroadcasterMode)).CancelIfAnyArgNull();
                        h.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PostBroadcasterGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (colAutoRepairType != null && autoRepairF != null)
                {
                    var setVal = AccessTools.DeclaredMethod(colAutoRepairType, "SetValue");
                    if (setVal != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_DroneFactory), nameof(SyncDroneAutoRepair)).CancelIfAnyArgNull();
                        h.Patch(setVal, prefix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PreAutoRepairSetValue)));
                        patched++;
                    }
                }

                if (colStandbyType != null)
                {
                    var setVal = AccessTools.DeclaredMethod(colStandbyType, "SetValue");
                    if (setVal != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_DroneFactory), nameof(SyncDroneStandbyColumn));
                        h.Patch(setVal, prefix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PreStandbyColSetValue)));
                        patched++;
                    }
                }

                if (renameDlgType != null)
                {
                    renamePawnF = AccessTools.Field(renameDlgType, "pawn");
                    var setName = AccessTools.DeclaredMethod(renameDlgType, "SetName", new[] { typeof(string) });
                    if (setName != null && renamePawnF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_DroneFactory), nameof(SyncRenameDrone));
                        h.Patch(setName, prefix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PreRenameDrone)));
                        patched++;
                    }
                }

                // Wave 3A: StatPart_DroneWorkspeedStatOffset per-pawn faction check without unreset static OfPlayer cache
                try
                {
                    var statPartT = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.StatPart_DroneWorkspeedStatOffset");
                    var staticColsT = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.StaticCollections");
                    fDroneStaticCapacityLabels = staticColsT == null ? null : AccessTools.Field(staticColsT, "pawnCapacityLabels");
                    fPreceptMechLabor = defOfType == null ? null : AccessTools.Field(defOfType, "MechanoidLabor_Enhanced");
                    var mTryGetOffset = statPartT == null ? null : AccessTools.DeclaredMethod(statPartT, "TryGetOffset");
                    if (mTryGetOffset != null && fDroneStaticCapacityLabels != null && fPreceptMechLabor != null)
                    {
                        h.Patch(mTryGetOffset, prefix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PreDroneWorkspeedTryGetOffset)) { priority = Priority.First });
                        patched++;
                    }
                }
                catch (Exception ex) { Track2UiLog.Fail("Drone Factory", "StatPart_DroneWorkspeedStatOffset", ex); }

                // Wave 3A: Utils.{RequiresTransmitter, ApplyDroneNetworkRestriction} multifaction IsPlayer + static cache resets
                try
                {
                    var utilsT = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.Utils");
                    if (utilsT != null)
                    {
                        var mReq = AccessTools.DeclaredMethod(utilsT, "RequiresTransmitter", new[] { typeof(Pawn) });
                        var mApply = AccessTools.DeclaredMethod(utilsT, "ApplyDroneNetworkRestriction");
                        var trans = new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks));
                        if (mReq != null) { h.Patch(mReq, transpiler: trans); patched++; }
                        if (mApply != null) { h.Patch(mApply, transpiler: trans); patched++; }
                        mClearTransmitterCache = AccessTools.DeclaredMethod(utilsT, "ClearTransmitterCache", Type.EmptyTypes);
                    }
                    fDroneSpawnedDrones = compDroneType == null ? null : AccessTools.Field(compDroneType, "SpawnedDrones");
                    Track2SMF.RegisterReset(() =>
                    {
                        try { mClearTransmitterCache?.Invoke(null, null); } catch { }
                        Track2SMF.ClearFieldCollection(fDroneSpawnedDrones);
                    });
                }
                catch (Exception ex) { Track2UiLog.Fail("Drone Factory", "Utils multifaction/reset", ex); }

                // Wave 3A: CompDroneHatcher.Hatch & Building_TinkererHoldingPlatform.OnHacked multifaction faction push
                try
                {
                    var hatcherT = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.CompDroneHatcher");
                    var mHatch = hatcherT == null ? null : AccessTools.DeclaredMethod(hatcherT, "Hatch", Type.EmptyTypes);
                    if (mHatch != null)
                    {
                        h.Patch(mHatch,
                            prefix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PreDroneHatcherHatch)) { priority = Priority.First },
                            finalizer: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(FinDroneFactionPush)));
                        patched++;
                    }
                    var platT = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.Building_TinkererHoldingPlatform");
                    var mHacked = platT == null ? null : AccessTools.DeclaredMethod(platT, "OnHacked", new[] { typeof(Pawn) });
                    if (mHacked != null)
                    {
                        h.Patch(mHacked,
                            prefix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PreHoldingPlatformHacked)) { priority = Priority.First },
                            finalizer: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(FinDroneFactionPush)));
                        patched++;
                    }
                }
                catch (Exception ex) { Track2UiLog.Fail("Drone Factory", "Hatcher/HoldingPlatform faction", ex); }

                // Wave 3A: JobDriver_{EnterStandby,ReactivateDrone} Find.Selector.Select guard in sim toil
                try
                {
                    var selTrans = new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(TranspileGuardSelectorSelect));
                    foreach (var drvName in new[] { "VanillaQuestsExpandedDroneFactory.JobDriver_EnterStandby", "VanillaQuestsExpandedDroneFactory.JobDriver_ReactivateDrone" })
                    {
                        var dt = AccessTools.TypeByName(drvName);
                        if (dt == null) continue;
                        MethodInfo lm = null;
                        try { lm = MpMethodUtil.GetLambda(dt, "MakeNewToils", lambdaOrdinal: 0); } catch { }
                        if (lm != null) { h.Patch(lm, transpiler: selTrans); patched++; }
                    }
                }
                catch (Exception ex) { Track2UiLog.Fail("Drone Factory", "JobDriver Find.Selector guard", ex); }

                // Wave 3A: Building_LongRangeDroneTransmitter.DisableDrones deterministic sort by thingIDNumber
                try
                {
                    var lrtT = AccessTools.TypeByName("VanillaQuestsExpandedDroneFactory.Building_LongRangeDroneTransmitter");
                    if (lrtT != null && defOfType != null)
                    {
                        var mDisable = AccessTools.DeclaredMethod(lrtT, "DisableDrones", Type.EmptyTypes);
                        mActivateDormantDrone = AccessTools.DeclaredMethod(lrtT, "ActivateDormantDrone", new[] { typeof(Thing) });
                        mKillDroneWithEmp = AccessTools.DeclaredMethod(lrtT, "KillDroneWithEMP", new[] { typeof(Pawn) });
                        fDormantBattleDef = AccessTools.Field(defOfType, "VQED_DormantBattleDrone_Active");
                        fDormantRaiderDef = AccessTools.Field(defOfType, "VQED_DormantRaiderDrone_Active");
                        fDormantHornetDef = AccessTools.Field(defOfType, "VQED_DormantHornetDrone_Active");
                        fDroneCoreDef = AccessTools.Field(defOfType, "VQE_DroneCore");
                        if (mDisable != null && mActivateDormantDrone != null && mKillDroneWithEmp != null
                            && fDormantBattleDef != null && fDormantRaiderDef != null && fDormantHornetDef != null && fDroneCoreDef != null)
                        {
                            h.Patch(mDisable, prefix: new HarmonyMethod(typeof(AuditT2_DroneFactory), nameof(PreLongRangeDisableDrones)) { priority = Priority.First });
                            patched++;
                        }
                    }
                }
                catch (Exception ex) { Track2UiLog.Fail("Drone Factory", "LongRangeTransmitter.DisableDrones", ex); }

                Track2UiLog.Ok("Drone Factory", $"synced {patched} drone gizmo/column/dialog/sim hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Drone Factory", "setup", e);
            }
        }

        private static IEnumerable<Gizmo> PostStandbyGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var building = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncDroneReactivateDesig(building);
                    };
                }
                yield return g;
            }
        }
        private static void SyncDroneReactivateDesig(Thing building)
        {
            if (building?.Map == null || building.Destroyed) return;
            var def = reactivateDesigF?.GetValue(null) as DesignationDef;
            if (def != null && building.Map.designationManager.DesignationOn(building, def) == null)
                building.Map.designationManager.AddDesignation(new Designation(building, def));
        }

        private static IEnumerable<Gizmo> PostCompDroneGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            string shutdownLabel = "VQE_Shutdown".Translate();
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && cmd.defaultLabel == shutdownLabel)
                {
                    var pawn = __instance.parent as Pawn;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect() || pawn == null) { orig(); return; }
                        SyncDroneShutdownDesig(pawn);
                    };
                }
                yield return g;
            }
        }
        private static void SyncDroneShutdownDesig(Pawn drone)
        {
            if (drone?.Map == null || drone.Destroyed) return;
            var def = shutdownDesigF?.GetValue(null) as DesignationDef;
            if (def != null && drone.Map.designationManager.DesignationOn(drone, def) == null)
                drone.Map.designationManager.AddDesignation(new Designation(drone, def));
        }

        private static IEnumerable<Gizmo> PostBroadcasterGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var comp = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        var curMode = curModeF.GetValue(comp);
                        var modes = availModesF.GetValue(comp) as IEnumerable;
                        if (modes == null) return;
                        var opts = new List<FloatMenuOption>();
                        foreach (var m in modes)
                        {
                            if (Equals(m, curMode)) continue;
                            int modeInt = Convert.ToInt32(m);
                            string label = "VQE_BroadcasterMode".Translate(m.ToString());
                            opts.Add(new FloatMenuOption(label, () => SyncBroadcasterMode(comp, modeInt)));
                        }
                        if (opts.Count > 0)
                            Find.WindowStack.Add(new FloatMenu(opts));
                    };
                }
                yield return g;
            }
        }
        private static void SyncBroadcasterMode(ThingComp comp, int modeInt)
        {
            if (comp == null || !broadcasterType.IsInstanceOfType(comp)) return;
            var enumVal = Enum.ToObject(curModeF.FieldType, modeInt);
            curModeF.SetValue(comp, enumVal);
            endSustainerM?.Invoke(comp, null);
            if (comp.parent is not Pawn pawn || pawn.Destroyed) return;
            removeHediffsM?.Invoke(comp, new object[] { pawn });
            string name = enumVal.ToString();
            HediffDef hDef = name switch
            {
                "Work" => hWorkF?.GetValue(null) as HediffDef,
                "Relax" => hRelaxF?.GetValue(null) as HediffDef,
                "Recruitment" => hRecruitF?.GetValue(null) as HediffDef,
                "Conversion" => hConvertF?.GetValue(null) as HediffDef,
                _ => null
            };
            SoundDef sDef = name switch
            {
                "Work" => sWorkF?.GetValue(null) as SoundDef,
                "Relax" => sRelaxF?.GetValue(null) as SoundDef,
                "Recruitment" => sRecruitF?.GetValue(null) as SoundDef,
                "Conversion" => sConvertF?.GetValue(null) as SoundDef,
                _ => null
            };
            if (hDef != null) pawn.health.AddHediff(hDef);
            if (sDef != null) initSustainerM?.Invoke(comp, new object[] { sDef });
        }

        private static bool PreAutoRepairSetValue(Pawn pawn, bool value)
        {
            if (!Track2UiLog.ShouldSyncDirect() || pawn == null) return true;
            SyncDroneAutoRepair(pawn, value);
            return false;
        }
        private static void SyncDroneAutoRepair(Pawn pawn, bool value)
        {
            var comp = Track2UiLog.FindCompByType(pawn, compDroneType);
            if (comp != null) autoRepairF.SetValue(comp, value);
        }

        private static bool PreStandbyColSetValue(Pawn pawn, bool value)
        {
            if (!Track2UiLog.ShouldSyncDirect() || pawn == null) return true;
            Thing standbyBuilding = null;
            if (!pawn.Spawned && Find.CurrentMap != null && droneStandbyDefF?.GetValue(null) is ThingDef standbyDef && standbyDroneF != null)
            {
                var buildings = Find.CurrentMap.listerBuildings.AllBuildingsColonistOfDef(standbyDef);
                for (int i = 0; i < buildings.Count; i++)
                {
                    if (standbyType.IsInstanceOfType(buildings[i]) && ReferenceEquals(standbyDroneF.GetValue(buildings[i]), pawn))
                    {
                        standbyBuilding = buildings[i];
                        break;
                    }
                }
            }
            SyncDroneStandbyColumn(pawn, standbyBuilding, value);
            return false;
        }
        private static void SyncDroneStandbyColumn(Pawn pawn, Thing standbyBuilding, bool value)
        {
            if (pawn != null && pawn.Spawned)
            {
                var jobDef = enterStandbyJobF?.GetValue(null) as JobDef;
                if (value && jobDef != null)
                    pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(jobDef, pawn), JobTag.Misc, false);
                else if (!value && jobDef != null && pawn.CurJobDef == jobDef)
                    pawn.jobs.StopAll(false, true);
            }
            else if (standbyBuilding != null && standbyBuilding.Map != null && !standbyBuilding.Destroyed)
            {
                var desigDef = reactivateDesigF?.GetValue(null) as DesignationDef;
                if (desigDef == null) return;
                var existing = standbyBuilding.Map.designationManager.DesignationOn(standbyBuilding, desigDef);
                if (value) existing?.Delete();
                else if (existing == null) standbyBuilding.Map.designationManager.AddDesignation(new Designation(standbyBuilding, desigDef));
            }
        }

        private static bool PreRenameDrone(object __instance, string name)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            var pawn = renamePawnF.GetValue(__instance) as Pawn;
            if (pawn != null) SyncRenameDrone(pawn, name ?? "");
            return false;
        }
        private static void SyncRenameDrone(Pawn pawn, string name)
        {
            if (pawn != null && !pawn.Destroyed)
                pawn.Name = new NameSingle(name, false);
        }

        private static bool PreDroneWorkspeedTryGetOffset(StatRequest req, out float offset, ref bool __result)
        {
            offset = 0f;
            if (!MP.IsInMultiplayer)
                return true;

            if (req.HasThing && req.Thing is Pawn pawn && pawn.Faction != null && pawn.Faction.IsPlayer
                && !FullCust3.IsSpectator(pawn.Faction) && ModsConfig.BiotechActive && ModsConfig.IdeologyActive
                && fDroneStaticCapacityLabels?.GetValue(null) is IDictionary capLabels && capLabels.Contains(pawn.def)
                && fPreceptMechLabor?.GetValue(null) is PreceptDef preceptDef
                && pawn.Faction.ideos?.GetPrecept(preceptDef) != null)
            {
                offset = 0.2f;
                __result = true;
                return false;
            }
            __result = false;
            return false;
        }

        private static void PreDroneHatcherHatch(ThingComp __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.parent == null) return;
            var map = __instance.parent.MapHeld;
            var owner = FieldV2NewModsUtil.IsRealPlayer(__instance.parent.Faction)
                ? __instance.parent.Faction
                : (FieldV2NewModsUtil.IsRealPlayer(map?.ParentFaction) ? map.ParentFaction : null);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pm);
            __state = (pushed, pm);
        }

        private static void PreHoldingPlatformHacked(Building __instance, Pawn pawn, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var map = __instance.Map;
            var owner = FieldV2NewModsUtil.IsRealPlayer(pawn?.Faction)
                ? pawn.Faction
                : (FieldV2NewModsUtil.IsRealPlayer(map?.ParentFaction) ? map.ParentFaction : null);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pm);
            __state = (pushed, pm);
        }

        private static void FinDroneFactionPush((bool pushed, Map map) __state)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
        }

        private static readonly MethodInfo MSelectorSelect = AccessTools.Method(typeof(Selector), nameof(Selector.Select), new[] { typeof(object), typeof(bool), typeof(bool) });
        private static readonly MethodInfo MSafeSelectInMp = AccessTools.Method(typeof(AuditT2_DroneFactory), nameof(SafeSelectDroneInMp));

        private static void SafeSelectDroneInMp(Selector selector, object obj, bool playSound, bool forceDesignatorDeselect)
        {
            if (selector == null || obj == null) return;
            if (MP.IsInMultiplayer)
            {
                if (obj is Thing t && (t.Map != Find.CurrentMap || t.Faction != MP.RealPlayerFaction))
                    return;
            }
            selector.Select(obj, playSound, forceDesignatorDeselect);
        }

        private static IEnumerable<CodeInstruction> TranspileGuardSelectorSelect(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MSelectorSelect != null && ci.Calls(MSelectorSelect))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MSafeSelectInMp;
                }
                yield return ci;
            }
        }

        private static bool PreLongRangeDisableDrones(Building __instance)
        {
            if (!MP.IsInMultiplayer || __instance?.Map == null)
                return true;

            var map = __instance.Map;
            var set = new HashSet<Pawn>();
            var defs = new[]
            {
                fDormantBattleDef?.GetValue(null) as ThingDef,
                fDormantRaiderDef?.GetValue(null) as ThingDef,
                fDormantHornetDef?.GetValue(null) as ThingDef,
            };
            for (int d = 0; d < defs.Length; d++)
            {
                if (defs[d] == null) continue;
                var things = map.listerThings.ThingsOfDef(defs[d]).ToList();
                for (int i = 0; i < things.Count; i++)
                {
                    if (mActivateDormantDrone.Invoke(__instance, new object[] { things[i] }) is Pawn p)
                        set.Add(p);
                }
            }
            if (fDroneStaticCapacityLabels?.GetValue(null) is IDictionary capLabels)
            {
                var allPawns = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < allPawns.Count; i++)
                {
                    var p = allPawns[i];
                    if (p != null && capLabels.Contains(p.def) && !FieldV2NewModsUtil.IsRealPlayer(p.Faction))
                        set.Add(p);
                }
            }
            var ordered = new List<Pawn>(set);
            ordered.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            for (int i = 0; i < ordered.Count; i++)
                mKillDroneWithEmp.Invoke(__instance, new object[] { ordered[i] });

            if (fDroneCoreDef?.GetValue(null) is ThingDef coreDef)
                GenPlace.TryPlaceThing(ThingMaker.MakeThing(coreDef), __instance.InteractionCell, map, ThingPlaceMode.Near);
            return false;
        }
    }

    // =========================================================================
    // 6. Real Ruins (woolstrand.realruins)
    // Fixes: CompRuinsScanner scanningEnabled toggle + RuinsScanTracker
    // host-only background search synced into CreateQuest on all clients.
    // =========================================================================
    [MpCompatFor("woolstrand.realruins")]
    public class AuditT2_RealRuins
    {
        private static Type scannerType, trackerType;
        private static FieldInfo scanningEnabledF, searchRunningF, signalPendingF, scanDefF, scannerNameF, scanBuildingLabelF, mapIdF;
        private static MethodInfo createQuestM;

        public AuditT2_RealRuins(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                scannerType = AccessTools.TypeByName("RealRuins.CompRuinsScanner");
                if (scannerType != null)
                {
                    scanningEnabledF = AccessTools.Field(scannerType, "scanningEnabled");
                    var getGiz = AccessTools.DeclaredMethod(scannerType, "CompGetGizmosExtra");
                    if (scanningEnabledF != null && getGiz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_RealRuins), nameof(SyncScannerToggle)).CancelIfAnyArgNull();
                        h.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_RealRuins), nameof(PostScannerGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                // When RealRuinsPerPcFiles (row 304) is active, BlueprintFinder always returns null and QuestNode_FindBlueprint fails in MP.
                // Disable StartSearch symmetrically in MP instead of spawning a dead-end host search thread and sending empty CreateQuest(null, 0) commands.
                bool perPcFilesActive = !LabOff.Row(304) && AccessTools.TypeByName("RealRuins.SnapshotStoreManager") != null;

                trackerType = AccessTools.TypeByName("RealRuins.RuinsScanTracker");
                if (trackerType != null)
                {
                    searchRunningF = AccessTools.Field(trackerType, "searchRunning");
                    signalPendingF = AccessTools.Field(trackerType, "signalPending");
                    scanDefF = AccessTools.Field(trackerType, "scanDef");
                    scannerNameF = AccessTools.Field(trackerType, "scannerName");
                    scanBuildingLabelF = AccessTools.Field(trackerType, "scanBuildingLabel");
                    mapIdF = AccessTools.Field(trackerType, "mapId");

                    var startSearchM = AccessTools.DeclaredMethod(trackerType, "StartSearch");
                    createQuestM = AccessTools.DeclaredMethod(trackerType, "CreateQuest", new[] { typeof(string), typeof(int) });
                    if (perPcFilesActive)
                    {
                        if (startSearchM != null)
                        {
                            h.Patch(startSearchM, prefix: new HarmonyMethod(typeof(AuditT2_RealRuins), nameof(PreStartSearchDisabledByRow304)));
                            patched++;
                        }
                    }
                    else if (startSearchM != null && createQuestM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_RealRuins), nameof(SyncCreateRuinsQuest));
                        h.Patch(startSearchM, prefix: new HarmonyMethod(typeof(AuditT2_RealRuins), nameof(PreStartSearch)));
                        h.Patch(createQuestM, prefix: new HarmonyMethod(typeof(AuditT2_RealRuins), nameof(PreCreateQuest)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Real Ruins", perPcFilesActive
                    ? $"synced {patched} hook(s) (RuinsScanTracker search disabled in MP while row 304 RealRuinsPerPcFiles is active)"
                    : $"synced {patched} scanner/tracker hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Real Ruins", "setup", e);
            }
        }

        private static IEnumerable<Gizmo> PostScannerGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null)
                {
                    var comp = __instance;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        bool cur = (bool)scanningEnabledF.GetValue(comp);
                        SyncScannerToggle(comp, !cur);
                    };
                }
                yield return g;
            }
        }

        private static void SyncScannerToggle(ThingComp comp, bool enabled)
        {
            if (comp != null && scannerType.IsInstanceOfType(comp))
                scanningEnabledF.SetValue(comp, enabled);
        }

        private static bool PreStartSearchDisabledByRow304(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__instance != null)
            {
                searchRunningF?.SetValue(__instance, false);
                signalPendingF?.SetValue(__instance, false);
                scanDefF?.SetValue(__instance, null);
                scannerNameF?.SetValue(__instance, null);
                scanBuildingLabelF?.SetValue(__instance, null);
                mapIdF?.SetValue(__instance, -1);
            }
            return false;
        }

        private static bool PreStartSearch(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            if (!MP.IsHosting)
            {
                searchRunningF?.SetValue(__instance, false);
                return false;
            }
            return true;
        }

        private static bool PreCreateQuest(string blueprintName, int blueprintCost)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            if (MP.IsHosting)
                SyncCreateRuinsQuest(blueprintName ?? "", blueprintCost);
            return false;
        }

        private static void SyncCreateRuinsQuest(string blueprintName, int blueprintCost)
        {
            var tracker = Current.Game?.GetComponent(trackerType);
            if (tracker == null) return;
            searchRunningF?.SetValue(tracker, false);
            createQuestM.Invoke(tracker, new object[] { string.IsNullOrEmpty(blueprintName) ? null : blueprintName, blueprintCost });
        }
    }

    // =========================================================================
    // 7a. Ushanka's Hacking Expansion (ushanka.hackingexpansion)
    // Fixes: Building_Cyberpod (IgnoreAutoHack, StartWaking, StopWaking,
    // Hack targeter, Enter float menu), CompDataSource (RipData, SelectOutput).
    // =========================================================================
    [MpCompatFor("ushanka.hackingexpansion")]
    public class AuditT2_HackingExpansion
    {
        private static Type cyberpodType, dataSourceType, defOfType;
        private static FieldInfo ignoreAutoHackF, isWakingUpF, wakeUpTicksF, wakingEffecterF, enterCyberpodJobF;
        private static FieldInfo designatedRipF, curOutIdxF, progressF;
        private static MethodInfo stopHackingM, tryStartHackingM, updateDesigM;

        public AuditT2_HackingExpansion(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                cyberpodType = AccessTools.TypeByName("USH_HE.Building_Cyberpod");
                dataSourceType = AccessTools.TypeByName("USH_HE.CompDataSource");
                defOfType = AccessTools.TypeByName("USH_HE.USH_DefOf");
                enterCyberpodJobF = defOfType == null ? null : AccessTools.Field(defOfType, "USH_EnterCyberpod");

                if (cyberpodType != null)
                {
                    ignoreAutoHackF = AccessTools.Field(cyberpodType, "_ignoreAutoHack");
                    isWakingUpF = AccessTools.Field(cyberpodType, "_isWakingUp");
                    wakeUpTicksF = AccessTools.Field(cyberpodType, "_wakeUpTicksPassed");
                    wakingEffecterF = AccessTools.Field(cyberpodType, "_wakingBarEffecter");
                    stopHackingM = AccessTools.DeclaredMethod(cyberpodType, "StopHacking");
                    tryStartHackingM = AccessTools.DeclaredMethod(cyberpodType, "TryToStartHacking", new[] { typeof(CompHackable), typeof(bool), typeof(bool) });

                    var ignM = AccessTools.DeclaredMethod(cyberpodType, "IgnoreAutoHackGizmo");
                    if (ignM != null && ignoreAutoHackF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_HackingExpansion), nameof(SyncCyberpodIgnoreAutoHack)).CancelIfAnyArgNull();
                        h.Patch(ignM, postfix: new HarmonyMethod(typeof(AuditT2_HackingExpansion), nameof(PostIgnoreAutoHackGizmo)));
                        patched++;
                    }
                    var startWakeM = AccessTools.DeclaredMethod(cyberpodType, "StartWakingGizmo");
                    var stopWakeM = AccessTools.DeclaredMethod(cyberpodType, "StopWakingGizmo");
                    if ((startWakeM != null || stopWakeM != null) && isWakingUpF != null && wakeUpTicksF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_HackingExpansion), nameof(SyncCyberpodWake)).CancelIfAnyArgNull();
                        if (startWakeM != null) h.Patch(startWakeM, postfix: new HarmonyMethod(typeof(AuditT2_HackingExpansion), nameof(PostStartWakingGizmo)));
                        if (stopWakeM != null) h.Patch(stopWakeM, postfix: new HarmonyMethod(typeof(AuditT2_HackingExpansion), nameof(PostStopWakingGizmo)));
                        patched++;
                    }
                    if (tryStartHackingM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_HackingExpansion), nameof(SyncCyberpodHack)).CancelIfAnyArgNull();
                        h.Patch(tryStartHackingM, prefix: new HarmonyMethod(typeof(AuditT2_HackingExpansion), nameof(PreTryStartHacking)));
                        patched++;
                    }
                    var floatM = AccessTools.DeclaredMethod(cyberpodType, "GetFloatMenuOptions", new[] { typeof(Pawn) });
                    if (floatM != null && enterCyberpodJobF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_HackingExpansion), nameof(SyncCyberpodEnter)).CancelIfAnyArgNull();
                        h.Patch(floatM, postfix: new HarmonyMethod(typeof(AuditT2_HackingExpansion), nameof(PostCyberpodFloatMenu)));
                        patched++;
                    }
                }

                if (dataSourceType != null)
                {
                    designatedRipF = AccessTools.Field(dataSourceType, "_designatedForRipping");
                    curOutIdxF = AccessTools.Field(dataSourceType, "_currentOutputIndex");
                    progressF = AccessTools.Field(dataSourceType, "_progress");
                    updateDesigM = AccessTools.DeclaredMethod(dataSourceType, "UpdateDesignation");

                    var ripGizM = AccessTools.DeclaredMethod(dataSourceType, "RipDataDesignationGizmo");
                    if (ripGizM != null && designatedRipF != null && updateDesigM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_HackingExpansion), nameof(SyncDataSourceRip)).CancelIfAnyArgNull();
                        h.Patch(ripGizM, postfix: new HarmonyMethod(typeof(AuditT2_HackingExpansion), nameof(PostRipGizmo)));
                        patched++;
                    }
                    var createOutM = AccessTools.DeclaredMethod(dataSourceType, "CreateOutputOption");
                    if (createOutM != null && curOutIdxF != null && progressF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_HackingExpansion), nameof(SyncDataSourceOutput)).CancelIfAnyArgNull();
                        h.Patch(createOutM, postfix: new HarmonyMethod(typeof(AuditT2_HackingExpansion), nameof(PostCreateOutputOption)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Hacking Expansion", $"synced {patched} Cyberpod/DataSource hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Hacking Expansion", "setup", e);
            }
        }

        private static void PostIgnoreAutoHackGizmo(Thing __instance, Gizmo __result)
        {
            if (__result is Command_Toggle toggle && toggle.toggleAction != null)
            {
                var pod = __instance;
                var orig = toggle.toggleAction;
                toggle.toggleAction = () =>
                {
                    if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                    SyncCyberpodIgnoreAutoHack(pod, !(bool)ignoreAutoHackF.GetValue(pod));
                };
            }
        }
        private static void SyncCyberpodIgnoreAutoHack(Thing pod, bool val)
        {
            if (pod != null && cyberpodType.IsInstanceOfType(pod)) ignoreAutoHackF.SetValue(pod, val);
        }

        private static void PostStartWakingGizmo(Thing __instance, Gizmo __result)
        {
            if (__result is Command_Action cmd && cmd.action != null)
            {
                var pod = __instance;
                var orig = cmd.action;
                cmd.action = () =>
                {
                    if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                    SoundDefOf.Tick_High.PlayOneShotOnCamera();
                    SyncCyberpodWake(pod, true);
                };
            }
        }
        private static void PostStopWakingGizmo(Thing __instance, Gizmo __result)
        {
            if (__result is Command_Action cmd && cmd.action != null)
            {
                var pod = __instance;
                var orig = cmd.action;
                cmd.action = () =>
                {
                    if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                    SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                    SyncCyberpodWake(pod, false);
                };
            }
        }
        private static void SyncCyberpodWake(Thing pod, bool start)
        {
            if (pod == null || !cyberpodType.IsInstanceOfType(pod)) return;
            isWakingUpF.SetValue(pod, start);
            wakeUpTicksF.SetValue(pod, 0);
            if (!start && wakingEffecterF != null)
            {
                if (wakingEffecterF.GetValue(pod) is Effecter eff) eff.Cleanup();
                wakingEffecterF.SetValue(pod, null);
            }
        }

        private static bool PreTryStartHacking(Thing __instance, CompHackable compHackable, bool chosenAutomatically, bool force)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || compHackable?.parent == null) return true;
            SyncCyberpodHack(__instance, compHackable.parent, chosenAutomatically, force);
            return false;
        }
        private static void SyncCyberpodHack(Thing pod, Thing target, bool chosenAuto, bool force)
        {
            if (pod == null || target is not ThingWithComps twc || !cyberpodType.IsInstanceOfType(pod)) return;
            var hackable = twc.GetComp<CompHackable>();
            if (hackable == null) return;
            stopHackingM?.Invoke(pod, null);
            tryStartHackingM.Invoke(pod, new object[] { hackable, chosenAuto, force });
        }

        private static IEnumerable<FloatMenuOption> PostCyberpodFloatMenu(IEnumerable<FloatMenuOption> __result, Thing __instance, Pawn myPawn)
        {
            string enterLabel = "USH_HE_EnterCyberpod".Translate();
            foreach (var opt in __result)
            {
                if (opt?.action != null && opt.Label != null && opt.Label.StartsWith(enterLabel))
                {
                    var pod = __instance;
                    var pawn = myPawn;
                    var orig = opt.action;
                    opt.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncCyberpodEnter(pod, pawn);
                    };
                }
                yield return opt;
            }
        }
        private static void SyncCyberpodEnter(Thing pod, Pawn pawn)
        {
            if (pod == null || pawn == null || pod.Destroyed || pawn.Destroyed) return;
            var jobDef = enterCyberpodJobF?.GetValue(null) as JobDef;
            if (jobDef == null) return;
            pawn.jobs?.StopAll(true, true);
            pawn.jobs?.TryTakeOrderedJob(JobMaker.MakeJob(jobDef, pod), JobTag.Misc, false);
        }

        private static void PostRipGizmo(ThingComp __instance, Gizmo __result)
        {
            if (__result is Command_Action cmd && cmd.action != null)
            {
                var comp = __instance;
                var orig = cmd.action;
                cmd.action = () =>
                {
                    if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                    SyncDataSourceRip(comp);
                };
            }
        }
        private static void SyncDataSourceRip(ThingComp comp)
        {
            if (comp == null || !dataSourceType.IsInstanceOfType(comp)) return;
            bool cur = (bool)designatedRipF.GetValue(comp);
            designatedRipF.SetValue(comp, !cur);
            updateDesigM.Invoke(comp, null);
        }

        private static void PostCreateOutputOption(ThingComp __instance, int index, FloatMenuOption __result)
        {
            if (__result?.action == null) return;
            var comp = __instance;
            int idx = index;
            var orig = __result.action;
            __result.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                SyncDataSourceOutput(comp, idx);
            };
        }
        private static void SyncDataSourceOutput(ThingComp comp, int index)
        {
            if (comp == null || !dataSourceType.IsInstanceOfType(comp)) return;
            if ((int)curOutIdxF.GetValue(comp) != index)
            {
                curOutIdxF.SetValue(comp, index);
                progressF.SetValue(comp, 0f);
            }
        }
    }

    // =========================================================================
    // 7b. Ushanka's Glittertech Expansion (ushanka.glittertechexpansion)
    // Fixes: CompTelepad (Teleport, TryGiveComa, TeleportAll), Building_Biocoder
    // (EjectContents), CompGlittertechTargeter (SetTargeterType),
    // CompMemoryCellContainer/CompOverclock/Hediff_MemoryProjector (EjectContent),
    // CompNeuroclearConsole (_autoUse), MemoryCell (EraseMemory).
    // =========================================================================
    [MpCompatFor("ushanka.glittertechexpansion")]
    public class AuditT2_GlittertechExpansion
    {
        private static Type telepadType, biocoderType, targeterType, memContainerType, neuroclearType, overclockType, memProjType, memCellType;
        private static MethodInfo teleportM, tryGiveComaM, biocoderEjectM, setTargeterM, memContEjectM, ocEjectM, memProjEjectM, eraseMemM;
        private static FieldInfo teleportSeqF, neuroAutoUseF;

        public AuditT2_GlittertechExpansion(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                telepadType = AccessTools.TypeByName("USH_GE.CompTelepad");
                if (telepadType != null)
                {
                    teleportM = AccessTools.DeclaredMethod(telepadType, "Teleport");
                    tryGiveComaM = AccessTools.DeclaredMethod(telepadType, "TryGiveComa");
                    teleportSeqF = AccessTools.Field(telepadType, "_teleportSequence");
                    var tpAllGizM = AccessTools.DeclaredMethod(telepadType, "TeleportAllGizmo");
                    if (teleportM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncTelepadTeleport)).CancelIfAnyArgNull();
                        h.Patch(teleportM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreTeleport)));
                        patched++;
                    }
                    if (tryGiveComaM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncTelepadComa)).CancelIfAnyArgNull();
                        h.Patch(tryGiveComaM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreTryGiveComa)));
                        patched++;
                    }
                    if (tpAllGizM != null && teleportSeqF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncTelepadTeleportAll));
                        h.Patch(tpAllGizM, postfix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PostTeleportAllGizmo)));
                        patched++;
                    }
                }

                biocoderType = AccessTools.TypeByName("USH_GE.Building_Biocoder");
                if (biocoderType != null)
                {
                    biocoderEjectM = AccessTools.DeclaredMethod(biocoderType, "EjectContents");
                    if (biocoderEjectM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncBiocoderEject)).CancelIfAnyArgNull();
                        h.Patch(biocoderEjectM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreBiocoderEject)));
                        patched++;
                    }
                }

                targeterType = AccessTools.TypeByName("USH_GE.CompGlittertechTargeter");
                if (targeterType != null)
                {
                    setTargeterM = AccessTools.DeclaredMethod(targeterType, "SetTargeterType");
                    if (setTargeterM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncTargeterType)).CancelIfAnyArgNull();
                        h.Patch(setTargeterM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreSetTargeterType)));
                        patched++;
                    }
                }

                memContainerType = AccessTools.TypeByName("USH_GE.CompMemoryCellContainer");
                if (memContainerType != null)
                {
                    memContEjectM = AccessTools.DeclaredMethod(memContainerType, "EjectContent");
                    if (memContEjectM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncMemContEject)).CancelIfAnyArgNull();
                        h.Patch(memContEjectM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreMemContEject)));
                        patched++;
                    }
                }

                neuroclearType = AccessTools.TypeByName("USH_GE.CompNeuroclearConsole");
                if (neuroclearType != null)
                {
                    neuroAutoUseF = AccessTools.Field(neuroclearType, "_autoUse");
                    var getGiz = AccessTools.DeclaredMethod(neuroclearType, "CompGetGizmosExtra");
                    if (neuroAutoUseF != null && getGiz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncNeuroclearAutoUse)).CancelIfAnyArgNull();
                        h.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PostNeuroclearGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                overclockType = AccessTools.TypeByName("USH_GE.CompOverclock");
                if (overclockType != null)
                {
                    ocEjectM = AccessTools.DeclaredMethod(overclockType, "EjectContent");
                    if (ocEjectM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncOverclockEject)).CancelIfAnyArgNull();
                        h.Patch(ocEjectM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreOverclockEject)));
                        patched++;
                    }
                }

                memProjType = AccessTools.TypeByName("USH_GE.Hediff_MemoryProjector");
                if (memProjType != null)
                {
                    memProjEjectM = AccessTools.DeclaredMethod(memProjType, "EjectContent");
                    if (memProjEjectM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncMemProjEject)).CancelIfAnyArgNull();
                        h.Patch(memProjEjectM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreMemProjEject)));
                        patched++;
                    }
                }

                memCellType = AccessTools.TypeByName("USH_GE.MemoryCell");
                if (memCellType != null)
                {
                    eraseMemM = AccessTools.DeclaredMethod(memCellType, "EraseMemory");
                    if (eraseMemM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_GlittertechExpansion), nameof(SyncEraseMemory)).CancelIfAnyArgNull();
                        h.Patch(eraseMemM, prefix: new HarmonyMethod(typeof(AuditT2_GlittertechExpansion), nameof(PreEraseMemory)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Glittertech Expansion", $"synced {patched} UI->Sim hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Glittertech Expansion", "setup", e);
            }
        }

        private static bool PreTeleport(ThingComp __instance, Pawn toTel, bool preventNegativeEffects)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || toTel == null) return true;
            SyncTelepadTeleport(__instance, toTel, preventNegativeEffects);
            return false;
        }
        private static void SyncTelepadTeleport(ThingComp comp, Pawn toTel, bool preventNeg)
        {
            if (comp != null && toTel != null && telepadType.IsInstanceOfType(comp))
                teleportM.Invoke(comp, new object[] { toTel, preventNeg });
        }

        private static bool PreTryGiveComa(ThingComp __instance, Pawn p, float distance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || p == null) return true;
            SyncTelepadComa(__instance, p, distance);
            return false;
        }
        private static void SyncTelepadComa(ThingComp comp, Pawn p, float distance)
        {
            if (comp != null && p != null && telepadType.IsInstanceOfType(comp))
                tryGiveComaM.Invoke(comp, new object[] { p, distance });
        }

        private static void PostTeleportAllGizmo(ThingComp __instance, Command_Action __result)
        {
            if (__result?.action == null) return;
            var comp = __instance;
            var orig = __result.action;
            __result.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                var before = teleportSeqF.GetValue(comp);
                orig();
                var after = teleportSeqF.GetValue(comp) as List<Pawn>;
                teleportSeqF.SetValue(comp, before);
                if (after != null && after.Count > 0)
                    SyncTelepadTeleportAll(comp, new List<Pawn>(after));
            };
        }
        private static void SyncTelepadTeleportAll(ThingComp comp, List<Pawn> pawns)
        {
            if (comp != null && pawns != null && telepadType.IsInstanceOfType(comp))
                teleportSeqF.SetValue(comp, new List<Pawn>(pawns));
        }

        private static bool PreBiocoderEject(Thing __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncBiocoderEject(__instance);
            return false;
        }
        private static void SyncBiocoderEject(Thing b)
        {
            if (b != null && biocoderType.IsInstanceOfType(b)) biocoderEjectM.Invoke(b, null);
        }

        private static bool PreSetTargeterType(ThingComp __instance, object targeterType)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || targeterType == null) return true;
            SyncTargeterType(__instance, Convert.ToInt32(targeterType));
            return false;
        }
        private static void SyncTargeterType(ThingComp comp, int typeInt)
        {
            if (comp == null || !targeterType.IsInstanceOfType(comp)) return;
            var pType = setTargeterM.GetParameters()[0].ParameterType;
            setTargeterM.Invoke(comp, new[] { Enum.ToObject(pType, typeInt) });
        }

        private static bool PreMemContEject(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncMemContEject(__instance);
            return false;
        }
        private static void SyncMemContEject(ThingComp comp)
        {
            if (comp != null && memContainerType.IsInstanceOfType(comp)) memContEjectM.Invoke(comp, null);
        }

        private static IEnumerable<Gizmo> PostNeuroclearGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null)
                {
                    var comp = __instance;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncNeuroclearAutoUse(comp, !(bool)neuroAutoUseF.GetValue(comp));
                    };
                }
                yield return g;
            }
        }
        private static void SyncNeuroclearAutoUse(ThingComp comp, bool val)
        {
            if (comp != null && neuroclearType.IsInstanceOfType(comp)) neuroAutoUseF.SetValue(comp, val);
        }

        private static bool PreOverclockEject(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncOverclockEject(__instance);
            return false;
        }
        private static void SyncOverclockEject(ThingComp comp)
        {
            if (comp != null && overclockType.IsInstanceOfType(comp)) ocEjectM.Invoke(comp, null);
        }

        private static bool PreMemProjEject(Hediff __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance?.pawn == null) return true;
            SyncMemProjEject(__instance.pawn, __instance.loadID);
            return false;
        }
        private static void SyncMemProjEject(Pawn pawn, int loadId)
        {
            var h = Track2UiLog.FindHediffByLoadId(pawn, loadId);
            if (h != null && memProjType.IsInstanceOfType(h)) memProjEjectM.Invoke(h, null);
        }

        private static bool PreEraseMemory(Thing __instance, bool autoSelect, ref Thing __result)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncEraseMemory(__instance);
            __result = null;
            return false;
        }
        private static void SyncEraseMemory(Thing cell)
        {
            if (cell != null && !cell.Destroyed && memCellType.IsInstanceOfType(cell))
                eraseMemM.Invoke(cell, new object[] { false });
        }
    }

    // =========================================================================
    // 7c. Ushanka's Luciferium Expansion (ushanka.luciferiumexpansion)
    // Fixes: CompLuciferiumPump.BeginCorpseTargeting (_selectedCorpse).
    // =========================================================================
    [MpCompatFor("ushanka.luciferiumexpansion")]
    public class AuditT2_LuciferiumExpansion
    {
        private static Type pumpType;
        private static FieldInfo selectedCorpseF;
        private static MethodInfo isCorpseValidM, corpseParamsM;

        public AuditT2_LuciferiumExpansion(ModContentPack mod)
        {
            try
            {
                pumpType = AccessTools.TypeByName("LuciferiumExpansion.CompLuciferiumPump");
                if (pumpType == null)
                {
                    Track2UiLog.Warn("Luciferium Expansion", "CompLuciferiumPump not found, skipping");
                    return;
                }
                selectedCorpseF = AccessTools.Field(pumpType, "_selectedCorpse");
                isCorpseValidM = AccessTools.DeclaredMethod(pumpType, "IsCorpseValid");
                corpseParamsM = AccessTools.DeclaredMethod(pumpType, "CorpseTargetingParameters");
                var beginM = AccessTools.DeclaredMethod(pumpType, "BeginCorpseTargeting");
                if (beginM == null || selectedCorpseF == null || isCorpseValidM == null || corpseParamsM == null)
                {
                    Track2UiLog.Warn("Luciferium Expansion", "CompLuciferiumPump members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_LuciferiumExpansion), nameof(SyncSelectCorpse)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(beginM, prefix: new HarmonyMethod(typeof(AuditT2_LuciferiumExpansion), nameof(PreBeginCorpseTargeting)));
                Track2UiLog.Ok("Luciferium Expansion", "CompLuciferiumPump corpse selection synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Luciferium Expansion", "setup", e);
            }
        }

        private static bool PreBeginCorpseTargeting(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null) return true;
            var tp = corpseParamsM.Invoke(__instance, null) as TargetingParameters;
            if (tp == null) return true;
            var comp = __instance;
            Find.Targeter.BeginTargeting(tp, (LocalTargetInfo t) =>
            {
                if (t.Thing is Corpse c && (bool)isCorpseValidM.Invoke(comp, new object[] { c }))
                    SyncSelectCorpse(comp, c);
            });
            return false;
        }

        private static void SyncSelectCorpse(ThingComp comp, Thing corpseThing)
        {
            if (comp == null || !pumpType.IsInstanceOfType(comp) || corpseThing is not Corpse c) return;
            if ((bool)isCorpseValidM.Invoke(comp, new object[] { c }))
                selectedCorpseF.SetValue(comp, c);
        }
    }

    // =========================================================================
    // 8a. VOE Additional Outposts (mrhydralisk.voeadditionaloutposts)
    // Fixes: Outpost_ChooseResultFloat, Outpost_Ranch, Outpost_Church,
    // Outpost_Prison, Outpost_Border_Post, Outpost_Embassy,
    // Outpost_Mercenary_Camp, Outpost_Bank & WITab_Outpost_Bank.
    // =========================================================================
    [MpCompatFor("mrhydralisk.voeadditionaloutposts")]
    public class AuditT2_VoeAdditionalOutposts
    {
        private static Type floatType, ranchType, churchType, prisonType, borderType, embassyType, mercType, bankType, bankTabType;
        private static MethodInfo addAnimalM, stopSilverM, stopGoldM, startSilverM, startGoldM, addSilverM, addGoldM, remSilverM, remGoldM;
        private static FieldInfo floatChoiceF, churchIdeoF, churchMpF, prisonTypeF, prisonRecMpF, prisonEnsMpF;
        private static FieldInfo borderTypeF, embassyFactionF, mercRiskF;
        private static FieldInfo bankSilverMpF, bankGoldMpF, bankSilverDurF, bankGoldDurF, bankSilverRepF, bankGoldRepF;
        private static PropertyInfo bankTabSelBankProp;

        private sealed class BankTabSnap
        {
            public WorldObject bank;
            public MapParent sMp, gMp;
            public int sDur, gDur;
            public bool sRep, gRep;
            public int winCountBefore;
        }

        public AuditT2_VoeAdditionalOutposts(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                floatType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_ChooseResultFloat");
                ranchType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_Ranch");
                churchType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_Church");
                prisonType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_Prison");
                borderType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_Border_Post");
                embassyType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_Embassy");
                mercType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_Mercenary_Camp");
                bankType = AccessTools.TypeByName("VOEAdditionalOutposts.Outpost_Bank");
                bankTabType = AccessTools.TypeByName("VOEAdditionalOutposts.WITab_Outpost_Bank");

                if (ranchType != null)
                {
                    addAnimalM = AccessTools.DeclaredMethod(ranchType, "AddAnimal");
                    if (addAnimalM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncRanchAddAnimal)).CancelIfAnyArgNull();
                        h.Patch(addAnimalM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreRanchAddAnimal)));
                        patched++;
                    }
                }

                if (bankType != null)
                {
                    stopSilverM = AccessTools.DeclaredMethod(bankType, "StopSilverDeposit");
                    stopGoldM = AccessTools.DeclaredMethod(bankType, "StopGoldDeposit");
                    startSilverM = AccessTools.DeclaredMethod(bankType, "StartSilverDeposit", Type.EmptyTypes);
                    startGoldM = AccessTools.DeclaredMethod(bankType, "StartGoldDeposit", Type.EmptyTypes);
                    addSilverM = AccessTools.DeclaredMethod(bankType, "AddSilver", new[] { typeof(int) });
                    addGoldM = AccessTools.DeclaredMethod(bankType, "AddGold", new[] { typeof(int) });
                    remSilverM = AccessTools.DeclaredMethod(bankType, "RemoveSilver", new[] { typeof(int) });
                    remGoldM = AccessTools.DeclaredMethod(bankType, "RemoveGold", new[] { typeof(int) });
                    bankSilverMpF = AccessTools.Field(bankType, "SilverMP");
                    bankGoldMpF = AccessTools.Field(bankType, "GoldMP");
                    bankSilverDurF = AccessTools.Field(bankType, "choiceSilverDuration");
                    bankGoldDurF = AccessTools.Field(bankType, "choiceGoldDuration");
                    bankSilverRepF = AccessTools.Field(bankType, "SilverDepositRepeat");
                    bankGoldRepF = AccessTools.Field(bankType, "GoldDepositRepeat");

                    int bankMethodsPatched = 0;
                    if (stopSilverM != null || stopGoldM != null || startSilverM != null || startGoldM != null || addSilverM != null || addGoldM != null || remSilverM != null || remGoldM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncBankAction)).CancelIfAnyArgNull();
                        if (stopSilverM != null) { h.Patch(stopSilverM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreStopSilver))); bankMethodsPatched++; }
                        if (stopGoldM != null) { h.Patch(stopGoldM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreStopGold))); bankMethodsPatched++; }
                        if (startSilverM != null) { h.Patch(startSilverM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreStartSilver))); bankMethodsPatched++; }
                        if (startGoldM != null) { h.Patch(startGoldM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreStartGold))); bankMethodsPatched++; }
                        if (addSilverM != null) { h.Patch(addSilverM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreAddSilver))); bankMethodsPatched++; }
                        if (addGoldM != null) { h.Patch(addGoldM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreAddGold))); bankMethodsPatched++; }
                        if (remSilverM != null) { h.Patch(remSilverM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreRemSilver))); bankMethodsPatched++; }
                        if (remGoldM != null) { h.Patch(remGoldM, prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreRemGold))); bankMethodsPatched++; }
                    }
                    if (bankMethodsPatched > 0)
                        patched++;
                    else
                        Track2UiLog.Warn("VOE Additional Outposts", "Outpost_Bank action methods not found (0/6 patched)");

                    if (bankTabType != null && bankSilverMpF != null && bankGoldMpF != null && bankSilverDurF != null && bankGoldDurF != null && bankSilverRepF != null && bankGoldRepF != null)
                    {
                        bankTabSelBankProp = AccessTools.Property(bankTabType, "SelBank");
                        var doRowsM = AccessTools.DeclaredMethod(bankTabType, "DoRows") ?? AccessTools.DeclaredMethod(bankTabType, "FillTab");
                        if (doRowsM != null && bankTabSelBankProp != null)
                        {
                            MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncBankFields));
                            h.Patch(doRowsM,
                                prefix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PreBankTab)),
                                finalizer: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(FinalBankTab)));
                            patched++;
                        }
                    }
                }

                // Gizmo choice syncs across the 6 specialized outposts
                if (floatType != null)
                {
                    floatChoiceF = AccessTools.Field(floatType, "choice");
                    var gz = AccessTools.DeclaredMethod(floatType, "GetGizmos");
                    if (floatChoiceF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncOutpostFloatChoice));
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PostFloatGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (churchType != null)
                {
                    churchIdeoF = AccessTools.Field(churchType, "ChooseIdeologyCached");
                    churchMpF = AccessTools.Field(churchType, "ConversionMP");
                    var gz = AccessTools.DeclaredMethod(churchType, "GetGizmos");
                    if (churchIdeoF != null && churchMpF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncOutpostChurch));
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PostChurchGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (prisonType != null)
                {
                    prisonTypeF = AccessTools.Field(prisonType, "choiceType");
                    prisonRecMpF = AccessTools.Field(prisonType, "RecruitMP");
                    prisonEnsMpF = AccessTools.Field(prisonType, "EnslaveMP");
                    var gz = AccessTools.DeclaredMethod(prisonType, "GetGizmos");
                    if (prisonTypeF != null && prisonRecMpF != null && prisonEnsMpF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncOutpostPrison));
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PostPrisonGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (borderType != null)
                {
                    borderTypeF = AccessTools.Field(borderType, "choiceType");
                    var gz = AccessTools.DeclaredMethod(borderType, "GetGizmos");
                    if (borderTypeF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncOutpostBorder));
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PostBorderGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (embassyType != null)
                {
                    embassyFactionF = AccessTools.Field(embassyType, "choiceFaction");
                    var gz = AccessTools.DeclaredMethod(embassyType, "GetGizmos");
                    if (embassyFactionF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncOutpostEmbassy));
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PostEmbassyGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (mercType != null)
                {
                    mercRiskF = AccessTools.Field(mercType, "choiceRisk");
                    var gz = AccessTools.DeclaredMethod(mercType, "GetGizmos");
                    if (mercRiskF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(SyncOutpostMerc));
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VoeAdditionalOutposts), nameof(PostMercGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                Track2UiLog.Ok("VOE Additional Outposts", $"synced {patched} outpost/bank hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VOE Additional Outposts", "setup", e);
            }
        }

        private static void WrapGizmoFloatMenu(Command_Action cmd, Action<Action> wrapOption)
        {
            var orig = cmd.action;
            cmd.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                int beforeWin = Find.WindowStack?.Windows?.Count ?? 0;
                orig();
                var windows = Find.WindowStack?.Windows;
                if (windows != null && windows.Count > beforeWin && windows[windows.Count - 1] is FloatMenu menu && menu.options != null)
                {
                    for (int i = 0; i < menu.options.Count; i++)
                    {
                        var opt = menu.options[i];
                        if (opt?.action == null) continue;
                        var origOpt = opt.action;
                        opt.action = () =>
                        {
                            if (!Track2UiLog.ShouldSyncDirect()) { origOpt(); return; }
                            wrapOption(origOpt);
                        };
                    }
                }
            };
        }

        private static bool PreRanchAddAnimal(WorldObject __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncRanchAddAnimal(__instance);
            return false;
        }
        private static void SyncRanchAddAnimal(WorldObject wo)
        {
            if (wo != null && ranchType.IsInstanceOfType(wo)) addAnimalM.Invoke(wo, null);
        }

        private static bool PreStopSilver(WorldObject __instance) => InterceptBank(__instance, 0, 0);
        private static bool PreStopGold(WorldObject __instance) => InterceptBank(__instance, 1, 0);
        private static bool PreAddSilver(WorldObject __instance, int amount) => InterceptBank(__instance, 2, amount);
        private static bool PreAddGold(WorldObject __instance, int amount) => InterceptBank(__instance, 3, amount);
        private static bool PreRemSilver(WorldObject __instance, int amount) => InterceptBank(__instance, 4, amount);
        private static bool PreRemGold(WorldObject __instance, int amount) => InterceptBank(__instance, 5, amount);
        private static bool PreStartSilver(WorldObject __instance) => InterceptBank(__instance, 6, 0);
        private static bool PreStartGold(WorldObject __instance) => InterceptBank(__instance, 7, 0);

        private static bool InterceptBank(WorldObject wo, int kind, int amount)
        {
            if (!Track2UiLog.ShouldSyncUi() || wo == null) return true;
            SyncBankAction(wo, kind, amount);
            return false;
        }
        private static void SyncBankAction(WorldObject wo, int kind, int amount)
        {
            if (wo == null || !bankType.IsInstanceOfType(wo) || wo.Faction != Faction.OfPlayer) return;
            switch (kind)
            {
                case 0: stopSilverM?.Invoke(wo, null); break;
                case 1: stopGoldM?.Invoke(wo, null); break;
                case 2: addSilverM?.Invoke(wo, new object[] { amount }); break;
                case 3: addGoldM?.Invoke(wo, new object[] { amount }); break;
                case 4: remSilverM?.Invoke(wo, new object[] { amount }); break;
                case 5: remGoldM?.Invoke(wo, new object[] { amount }); break;
                case 6: startSilverM?.Invoke(wo, null); break;
                case 7: startGoldM?.Invoke(wo, null); break;
            }
        }

        private static void PreBankTab(object __instance, out BankTabSnap __state)
        {
            __state = null;
            if (!Track2UiLog.ShouldSyncDirect()) return;
            var bank = bankTabSelBankProp.GetValue(__instance) as WorldObject;
            if (bank == null) return;
            __state = new BankTabSnap
            {
                bank = bank,
                sMp = bankSilverMpF.GetValue(bank) as MapParent,
                gMp = bankGoldMpF.GetValue(bank) as MapParent,
                sDur = (int)bankSilverDurF.GetValue(bank),
                gDur = (int)bankGoldDurF.GetValue(bank),
                sRep = (bool)bankSilverRepF.GetValue(bank),
                gRep = (bool)bankGoldRepF.GetValue(bank),
                winCountBefore = Find.WindowStack?.Windows?.Count ?? 0
            };
        }

        private static void FinalBankTab(BankTabSnap __state)
        {
            if (__state == null) return;
            var b = __state.bank;
            var sMp = bankSilverMpF.GetValue(b) as MapParent;
            var gMp = bankGoldMpF.GetValue(b) as MapParent;
            int sDur = (int)bankSilverDurF.GetValue(b);
            int gDur = (int)bankGoldDurF.GetValue(b);
            bool sRep = (bool)bankSilverRepF.GetValue(b);
            bool gRep = (bool)bankGoldRepF.GetValue(b);
            if (sMp != __state.sMp || gMp != __state.gMp || sDur != __state.sDur || gDur != __state.gDur || sRep != __state.sRep || gRep != __state.gRep)
            {
                bankSilverMpF.SetValue(b, __state.sMp);
                bankGoldMpF.SetValue(b, __state.gMp);
                bankSilverDurF.SetValue(b, __state.sDur);
                bankGoldDurF.SetValue(b, __state.gDur);
                bankSilverRepF.SetValue(b, __state.sRep);
                bankGoldRepF.SetValue(b, __state.gRep);
                SyncBankFields(b, sMp, gMp, sDur, gDur, sRep, gRep);
            }

            // Wrap FloatMenu options pushed during DoRows (SilverMP, GoldMP, choiceSilverDuration, choiceGoldDuration)
            var windows = Find.WindowStack?.Windows;
            if (windows != null && windows.Count > __state.winCountBefore && windows[windows.Count - 1] is FloatMenu menu && menu.options != null)
            {
                for (int i = 0; i < menu.options.Count; i++)
                {
                    var opt = menu.options[i];
                    if (opt?.action == null) continue;
                    var origOpt = opt.action;
                    opt.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { origOpt(); return; }
                        var bSMp = bankSilverMpF.GetValue(b) as MapParent;
                        var bGMp = bankGoldMpF.GetValue(b) as MapParent;
                        int bSDur = (int)bankSilverDurF.GetValue(b);
                        int bGDur = (int)bankGoldDurF.GetValue(b);
                        bool bSRep = (bool)bankSilverRepF.GetValue(b);
                        bool bGRep = (bool)bankGoldRepF.GetValue(b);
                        origOpt();
                        var aSMp = bankSilverMpF.GetValue(b) as MapParent;
                        var aGMp = bankGoldMpF.GetValue(b) as MapParent;
                        int aSDur = (int)bankSilverDurF.GetValue(b);
                        int aGDur = (int)bankGoldDurF.GetValue(b);
                        bool aSRep = (bool)bankSilverRepF.GetValue(b);
                        bool aGRep = (bool)bankGoldRepF.GetValue(b);
                        if (aSMp != bSMp || aGMp != bGMp || aSDur != bSDur || aGDur != bGDur || aSRep != bSRep || aGRep != bGRep)
                        {
                            bankSilverMpF.SetValue(b, bSMp);
                            bankGoldMpF.SetValue(b, bGMp);
                            bankSilverDurF.SetValue(b, bSDur);
                            bankGoldDurF.SetValue(b, bGDur);
                            bankSilverRepF.SetValue(b, bSRep);
                            bankGoldRepF.SetValue(b, bGRep);
                            SyncBankFields(b, aSMp, aGMp, aSDur, aGDur, aSRep, aGRep);
                        }
                    };
                }
            }
        }

        private static void SyncBankFields(WorldObject bank, WorldObject sMp, WorldObject gMp, int sDur, int gDur, bool sRep, bool gRep)
        {
            if (bank == null || !bankType.IsInstanceOfType(bank) || bank.Faction != Faction.OfPlayer) return;
            if (sMp != null && sMp.Faction != bank.Faction) return;
            if (gMp != null && gMp.Faction != bank.Faction) return;
            bankSilverMpF.SetValue(bank, sMp as MapParent);
            bankGoldMpF.SetValue(bank, gMp as MapParent);
            bankSilverDurF.SetValue(bank, sDur);
            bankGoldDurF.SetValue(bank, gDur);
            bankSilverRepF.SetValue(bank, sRep);
            bankGoldRepF.SetValue(bank, gRep);
        }

        private static IEnumerable<Gizmo> PostFloatGizmos(IEnumerable<Gizmo> __result, WorldObject __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var wo = __instance;
                    WrapGizmoFloatMenu(cmd, origOpt =>
                    {
                        var before = floatChoiceF.GetValue(wo) as ThingDef;
                        origOpt();
                        var after = floatChoiceF.GetValue(wo) as ThingDef;
                        if (after != before)
                        {
                            floatChoiceF.SetValue(wo, before);
                            SyncOutpostFloatChoice(wo, after);
                        }
                    });
                }
                yield return g;
            }
        }
        private static void SyncOutpostFloatChoice(WorldObject wo, ThingDef def)
        {
            if (wo != null && floatType.IsInstanceOfType(wo)) floatChoiceF.SetValue(wo, def);
        }

        private static IEnumerable<Gizmo> PostChurchGizmos(IEnumerable<Gizmo> __result, WorldObject __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var wo = __instance;
                    WrapGizmoFloatMenu(cmd, origOpt =>
                    {
                        var bIdeo = churchIdeoF.GetValue(wo) as Ideo;
                        var bMp = churchMpF.GetValue(wo) as MapParent;
                        origOpt();
                        var aIdeo = churchIdeoF.GetValue(wo) as Ideo;
                        var aMp = churchMpF.GetValue(wo) as MapParent;
                        if (aIdeo != bIdeo || aMp != bMp)
                        {
                            churchIdeoF.SetValue(wo, bIdeo);
                            churchMpF.SetValue(wo, bMp);
                            SyncOutpostChurch(wo, aIdeo?.id ?? -1, aMp);
                        }
                    });
                }
                yield return g;
            }
        }
        private static void SyncOutpostChurch(WorldObject wo, int ideoId, WorldObject mp)
        {
            if (wo == null || !churchType.IsInstanceOfType(wo)) return;
            var ideo = ideoId < 0 ? null : Find.IdeoManager?.IdeosListForReading?.FirstOrDefault(x => x.id == ideoId);
            churchIdeoF.SetValue(wo, ideo);
            churchMpF.SetValue(wo, mp as MapParent);
        }

        private static IEnumerable<Gizmo> PostPrisonGizmos(IEnumerable<Gizmo> __result, WorldObject __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var wo = __instance;
                    WrapGizmoFloatMenu(cmd, origOpt =>
                    {
                        var bType = prisonTypeF.GetValue(wo) as string;
                        var bRec = prisonRecMpF.GetValue(wo) as MapParent;
                        var bEns = prisonEnsMpF.GetValue(wo) as MapParent;
                        origOpt();
                        var aType = prisonTypeF.GetValue(wo) as string;
                        var aRec = prisonRecMpF.GetValue(wo) as MapParent;
                        var aEns = prisonEnsMpF.GetValue(wo) as MapParent;
                        if (aType != bType || aRec != bRec || aEns != bEns)
                        {
                            prisonTypeF.SetValue(wo, bType);
                            prisonRecMpF.SetValue(wo, bRec);
                            prisonEnsMpF.SetValue(wo, bEns);
                            SyncOutpostPrison(wo, aType ?? "", aRec, aEns);
                        }
                    });
                }
                yield return g;
            }
        }
        private static void SyncOutpostPrison(WorldObject wo, string choiceType, WorldObject recMp, WorldObject ensMp)
        {
            if (wo == null || !prisonType.IsInstanceOfType(wo)) return;
            prisonTypeF.SetValue(wo, choiceType);
            prisonRecMpF.SetValue(wo, recMp as MapParent);
            prisonEnsMpF.SetValue(wo, ensMp as MapParent);
        }

        private static IEnumerable<Gizmo> PostBorderGizmos(IEnumerable<Gizmo> __result, WorldObject __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var wo = __instance;
                    WrapGizmoFloatMenu(cmd, origOpt =>
                    {
                        var bType = borderTypeF.GetValue(wo) as string;
                        origOpt();
                        var aType = borderTypeF.GetValue(wo) as string;
                        if (aType != bType)
                        {
                            borderTypeF.SetValue(wo, bType);
                            SyncOutpostBorder(wo, aType ?? "");
                        }
                    });
                }
                yield return g;
            }
        }
        private static void SyncOutpostBorder(WorldObject wo, string choiceType)
        {
            if (wo != null && borderType.IsInstanceOfType(wo)) borderTypeF.SetValue(wo, choiceType);
        }

        private static IEnumerable<Gizmo> PostEmbassyGizmos(IEnumerable<Gizmo> __result, WorldObject __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var wo = __instance;
                    WrapGizmoFloatMenu(cmd, origOpt =>
                    {
                        var bFac = embassyFactionF.GetValue(wo) as Faction;
                        origOpt();
                        var aFac = embassyFactionF.GetValue(wo) as Faction;
                        if (aFac != bFac)
                        {
                            embassyFactionF.SetValue(wo, bFac);
                            SyncOutpostEmbassy(wo, aFac);
                        }
                    });
                }
                yield return g;
            }
        }
        private static void SyncOutpostEmbassy(WorldObject wo, Faction fac)
        {
            if (wo != null && embassyType.IsInstanceOfType(wo)) embassyFactionF.SetValue(wo, fac);
        }

        private static IEnumerable<Gizmo> PostMercGizmos(IEnumerable<Gizmo> __result, WorldObject __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var wo = __instance;
                    WrapGizmoFloatMenu(cmd, origOpt =>
                    {
                        int bRisk = (int)mercRiskF.GetValue(wo);
                        origOpt();
                        int aRisk = (int)mercRiskF.GetValue(wo);
                        if (aRisk != bRisk)
                        {
                            mercRiskF.SetValue(wo, bRisk);
                            SyncOutpostMerc(wo, aRisk);
                        }
                    });
                }
                yield return g;
            }
        }
        private static void SyncOutpostMerc(WorldObject wo, int risk)
        {
            if (wo != null && mercType.IsInstanceOfType(wo)) mercRiskF.SetValue(wo, risk);
        }
    }

    // =========================================================================
    // 8b. VOE Power Grid (mrhydralisk.voepowergrid)
    // Fixes: CompPowerGridOutlet connect/disconnect, Outpost_PowerGrid
    // ConstructStart / DeconstructStart.
    // =========================================================================
    [MpCompatFor("mrhydralisk.voepowergrid")]
    public class AuditT2_VoePowerGrid
    {
        private static Type outletType, gridType, modType;
        private static FieldInfo outpostGridF, powerLossF, settingsF, lossPerTilesF;
        private static MethodInfo disconnectM, setNewOutletM, constructStartM, deconstructStartM, updatePowerM;

        public AuditT2_VoePowerGrid(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                outletType = AccessTools.TypeByName("VOEPowerGrid.CompPowerGridOutlet");
                gridType = AccessTools.TypeByName("VOEPowerGrid.Outpost_PowerGrid");
                modType = AccessTools.TypeByName("VOEPowerGrid.VOEPowerGrid_Mod");

                if (outletType != null && gridType != null)
                {
                    outpostGridF = AccessTools.Field(outletType, "outpostPowerGrid");
                    powerLossF = AccessTools.Field(outletType, "powerLossDueToRange");
                    disconnectM = AccessTools.DeclaredMethod(outletType, "Disconnect");
                    updatePowerM = AccessTools.Method(outletType, "UpdateDesiredPowerOutput");
                    setNewOutletM = AccessTools.DeclaredMethod(gridType, "SetNewOutlet");
                    settingsF = modType == null ? null : AccessTools.Field(modType, "Settings");
                    lossPerTilesF = settingsF == null ? null : AccessTools.Field(settingsF.FieldType, "PowerLossPerTiles");

                    if (disconnectM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoePowerGrid), nameof(SyncOutletDisconnect)).CancelIfAnyArgNull();
                        h.Patch(disconnectM, prefix: new HarmonyMethod(typeof(AuditT2_VoePowerGrid), nameof(PreOutletDisconnect)));
                        patched++;
                    }
                    var getGiz = AccessTools.DeclaredMethod(outletType, "CompGetGizmosExtra");
                    if (getGiz != null && outpostGridF != null && powerLossF != null && setNewOutletM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoePowerGrid), nameof(SyncOutletConnect)).CancelIfAnyArgNull();
                        h.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_VoePowerGrid), nameof(PostOutletGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (gridType != null)
                {
                    constructStartM = AccessTools.DeclaredMethod(gridType, "ConstructStart", new[] { typeof(ThingDef) });
                    deconstructStartM = AccessTools.DeclaredMethod(gridType, "DeconstructStart", new[] { typeof(ThingDef) });
                    if (constructStartM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoePowerGrid), nameof(SyncConstructStart)).CancelIfAnyArgNull();
                        h.Patch(constructStartM, prefix: new HarmonyMethod(typeof(AuditT2_VoePowerGrid), nameof(PreConstructStart)));
                        patched++;
                    }
                    if (deconstructStartM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VoePowerGrid), nameof(SyncDeconstructStart)).CancelIfAnyArgNull();
                        h.Patch(deconstructStartM, prefix: new HarmonyMethod(typeof(AuditT2_VoePowerGrid), nameof(PreDeconstructStart)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("VOE Power Grid", $"synced {patched} outlet/grid hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VOE Power Grid", "setup", e);
            }
        }

        private static bool PreOutletDisconnect(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncOutletDisconnect(__instance);
            return false;
        }
        private static void SyncOutletDisconnect(ThingComp comp)
        {
            if (comp != null && outletType.IsInstanceOfType(comp)) disconnectM.Invoke(comp, null);
        }

        private static IEnumerable<Gizmo> PostOutletGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var comp = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        int beforeWin = Find.WindowStack?.Windows?.Count ?? 0;
                        orig();
                        var windows = Find.WindowStack?.Windows;
                        if (windows != null && windows.Count > beforeWin && windows[windows.Count - 1] is FloatMenu menu && menu.options != null)
                        {
                            for (int i = 0; i < menu.options.Count; i++)
                            {
                                var opt = menu.options[i];
                                if (opt?.action == null) continue;
                                var origOpt = opt.action;
                                opt.action = () =>
                                {
                                    if (!Track2UiLog.ShouldSyncDirect()) { origOpt(); return; }
                                    var beforeGrid = outpostGridF.GetValue(comp) as WorldObject;
                                    float beforeLoss = (float)powerLossF.GetValue(comp);
                                    origOpt();
                                    var afterGrid = outpostGridF.GetValue(comp) as WorldObject;
                                    if (afterGrid != beforeGrid && afterGrid != null)
                                    {
                                        // Revert local connect (Disconnect is already intercepted by PreOutletDisconnect)
                                        setNewOutletM.Invoke(afterGrid, new object[] { null });
                                        outpostGridF.SetValue(comp, beforeGrid);
                                        powerLossF.SetValue(comp, beforeLoss);
                                        if (beforeGrid != null) setNewOutletM.Invoke(beforeGrid, new object[] { comp.parent });
                                        int lossPerTiles = 0;
                                        var settingsObj = settingsF?.GetValue(null);
                                        if (settingsObj != null && lossPerTilesF != null)
                                            lossPerTiles = (int)lossPerTilesF.GetValue(settingsObj);
                                        SyncOutletConnect(comp, afterGrid, lossPerTiles);
                                    }
                                };
                            }
                        }
                    };
                }
                yield return g;
            }
        }

        // B30: Pass lossPerTiles directly as a sync argument instead of reading local settings inside the synced body.
        private static void SyncOutletConnect(ThingComp comp, WorldObject gridObj, int lossPerTiles)
        {
            if (comp == null || gridObj == null || !outletType.IsInstanceOfType(comp) || !gridType.IsInstanceOfType(gridObj))
                return;
            if (comp.parent == null || comp.parent.Faction != Faction.OfPlayer || gridObj.Faction != comp.parent.Faction)
                return;
            var oldGrid = outpostGridF.GetValue(comp);
            if (oldGrid != null) setNewOutletM.Invoke(oldGrid, new object[] { null });
            outpostGridF.SetValue(comp, gridObj);
            float loss = 0f;
            if (lossPerTiles > 0 && comp.parent != null)
            {
                int dist = Find.WorldGrid.TraversalDistanceBetween(comp.parent.Tile, gridObj.Tile, true, int.MaxValue, false);
                loss = Mathf.Min(1f, Mathf.Max(0f, ((float)dist / lossPerTiles - 1f) / 100f));
            }
            powerLossF.SetValue(comp, loss);
            setNewOutletM.Invoke(gridObj, new object[] { comp.parent });
            updatePowerM?.Invoke(comp, null);
        }

        private static bool PreConstructStart(WorldObject __instance, ThingDef building)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || building == null) return true;
            SyncConstructStart(__instance, building);
            return false;
        }
        private static void SyncConstructStart(WorldObject wo, ThingDef def)
        {
            if (wo != null && def != null && gridType.IsInstanceOfType(wo) && wo.Faction == Faction.OfPlayer) constructStartM.Invoke(wo, new object[] { def });
        }

        private static bool PreDeconstructStart(WorldObject __instance, ThingDef building)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || building == null) return true;
            SyncDeconstructStart(__instance, building);
            return false;
        }
        private static void SyncDeconstructStart(WorldObject wo, ThingDef def)
        {
            if (wo != null && def != null && gridType.IsInstanceOfType(wo)) deconstructStartM.Invoke(wo, new object[] { def });
        }
    }

    // =========================================================================
    // 9a. ReSplice Core (resplice.xotr.core)
    // Fixes: Building_GeneCentrifuge (SelectGenepackToProcess, SelectGenepacksToCombine,
    // Cancel), Building_XenogermDuplicator (select xenogerm, Cancel),
    // CompArchiteRefuelable (eject designation), DarkArchiteSpike (SetTargetPawn confirm).
    // =========================================================================
    [MpCompatFor("resplice.xotr.core")]
    public class AuditT2_ReSpliceCore
    {
        private static Type centrifugeType, duplicatorType, procBaseType, architeRefuelType, spikeType;
        private static MethodInfo selProcessM, selCombineM, ejectM, jobCleanupM;
        private static FieldInfo xenoToDupF, spikeTargetPawnF;

        public AuditT2_ReSpliceCore(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                centrifugeType = AccessTools.TypeByName("ReSpliceCore.Building_GeneCentrifuge");
                duplicatorType = AccessTools.TypeByName("ReSpliceCore.Building_XenogermDuplicator");
                procBaseType = centrifugeType?.BaseType;
                architeRefuelType = AccessTools.TypeByName("ReSpliceCore.CompArchiteRefuelable");
                spikeType = AccessTools.TypeByName("ReSpliceCore.DarkArchiteSpike");

                if (procBaseType != null)
                {
                    ejectM = AccessTools.Method(procBaseType, "EjectContents");
                    jobCleanupM = AccessTools.Method(procBaseType, "JobCleanup");
                }

                if (centrifugeType != null)
                {
                    selProcessM = AccessTools.DeclaredMethod(centrifugeType, "SelectGenepackToProcess");
                    selCombineM = AccessTools.DeclaredMethod(centrifugeType, "SelectGenepacksToCombine");
                    if (selProcessM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCore), nameof(SyncCentrifugeProcess));
                        h.Patch(selProcessM, prefix: new HarmonyMethod(typeof(AuditT2_ReSpliceCore), nameof(PreCentrifugeProcess)));
                        patched++;
                    }
                    if (selCombineM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCore), nameof(SyncCentrifugeCombine));
                        h.Patch(selCombineM, prefix: new HarmonyMethod(typeof(AuditT2_ReSpliceCore), nameof(PreCentrifugeCombine)));
                        patched++;
                    }
                    var gz = AccessTools.DeclaredMethod(centrifugeType, "GetGizmos");
                    if (gz != null && ejectM != null && jobCleanupM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCore), nameof(SyncProcessorCancel)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_ReSpliceCore), nameof(PostCentrifugeGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (duplicatorType != null)
                {
                    xenoToDupF = AccessTools.Field(duplicatorType, "xenogermToDuplicate");
                    var gz = AccessTools.DeclaredMethod(duplicatorType, "GetGizmos");
                    if (gz != null && xenoToDupF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCore), nameof(SyncDuplicatorSelect));
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_ReSpliceCore), nameof(PostDuplicatorGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (architeRefuelType != null)
                {
                    var gz = AccessTools.DeclaredMethod(architeRefuelType, "CompGetGizmosExtra");
                    if (gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCore), nameof(SyncArchiteEjectDesig)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_ReSpliceCore), nameof(PostArchiteRefuelGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (spikeType != null)
                {
                    spikeTargetPawnF = AccessTools.Field(spikeType, "targetPawn");
                    var setTargetM = AccessTools.DeclaredMethod(spikeType, "SetTargetPawn", new[] { typeof(Pawn) });
                    if (setTargetM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCore), nameof(SyncDarkArchiteConfirm)).CancelIfAnyArgNull();
                        h.Patch(setTargetM, postfix: new HarmonyMethod(typeof(AuditT2_ReSpliceCore), nameof(PostSpikeSetTargetPawn)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("ReSplice Core", $"synced {patched} gene processor/spike hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("ReSplice Core", "setup", e);
            }
        }

        private static bool PreCentrifugeProcess(Thing __instance, Genepack genepack, GeneDef chosenGene)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || genepack == null) return true;
            SyncCentrifugeProcess(__instance, genepack, chosenGene);
            return false;
        }
        private static void SyncCentrifugeProcess(Thing b, Thing gp, GeneDef gene)
        {
            if (b != null && gp is Genepack pack && centrifugeType.IsInstanceOfType(b))
                selProcessM.Invoke(b, new object[] { pack, gene });
        }

        private static bool PreCentrifugeCombine(Thing __instance, Genepack first, Genepack second)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || first == null || second == null) return true;
            SyncCentrifugeCombine(__instance, first, second);
            return false;
        }
        private static void SyncCentrifugeCombine(Thing b, Thing first, Thing second)
        {
            if (b != null && first is Genepack g1 && second is Genepack g2 && centrifugeType.IsInstanceOfType(b))
                selCombineM.Invoke(b, new object[] { g1, g2 });
        }

        private static IEnumerable<Gizmo> PostCentrifugeGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && cmd.icon == TexCommand.ClearPrioritizedWork)
                {
                    var b = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncProcessorCancel(b);
                    };
                }
                yield return g;
            }
        }

        private static IEnumerable<Gizmo> PostDuplicatorGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var b = __instance;
                    var orig = cmd.action;
                    if (cmd.icon == TexCommand.ClearPrioritizedWork)
                    {
                        cmd.action = () =>
                        {
                            if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                            SyncProcessorCancel(b);
                        };
                    }
                    else
                    {
                        cmd.action = () =>
                        {
                            if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                            int beforeWin = Find.WindowStack?.Windows?.Count ?? 0;
                            orig();
                            var windows = Find.WindowStack?.Windows;
                            if (windows != null && windows.Count > beforeWin && windows[windows.Count - 1] is FloatMenu menu && menu.options != null)
                            {
                                for (int i = 0; i < menu.options.Count; i++)
                                {
                                    var opt = menu.options[i];
                                    if (opt?.action == null) continue;
                                    var origOpt = opt.action;
                                    opt.action = () =>
                                    {
                                        if (!Track2UiLog.ShouldSyncDirect()) { origOpt(); return; }
                                        var before = xenoToDupF.GetValue(b) as Thing;
                                        origOpt();
                                        var after = xenoToDupF.GetValue(b) as Thing;
                                        if (after != before)
                                        {
                                            xenoToDupF.SetValue(b, before);
                                            SyncDuplicatorSelect(b, after);
                                        }
                                    };
                                }
                            }
                        };
                    }
                }
                yield return g;
            }
        }

        private static void SyncDuplicatorSelect(Thing b, Thing xenogerm)
        {
            if (b != null && duplicatorType.IsInstanceOfType(b))
                xenoToDupF.SetValue(b, xenogerm);
        }

        private static void SyncProcessorCancel(Thing b)
        {
            if (b == null || b.Destroyed || procBaseType == null || !procBaseType.IsInstanceOfType(b)) return;
            ejectM.Invoke(b, null);
            jobCleanupM.Invoke(b, null);
        }

        private static IEnumerable<Gizmo> PostArchiteRefuelGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var parent = __instance.parent;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect() || parent == null) { orig(); return; }
                        SyncArchiteEjectDesig(parent);
                    };
                }
                yield return g;
            }
        }
        private static void SyncArchiteEjectDesig(Thing building)
        {
            if (building?.Map == null || building.Destroyed) return;
            var ejectDef = DefDatabase<DesignationDef>.GetNamedSilentFail("EjectFuel");
            if (ejectDef != null && building.Map.designationManager.DesignationOn(building, ejectDef) == null)
                building.Map.designationManager.AddDesignation(new Designation(building, ejectDef));
        }

        private static void PostSpikeSetTargetPawn(Thing __instance, Pawn newTarget)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null || newTarget == null) return;
            var windows = Find.WindowStack?.Windows;
            if (windows == null || windows.Count == 0) return;
            if (windows[windows.Count - 1] is Dialog_MessageBox box && box.buttonAAction != null)
            {
                var spike = __instance;
                var target = newTarget;
                box.buttonAAction = () => SyncDarkArchiteConfirm(spike, target);
            }
        }

        private static void SyncDarkArchiteConfirm(Thing spike, Pawn newTarget)
        {
            if (spike == null || newTarget == null || spike.Destroyed || newTarget.Destroyed || !spikeType.IsInstanceOfType(spike))
                return;
            // Re-run SetTargetPawn? No, SetTargetPawn opens the confirmation box; directly execute the confirm logic safely.
            var oldTarget = spikeTargetPawnF?.GetValue(spike) as Pawn;
            var billType = AccessTools.TypeByName("ReSpliceCore.Bill_InfuseDarkArchite");
            if (oldTarget?.BillStack != null && billType != null)
            {
                var bills = oldTarget.BillStack.Bills;
                for (int i = bills.Count - 1; i >= 0; i--)
                    if (billType.IsInstanceOfType(bills[i]))
                        oldTarget.BillStack.Delete(bills[i]);
            }
            var recipeDef = DefDatabase<RecipeDef>.GetNamedSilentFail("RS_InfuseDarkArchite");
            if (recipeDef != null && newTarget.BillStack != null)
            {
                var bill = HealthCardUtility.CreateSurgeryBill(newTarget, recipeDef, null, null, false);
                if (bill != null)
                {
                    var spikeField = AccessTools.Field(bill.GetType(), "spike") ?? AccessTools.Field(bill.GetType(), "darkArchiteSpike");
                    spikeField?.SetValue(bill, spike);
                }
            }
            spikeTargetPawnF?.SetValue(spike, newTarget);
        }
    }

    // =========================================================================
    // 9b. ReSplice Charmweavers (resplice.xotr.charmweavers)
    // Fixes: ThrallControlGroup.Assign & SetWorkMode.
    // =========================================================================
    [MpCompatFor("resplice.xotr.charmweavers")]
    public class AuditT2_ReSpliceCharmweavers
    {
        private static Type groupType, geneType, wmDefType;
        private static FieldInfo grpGeneF, geneGroupsF;
        private static MethodInfo assignM, setWorkModeM;

        public AuditT2_ReSpliceCharmweavers(ModContentPack mod)
        {
            try
            {
                groupType = AccessTools.TypeByName("ReSpliceCharmweavers.ThrallControlGroup");
                geneType = AccessTools.TypeByName("ReSpliceCharmweavers.Gene_PsychicEnthralling");
                wmDefType = AccessTools.TypeByName("ReSpliceCharmweavers.ThrallWorkModeDef");
                if (groupType == null || geneType == null)
                {
                    Track2UiLog.Warn("ReSplice Charmweavers", "ThrallControlGroup not found, skipping");
                    return;
                }

                grpGeneF = AccessTools.Field(groupType, "gene");
                geneGroupsF = AccessTools.Field(geneType, "controlGroups");
                assignM = AccessTools.DeclaredMethod(groupType, "Assign", new[] { typeof(Pawn), typeof(bool) });
                setWorkModeM = wmDefType == null ? null : AccessTools.DeclaredMethod(groupType, "SetWorkMode", new[] { wmDefType, typeof(GlobalTargetInfo), typeof(bool) });

                int patched = 0;
                if (assignM != null && grpGeneF != null && geneGroupsF != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCharmweavers), nameof(SyncThrallAssign)).CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(assignM, prefix: new HarmonyMethod(typeof(AuditT2_ReSpliceCharmweavers), nameof(PreThrallAssign)));
                    patched++;
                }
                if (setWorkModeM != null && grpGeneF != null && geneGroupsF != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_ReSpliceCharmweavers), nameof(SyncThrallWorkMode));
                    MpCompat.harmony.Patch(setWorkModeM, prefix: new HarmonyMethod(typeof(AuditT2_ReSpliceCharmweavers), nameof(PreThrallWorkMode)));
                    patched++;
                }

                Track2UiLog.Ok("ReSplice Charmweavers", $"synced {patched} ThrallControlGroup hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("ReSplice Charmweavers", "setup", e);
            }
        }

        private static bool TryGetGroupKey(object group, out Pawn master, out int idx)
        {
            master = null;
            idx = -1;
            if (group == null) return false;
            var gene = grpGeneF.GetValue(group) as Gene;
            if (gene?.pawn == null) return false;
            var list = geneGroupsF.GetValue(gene) as IList;
            if (list == null) return false;
            idx = list.IndexOf(group);
            if (idx < 0) return false;
            master = gene.pawn;
            return true;
        }

        private static object ResolveGroup(Pawn master, int idx)
        {
            if (master?.genes == null || idx < 0) return null;
            var genes = master.genes.GenesListForReading;
            for (int i = 0; i < genes.Count; i++)
            {
                if (geneType.IsInstanceOfType(genes[i]))
                {
                    var list = geneGroupsF.GetValue(genes[i]) as IList;
                    if (list != null && idx < list.Count) return list[idx];
                }
            }
            return null;
        }

        private static bool PreThrallAssign(object __instance, Pawn pawn, bool showMessages)
        {
            if (!Track2UiLog.ShouldSyncUi() || pawn == null) return true;
            if (!TryGetGroupKey(__instance, out var master, out var idx)) return true;
            SyncThrallAssign(master, idx, pawn, showMessages);
            return false;
        }
        private static void SyncThrallAssign(Pawn master, int idx, Pawn thrall, bool showMessages)
        {
            var grp = ResolveGroup(master, idx);
            if (grp != null && thrall != null && !thrall.Destroyed)
                assignM.Invoke(grp, new object[] { thrall, showMessages });
        }

        private static bool PreThrallWorkMode(object __instance, Def workMode, GlobalTargetInfo target, bool showMessages)
        {
            if (!Track2UiLog.ShouldSyncUi()) return true;
            if (!TryGetGroupKey(__instance, out var master, out var idx)) return true;
            SyncThrallWorkMode(master, idx, workMode?.defName ?? "", target.Thing, target.Cell, target.Map, target.WorldObject, showMessages);
            return false;
        }
        private static void SyncThrallWorkMode(Pawn master, int idx, string wmDefName, Thing tThing, IntVec3 tCell, Map tMap, WorldObject tWo, bool showMessages)
        {
            var grp = ResolveGroup(master, idx);
            if (grp == null) return;
            var wm = string.IsNullOrEmpty(wmDefName) ? null : GenDefDatabase.GetDefSilentFail(wmDefType, wmDefName, false);
            GlobalTargetInfo gti = tThing != null ? new GlobalTargetInfo(tThing)
                : tWo != null ? new GlobalTargetInfo(tWo)
                : (tCell.IsValid && tMap != null) ? new GlobalTargetInfo(tCell, tMap)
                : GlobalTargetInfo.Invalid;
            setWorkModeM.Invoke(grp, new object[] { wm, gti, showMessages });
        }
    }

    // =========================================================================
    // 10a. Local Flight (nuanki.localflight)
    // Fixes: CompLocalFlight launch gizmo + clear static fastLocalVehicles on load.
    // =========================================================================
    [MpCompatFor("nuanki.localflight")]
    public class AuditT2_LocalFlight
    {
        private static Type compType, speedMgrType, settingsType, freeArrivalType, landArrivalType, landingTargeterType, targetDataType, extVehiclesType;
        private static FieldInfo fastSetF, chemfuelCostF, fastFlightF;
        private static MethodInfo markFastM, beginTargetingM, isRoofRestrictedM;
        private static PropertyInfo ltInstProp, ltIsTargetingProp;

        public AuditT2_LocalFlight(ModContentPack mod)
        {
            try
            {
                compType = AccessTools.TypeByName("LocalFlight.CompLocalFlight");
                speedMgrType = AccessTools.TypeByName("LocalFlight.LocalFlightSpeedManager");
                settingsType = AccessTools.TypeByName("LocalFlight.LocalFlightSettings");
                freeArrivalType = AccessTools.TypeByName("LocalFlight.ArrivalAction_FreeLocalFlight");
                landArrivalType = AccessTools.TypeByName("Vehicles.World.ArrivalAction_LandToCell") ?? AccessTools.TypeByName("Vehicles.ArrivalAction_LandToCell");
                landingTargeterType = AccessTools.TypeByName("Vehicles.World.LandingTargeter") ?? AccessTools.TypeByName("Vehicles.LandingTargeter");
                extVehiclesType = AccessTools.TypeByName("Vehicles.Ext_Vehicles");

                int patched = 0;
                var h = MpCompat.harmony;

                if (speedMgrType != null)
                {
                    fastSetF = AccessTools.Field(speedMgrType, "fastLocalVehicles");
                    markFastM = AccessTools.DeclaredMethod(speedMgrType, "MarkFastLocal");
                    if (fastSetF != null)
                    {
                        h.Patch(AccessTools.Method(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
                            postfix: new HarmonyMethod(typeof(AuditT2_LocalFlight), nameof(PostFinalizeInit)));
                        patched++;
                    }
                }

                if (compType != null && landingTargeterType != null)
                {
                    chemfuelCostF = settingsType == null ? null : AccessTools.Field(settingsType, "chemfuelCost");
                    fastFlightF = settingsType == null ? null : AccessTools.Field(settingsType, "fastLocalFlight");
                    ltInstProp = AccessTools.Property(landingTargeterType, "Instance");
                    ltIsTargetingProp = AccessTools.Property(landingTargeterType, "IsTargeting");
                    beginTargetingM = AccessTools.Method(landingTargeterType, "BeginTargeting");
                    var vDefType = AccessTools.TypeByName("Vehicles.VehicleDef");
                    isRoofRestrictedM = (extVehiclesType == null || vDefType == null) ? null : AccessTools.Method(extVehiclesType, "IsRoofRestricted", new[] { vDefType, typeof(IntVec3), typeof(Map) });
                    var tdOpen = AccessTools.TypeByName("SmashTools.Targeting.TargetData`1")
                        ?? AccessTools.TypeByName("Vehicles.TargetData`1")
                        ?? AccessTools.TypeByName("Vehicles.World.TargetData`1");
                    targetDataType = tdOpen?.MakeGenericType(typeof(GlobalTargetInfo));

                    var getGiz = AccessTools.DeclaredMethod(compType, "CompGetGizmosExtra");
                    if (getGiz != null && beginTargetingM != null && ltInstProp != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_LocalFlight), nameof(SyncLocalFlightLaunch)).CancelIfAnyArgNull();
                        h.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_LocalFlight), nameof(PostLocalFlightGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                Track2UiLog.Ok("Local Flight", $"synced {patched} launch/cache hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Local Flight", "setup", e);
            }
        }

        private static void PostFinalizeInit()
        {
            var set = fastSetF?.GetValue(null);
            if (set != null)
                AccessTools.Method(set.GetType(), "Clear")?.Invoke(set, null);
        }

        private static IEnumerable<Gizmo> PostLocalFlightGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.parent is Pawn vehicle)
                {
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        var inst = ltInstProp.GetValue(null);
                        if (inst == null || (ltIsTargetingProp != null && (bool)ltIsTargetingProp.GetValue(inst))) return;
                        var vDef = AccessTools.Property(vehicle.GetType(), "VehicleDef")?.GetValue(vehicle);
                        Action<LocalTargetInfo, Rot4> onPicked = (target, rot) =>
                        {
                            float chemfuelCost = chemfuelCostF != null ? (float)chemfuelCostF.GetValue(null) : 0f;
                            bool fastFlight = fastFlightF != null && (bool)fastFlightF.GetValue(null);
                            SyncLocalFlightLaunch(vehicle, target.Cell, rot.AsByte, chemfuelCost, fastFlight);
                        };
                        Func<LocalTargetInfo, bool> validator = ti =>
                        {
                            if (isRoofRestrictedM == null || vDef == null) return true;
                            return !(bool)isRoofRestrictedM.Invoke(null, new object[] { vDef, ti.Cell, vehicle.Map });
                        };
                        beginTargetingM.Invoke(inst, new object[] { vehicle, vehicle.Map, onPicked, validator, null, null, null, true, false });
                    };
                }
                yield return g;
            }
        }

        // B31: Pass chemfuelCost and fastFlight directly as sync arguments instead of reading local settings inside the synced body.
        private static void SyncLocalFlightLaunch(Pawn vehicle, IntVec3 cell, byte rotByte, float chemfuelCost, bool fastFlight)
        {
            if (vehicle == null || vehicle.Destroyed || !vehicle.Spawned || vehicle.Map == null) return;
            var fuelComp = AccessTools.Property(vehicle.GetType(), "CompFueledTravel")?.GetValue(vehicle);
            if (chemfuelCost > 0f && fuelComp != null)
                AccessTools.Method(fuelComp.GetType(), "ConsumeFuel", new[] { typeof(float) })?.Invoke(fuelComp, new object[] { chemfuelCost });

            var launcherComp = AccessTools.Property(vehicle.GetType(), "CompVehicleLauncher")?.GetValue(vehicle);
            if (launcherComp == null || targetDataType == null) return;
            var td = Activator.CreateInstance(targetDataType);
            if (AccessTools.Field(targetDataType, "targets")?.GetValue(td) is IList tList)
                tList.Add(new GlobalTargetInfo(vehicle));

            var rot = new Rot4(rotByte);
            var arrType = chemfuelCost == 0f ? freeArrivalType : landArrivalType;
            object arrival = arrType == null ? null : Activator.CreateInstance(arrType, new object[] { vehicle, vehicle.Map.Parent, cell, rot });
            if (fastFlight)
                markFastM?.Invoke(null, new object[] { vehicle });

            AccessTools.Method(launcherComp.GetType(), "Launch")?.Invoke(launcherComp, new[] { td, arrival });
        }
    }

    // =========================================================================
    // 10b. Mount Passengers (font.mountpassengers)
    // Fixes: QueueBoarding, DismountPassenger, UndraftPassengerStackForPrimaryRider,
    // CancelForcedCombatTarget.
    // =========================================================================
    [MpCompatFor("font.mountpassengers")]
    public class AuditT2_MountPassengers
    {
        private static Type compType, utilType;
        private static MethodInfo queueBoardM, dismountM, undraftM, cancelTargetM;

        public AuditT2_MountPassengers(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                compType = AccessTools.TypeByName("MountPassengers.MountPassengerGameComponent");
                utilType = AccessTools.TypeByName("MountPassengers.MountPassengerUtility");

                if (compType != null)
                {
                    queueBoardM = AccessTools.DeclaredMethod(compType, "QueueBoarding", new[] { typeof(Pawn), typeof(Pawn), typeof(Pawn) });
                    dismountM = AccessTools.DeclaredMethod(compType, "DismountPassenger", new[] { typeof(Pawn), typeof(bool) });
                    undraftM = AccessTools.DeclaredMethod(compType, "UndraftPassengerStackForPrimaryRider", new[] { typeof(Pawn) });

                    if (queueBoardM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_MountPassengers), nameof(SyncQueueBoarding));
                        h.Patch(queueBoardM, prefix: new HarmonyMethod(typeof(AuditT2_MountPassengers), nameof(PreQueueBoarding)));
                        patched++;
                    }
                    if (dismountM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_MountPassengers), nameof(SyncDismountPassenger)).CancelIfAnyArgNull();
                        h.Patch(dismountM, prefix: new HarmonyMethod(typeof(AuditT2_MountPassengers), nameof(PreDismountPassenger)));
                        patched++;
                    }
                    if (undraftM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_MountPassengers), nameof(SyncUndraftStack)).CancelIfAnyArgNull();
                        h.Patch(undraftM, prefix: new HarmonyMethod(typeof(AuditT2_MountPassengers), nameof(PreUndraftStack)));
                        patched++;
                    }
                }

                if (utilType != null)
                {
                    cancelTargetM = AccessTools.DeclaredMethod(utilType, "CancelForcedCombatTarget", new[] { typeof(Pawn) });
                    if (cancelTargetM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_MountPassengers), nameof(SyncCancelForcedTarget)).CancelIfAnyArgNull();
                        h.Patch(cancelTargetM, prefix: new HarmonyMethod(typeof(AuditT2_MountPassengers), nameof(PreCancelForcedTarget)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Mount Passengers", $"synced {patched} passenger command hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Mount Passengers", "setup", e);
            }
        }

        private static bool PreQueueBoarding(Pawn passenger, Pawn mount, Pawn rider, ref bool __result)
        {
            if (!Track2UiLog.ShouldSyncUi() || passenger == null || mount == null) return true;
            SyncQueueBoarding(passenger, mount, rider);
            __result = true;
            return false;
        }
        private static void SyncQueueBoarding(Pawn passenger, Pawn mount, Pawn rider)
        {
            var gc = Current.Game?.GetComponent(compType);
            if (gc != null && passenger != null && mount != null)
                queueBoardM.Invoke(gc, new object[] { passenger, mount, rider });
        }

        private static bool PreDismountPassenger(Pawn passenger, bool placeNearby)
        {
            if (!Track2UiLog.ShouldSyncUi() || passenger == null) return true;
            SyncDismountPassenger(passenger, placeNearby);
            return false;
        }
        private static void SyncDismountPassenger(Pawn passenger, bool placeNearby)
        {
            var gc = Current.Game?.GetComponent(compType);
            if (gc != null && passenger != null)
                dismountM.Invoke(gc, new object[] { passenger, placeNearby });
        }

        private static bool PreUndraftStack(Pawn rider)
        {
            if (!Track2UiLog.ShouldSyncUi() || rider == null) return true;
            SyncUndraftStack(rider);
            return false;
        }
        private static void SyncUndraftStack(Pawn rider)
        {
            var gc = Current.Game?.GetComponent(compType);
            if (gc != null && rider != null)
                undraftM.Invoke(gc, new object[] { rider });
        }

        private static bool PreCancelForcedTarget(Pawn passenger)
        {
            if (!Track2UiLog.ShouldSyncUi() || passenger == null) return true;
            SyncCancelForcedTarget(passenger);
            return false;
        }
        private static void SyncCancelForcedTarget(Pawn passenger)
        {
            if (passenger != null)
                cancelTargetM.Invoke(null, new object[] { passenger });
        }
    }

    // =========================================================================
    // 10c. Logic Switches (borsh.logicswitches)
    // Fixes: Building_LogicGate mode cycle, Building_LogicTimer mode + duration,
    // Building_MotionSensor radius slider + Dialog_MotionSensorFilters.
    // =========================================================================
    [MpCompatFor("borsh.logicswitches")]
    public class AuditT2_LogicSwitches
    {
        private static Type gateType, timerType, sensorType, filterDlgType;
        private static FieldInfo gateModeF, timerModeF, timerDurF, timerTargetTickF, sensorRadiusF, sensorFilterF, dlgSensorF;
        private static MethodInfo timerSetOutputM;

        public AuditT2_LogicSwitches(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                gateType = AccessTools.TypeByName("LogicGatesMod.Building_LogicGate");
                timerType = AccessTools.TypeByName("LogicGatesMod.Building_LogicTimer");
                sensorType = AccessTools.TypeByName("LogicGatesMod.Building_MotionSensor");
                filterDlgType = AccessTools.TypeByName("LogicGatesMod.Dialog_MotionSensorFilters");

                if (gateType != null)
                {
                    gateModeF = AccessTools.Field(gateType, "currentMode");
                    var gz = AccessTools.DeclaredMethod(gateType, "GetGizmos");
                    if (gateModeF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_LogicSwitches), nameof(SyncGateCycle)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_LogicSwitches), nameof(PostGateGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (timerType != null)
                {
                    timerModeF = AccessTools.Field(timerType, "currentMode");
                    timerDurF = AccessTools.Field(timerType, "durationTicks");
                    timerTargetTickF = AccessTools.Field(timerType, "targetTick");
                    timerSetOutputM = AccessTools.DeclaredMethod(timerType, "SetOutput");
                    var gz = AccessTools.DeclaredMethod(timerType, "GetGizmos");
                    if (timerModeF != null && timerDurF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_LogicSwitches), nameof(SyncTimerCycle)).CancelIfAnyArgNull();
                        MP.RegisterSyncMethod(typeof(AuditT2_LogicSwitches), nameof(SyncTimerDuration)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_LogicSwitches), nameof(PostTimerGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (sensorType != null)
                {
                    sensorRadiusF = AccessTools.Field(sensorType, "radius");
                    sensorFilterF = AccessTools.Field(sensorType, "currentFilter");
                    var gz = AccessTools.DeclaredMethod(sensorType, "GetGizmos");
                    if (sensorRadiusF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_LogicSwitches), nameof(SyncSensorRadius)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_LogicSwitches), nameof(PostSensorGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                    if (filterDlgType != null && sensorFilterF != null)
                    {
                        dlgSensorF = AccessTools.Field(filterDlgType, "sensor");
                        var doWin = AccessTools.DeclaredMethod(filterDlgType, "DoWindowContents", new[] { typeof(Rect) });
                        if (doWin != null && dlgSensorF != null)
                        {
                            MP.RegisterSyncMethod(typeof(AuditT2_LogicSwitches), nameof(SyncSensorFilter)).CancelIfAnyArgNull();
                            h.Patch(doWin,
                                prefix: new HarmonyMethod(typeof(AuditT2_LogicSwitches), nameof(PreFilterDlg)),
                                finalizer: new HarmonyMethod(typeof(AuditT2_LogicSwitches), nameof(FinalFilterDlg)));
                            patched++;
                        }
                    }
                }

                Track2UiLog.Ok("Logic Switches", $"synced {patched} gate/timer/sensor hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Logic Switches", "setup", e);
            }
        }

        private static bool IsFromType(Type dt, Type target)
            => dt == target || dt?.DeclaringType == target || dt?.DeclaringType?.DeclaringType == target;

        private static IEnumerable<Gizmo> PostGateGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && IsFromType(cmd.action.Method.DeclaringType, gateType))
                {
                    var gate = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncGateCycle(gate);
                    };
                }
                yield return g;
            }
        }
        private static void SyncGateCycle(Thing gate)
        {
            if (gate == null || !gateType.IsInstanceOfType(gate)) return;
            int next = (Convert.ToInt32(gateModeF.GetValue(gate)) + 1) % 8;
            gateModeF.SetValue(gate, Enum.ToObject(gateModeF.FieldType, next));
            gate.TickRare();
        }

        private static IEnumerable<Gizmo> PostTimerGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && IsFromType(cmd.action.Method.DeclaringType, timerType))
                {
                    var timer = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        int beforeWin = Find.WindowStack?.Windows?.Count ?? 0;
                        int beforeMode = Convert.ToInt32(timerModeF.GetValue(timer));
                        int beforeTick = timerTargetTickF != null ? (int)timerTargetTickF.GetValue(timer) : -1;
                        orig();
                        var windows = Find.WindowStack?.Windows;
                        if (windows != null && windows.Count > beforeWin && windows[windows.Count - 1] is Dialog_Slider slider)
                        {
                            var confirmF = AccessTools.Field(typeof(Dialog_Slider), "confirmAction");
                            if (confirmF != null)
                                confirmF.SetValue(slider, (Action<int>)(val => SyncTimerDuration(timer, val)));
                            return;
                        }
                        int afterMode = Convert.ToInt32(timerModeF.GetValue(timer));
                        if (afterMode != beforeMode)
                        {
                            timerModeF.SetValue(timer, Enum.ToObject(timerModeF.FieldType, beforeMode));
                            timerTargetTickF?.SetValue(timer, beforeTick);
                            SyncTimerCycle(timer, afterMode);
                        }
                    };
                }
                yield return g;
            }
        }
        private static void SyncTimerCycle(Thing timer, int modeInt)
        {
            if (timer == null || !timerType.IsInstanceOfType(timer)) return;
            timerModeF.SetValue(timer, Enum.ToObject(timerModeF.FieldType, modeInt));
            timerTargetTickF?.SetValue(timer, -1);
            timerSetOutputM?.Invoke(timer, new object[] { false });
        }
        private static void SyncTimerDuration(Thing timer, int seconds)
        {
            if (timer == null || !timerType.IsInstanceOfType(timer)) return;
            timerDurF.SetValue(timer, Math.Clamp(seconds * 60, 60, 1800));
            timerTargetTickF?.SetValue(timer, -1);
        }

        private static IEnumerable<Gizmo> PostSensorGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && IsFromType(cmd.action.Method.DeclaringType, sensorType))
                {
                    var sensor = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        int beforeWin = Find.WindowStack?.Windows?.Count ?? 0;
                        orig();
                        var windows = Find.WindowStack?.Windows;
                        if (windows != null && windows.Count > beforeWin && windows[windows.Count - 1] is Dialog_Slider slider)
                        {
                            var confirmF = AccessTools.Field(typeof(Dialog_Slider), "confirmAction");
                            if (confirmF != null)
                                confirmF.SetValue(slider, (Action<int>)(val => SyncSensorRadius(sensor, val)));
                        }
                    };
                }
                yield return g;
            }
        }
        private static void SyncSensorRadius(Thing sensor, int radius)
        {
            if (sensor != null && sensorType.IsInstanceOfType(sensor))
                sensorRadiusF.SetValue(sensor, (float)Math.Clamp(radius, 1, 5));
        }

        private static void PreFilterDlg(object __instance, out (Thing sensor, int beforeFilter) __state)
        {
            __state = (null, 0);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            var s = dlgSensorF.GetValue(__instance) as Thing;
            if (s != null) __state = (s, Convert.ToInt32(sensorFilterF.GetValue(s)));
        }
        private static void FinalFilterDlg((Thing sensor, int beforeFilter) __state)
        {
            if (__state.sensor == null) return;
            int after = Convert.ToInt32(sensorFilterF.GetValue(__state.sensor));
            if (after != __state.beforeFilter)
            {
                sensorFilterF.SetValue(__state.sensor, Enum.ToObject(sensorFilterF.FieldType, __state.beforeFilter));
                SyncSensorFilter(__state.sensor, after);
            }
        }
        private static void SyncSensorFilter(Thing sensor, int filterFlags)
        {
            if (sensor != null && sensorType.IsInstanceOfType(sensor))
                sensorFilterF.SetValue(sensor, Enum.ToObject(sensorFilterF.FieldType, filterFlags));
        }
    }

    // =========================================================================
    // 11a. GrimWorld 40,000 - Core Imperialis (grimworld.core)
    // Fixes: Building_Cogitator.Start + Cancel gizmo (-> Reset; NOT Reset itself
    // since Finish() calls Reset in sim).
    // =========================================================================
    [MpCompatFor("grimworld.core")]
    public class AuditT2_GrimWorldCore
    {
        private static Type cogitatorType;
        private static MethodInfo startM, resetM;

        public AuditT2_GrimWorldCore(ModContentPack mod)
        {
            try
            {
                cogitatorType = AccessTools.TypeByName("Core_Imp.Building_Cogitator");
                if (cogitatorType == null)
                {
                    Track2UiLog.Warn("GrimWorld Core", "Core_Imp.Building_Cogitator not found, skipping");
                    return;
                }
                startM = AccessTools.DeclaredMethod(cogitatorType, "Start", new[] { typeof(ResearchProjectDef) });
                resetM = AccessTools.DeclaredMethod(cogitatorType, "Reset");
                var getGiz = AccessTools.DeclaredMethod(cogitatorType, "GetGizmos");

                int patched = 0;
                if (startM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_GrimWorldCore), nameof(SyncCogitatorStart)).CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(startM, prefix: new HarmonyMethod(typeof(AuditT2_GrimWorldCore), nameof(PreCogitatorStart)));
                    patched++;
                }
                if (resetM != null && getGiz != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_GrimWorldCore), nameof(SyncCogitatorReset)).CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(getGiz, postfix: new HarmonyMethod(typeof(AuditT2_GrimWorldCore), nameof(PostCogitatorGizmos)) { priority = Priority.Last });
                    patched++;
                }

                Track2UiLog.Ok("GrimWorld Core", $"synced {patched} Building_Cogitator hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("GrimWorld Core", "setup", e);
            }
        }

        private static bool PreCogitatorStart(Thing __instance, ResearchProjectDef research)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || research == null) return true;
            SyncCogitatorStart(__instance, research);
            return false;
        }
        private static void SyncCogitatorStart(Thing b, ResearchProjectDef research)
        {
            if (b != null && research != null && cogitatorType.IsInstanceOfType(b))
                startM.Invoke(b, new object[] { research });
        }

        private static IEnumerable<Gizmo> PostCogitatorGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && cmd.icon == TexCommand.ClearPrioritizedWork)
                {
                    var b = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncCogitatorReset(b);
                    };
                }
                yield return g;
            }
        }
        private static void SyncCogitatorReset(Thing b)
        {
            if (b != null && cogitatorType.IsInstanceOfType(b)) resetM.Invoke(b, null);
        }
    }

    // =========================================================================
    // 11b. Segmentum - Children of the Omnissiah (redacted.segmentum.childrenoftheomnissiah)
    // Ships duplicate types across BOTH SegCoto.dll AND PhosphorFire.dll — enumerates
    // all loaded assemblies so neither copy escapes patching.
    // Fixes: Seg.Ability_ExtractGene.Cast FloatMenu, Seg.Building_Seg_COTOFloorCover.ChangeGraphic,
    // Seg.Building_DecorativeForgeWorldFlag Reset/color dialog.
    // =========================================================================
    [MpCompatFor("redacted.segmentum.childrenoftheomnissiah")]
    public class AuditT2_SegCoto
    {
        private static readonly List<MethodInfo> changeGraphicMethods = new();
        private static readonly List<MethodInfo> flagResetMethods = new();

        public AuditT2_SegCoto(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;
                MP.RegisterSyncMethod(typeof(AuditT2_SegCoto), nameof(SyncSegExtractGene)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(typeof(AuditT2_SegCoto), nameof(SyncCotoFloorChangeGraphic)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(typeof(AuditT2_SegCoto), nameof(SyncFlagReset)).CancelIfAnyArgNull();

                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type abType = null, floorType = null, flagType = null;
                    try
                    {
                        abType = asm.GetType("Seg.Ability_ExtractGene", false);
                        floorType = asm.GetType("Seg.Building_Seg_COTOFloorCover", false);
                        flagType = asm.GetType("Seg.Building_DecorativeForgeWorldFlag", false);
                    }
                    catch { continue; }

                    if (abType != null)
                    {
                        var castM = AccessTools.DeclaredMethod(abType, "Cast", new[] { typeof(GlobalTargetInfo[]) });
                        if (castM != null)
                        {
                            h.Patch(castM, postfix: new HarmonyMethod(typeof(AuditT2_SegCoto), nameof(PostExtractGeneCast)));
                            patched++;
                        }
                    }
                    if (floorType != null)
                    {
                        var chgM = AccessTools.DeclaredMethod(floorType, "ChangeGraphic");
                        if (chgM != null)
                        {
                            changeGraphicMethods.Add(chgM);
                            h.Patch(chgM, prefix: new HarmonyMethod(typeof(AuditT2_SegCoto), nameof(PreFloorChangeGraphic)));
                            patched++;
                        }
                    }
                    if (flagType != null)
                    {
                        var rstM = AccessTools.DeclaredMethod(flagType, "Reset");
                        if (rstM != null)
                        {
                            flagResetMethods.Add(rstM);
                            h.Patch(rstM, prefix: new HarmonyMethod(typeof(AuditT2_SegCoto), nameof(PreFlagReset)));
                            patched++;
                        }
                    }
                }

                Track2UiLog.Ok("Children of the Omnissiah", $"synced {patched} hooks across loaded Seg assemblies");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Children of the Omnissiah", "setup", e);
            }
        }

        private static void PostExtractGeneCast(object __instance, GlobalTargetInfo[] targets)
        {
            if (!MP.IsInMultiplayer || targets == null || targets.Length == 0) return;
            var targetPawn = targets[0].Thing as Pawn;
            var caster = AccessTools.Property(__instance.GetType(), "CasterPawn")?.GetValue(__instance) as Pawn;
            if (targetPawn == null || caster == null || targetPawn.genes == null) return;

            var windows = Find.WindowStack?.Windows;
            if (windows == null || windows.Count == 0 || windows[windows.Count - 1] is not FloatMenu menu || menu.options == null)
                return;

            var nonArchite = targetPawn.genes.GenesListForReading
                .Where(g => g.def.biostatArc == 0)
                .Select(g => g.def)
                .Distinct()
                .ToList();

            for (int i = 0; i < menu.options.Count && i < nonArchite.Count; i++)
            {
                var opt = menu.options[i];
                var geneDef = nonArchite[i];
                if (opt?.action != null && geneDef != null)
                    opt.action = () => SyncSegExtractGene(caster, targetPawn, geneDef);
            }
        }

        private static void SyncSegExtractGene(Pawn caster, Pawn targetPawn, GeneDef geneDef)
        {
            if (caster == null || targetPawn == null || geneDef == null || caster.Destroyed || targetPawn.Destroyed || caster.Map == null)
                return;

            var gp = (Genepack)ThingMaker.MakeThing(ThingDefOf.Genepack);
            gp.Initialize(new List<GeneDef> { geneDef });
            GenPlace.TryPlaceThing(gp, caster.Position, caster.Map, ThingPlaceMode.Near);
            int regrowTicks = Mathf.RoundToInt(60000f * GeneTuning.GeneExtractorRegrowingDurationDaysRange.RandomInRange);
            GeneUtility.ExtractXenogerm(targetPawn, regrowTicks);
            Messages.Message("GeneExtractionComplete".Translate(targetPawn.Named("PAWN")) + ": " + geneDef.label, MessageTypeDefOf.PositiveEvent, true);
        }

        private static bool PreFloorChangeGraphic(Thing __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncCotoFloorChangeGraphic(__instance);
            return false;
        }
        private static void SyncCotoFloorChangeGraphic(Thing b)
        {
            if (b == null || b.Destroyed) return;
            for (int i = 0; i < changeGraphicMethods.Count; i++)
                if (changeGraphicMethods[i].DeclaringType.IsInstanceOfType(b))
                {
                    changeGraphicMethods[i].Invoke(b, null);
                    return;
                }
        }

        private static bool PreFlagReset(Thing __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncFlagReset(__instance);
            return false;
        }
        private static void SyncFlagReset(Thing b)
        {
            if (b == null || b.Destroyed) return;
            for (int i = 0; i < flagResetMethods.Count; i++)
                if (flagResetMethods[i].DeclaringType.IsInstanceOfType(b))
                {
                    flagResetMethods[i].Invoke(b, null);
                    return;
                }
        }
    }

    // =========================================================================
    // 11c. MIM - WH40k Weapons (emitbreaker.mim.wh40k.weapons)
    // Fixes: CompMagazinePouch.SelectAmmoType (by index into Props.changeableProjectiles).
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.weapons")]
    public class AuditT2_Mim40kWeapons
    {
        private static Type pouchType;
        private static MethodInfo selectAmmoM;
        private static PropertyInfo propsProp;
        private static FieldInfo changeableProjF;

        public AuditT2_Mim40kWeapons(ModContentPack mod)
        {
            try
            {
                pouchType = AccessTools.TypeByName("MIM40kFactions.Weapons.CompMagazinePouch");
                if (pouchType == null)
                {
                    Track2UiLog.Warn("MIM WH40k Weapons", "CompMagazinePouch not found, skipping");
                    return;
                }
                selectAmmoM = AccessTools.DeclaredMethod(pouchType, "SelectAmmoType")
                              ?? AccessTools.DeclaredMethod(pouchType, "Select");
                propsProp = AccessTools.Property(pouchType, "Props");
                changeableProjF = propsProp == null ? null : AccessTools.Field(propsProp.PropertyType, "changeableProjectiles");
                if (selectAmmoM == null || propsProp == null || changeableProjF == null)
                {
                    Track2UiLog.Warn("MIM WH40k Weapons", "CompMagazinePouch members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_Mim40kWeapons), nameof(SyncSelectAmmo)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(selectAmmoM, prefix: new HarmonyMethod(typeof(AuditT2_Mim40kWeapons), nameof(PreSelectAmmo)));
                Track2UiLog.Ok("MIM WH40k Weapons", "CompMagazinePouch.SelectAmmoType synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("MIM WH40k Weapons", "setup", e);
            }
        }

        private static bool PreSelectAmmo(ThingComp __instance, object option)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || option == null) return true;
            var props = propsProp.GetValue(__instance);
            if (props == null || changeableProjF.GetValue(props) is not IList list) return true;
            int idx = list.IndexOf(option);
            if (idx < 0) return true;
            SyncSelectAmmo(__instance, idx);
            return false;
        }

        private static void SyncSelectAmmo(ThingComp comp, int optionIndex)
        {
            if (comp == null || !pouchType.IsInstanceOfType(comp)) return;
            var props = propsProp.GetValue(comp);
            if (props == null || changeableProjF.GetValue(props) is not IList list) return;
            if (optionIndex >= 0 && optionIndex < list.Count)
                selectAmmoM.Invoke(comp, new[] { list[optionIndex] });
        }
    }

    // =========================================================================
    // 12a. VPE - Hydromancer (vpe.hydromancer.sentinel)
    // Fixes: Hediff_NeuralSiphon cancel gizmo, Hediff_SunkenProwl Active toggle.
    // =========================================================================
    [MpCompatFor("vpe.hydromancer.sentinel")]
    public class AuditT2_VpeHydromancer
    {
        private static Type siphonType, prowlType;
        private static FieldInfo prowlActiveF;

        public AuditT2_VpeHydromancer(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;
                siphonType = AccessTools.TypeByName("VPE_Hydromancer.Hediff_NeuralSiphon");
                prowlType = AccessTools.TypeByName("VPE_Hydromancer.Hediff_SunkenProwl");

                if (siphonType != null)
                {
                    var gz = AccessTools.DeclaredMethod(siphonType, "GetGizmos");
                    if (gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeHydromancer), nameof(SyncRemoveHediff)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeHydromancer), nameof(PostSiphonGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (prowlType != null)
                {
                    prowlActiveF = AccessTools.Field(prowlType, "Active");
                    var gz = AccessTools.DeclaredMethod(prowlType, "GetGizmos");
                    if (prowlActiveF != null && gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeHydromancer), nameof(SyncToggleProwl)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeHydromancer), nameof(PostProwlGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                Track2UiLog.Ok("VPE Hydromancer", $"synced {patched} hediff gizmo hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VPE Hydromancer", "setup", e);
            }
        }

        private static IEnumerable<Gizmo> PostSiphonGizmos(IEnumerable<Gizmo> __result, Hediff __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.pawn != null)
                {
                    var pawn = __instance.pawn;
                    int id = __instance.loadID;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncRemoveHediff(pawn, id);
                    };
                }
                yield return g;
            }
        }
        private static void SyncRemoveHediff(Pawn pawn, int loadId)
        {
            var hediff = Track2UiLog.FindHediffByLoadId(pawn, loadId);
            if (hediff != null) pawn.health.RemoveHediff(hediff);
        }

        private static IEnumerable<Gizmo> PostProwlGizmos(IEnumerable<Gizmo> __result, Hediff __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null && __instance?.pawn != null)
                {
                    var pawn = __instance.pawn;
                    int id = __instance.loadID;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncToggleProwl(pawn, id, !(bool)prowlActiveF.GetValue(__instance));
                    };
                }
                yield return g;
            }
        }
        private static void SyncToggleProwl(Pawn pawn, int loadId, bool active)
        {
            var hediff = Track2UiLog.FindHediffByLoadId(pawn, loadId);
            if (hediff != null && prowlType.IsInstanceOfType(hediff))
                prowlActiveF.SetValue(hediff, active);
        }
    }

    // =========================================================================
    // 12b. VPE - Gravcaster (vpe.gravcaster.sentinel)
    // Fixes: Ability_GreaterGravshield & Ability_TelekineticSatellite cancel gizmos,
    // Window_SelectMeteorContents (Rand push/pop + synced focus drain & meteor spawn).
    // =========================================================================
    [MpCompatFor("vpe.gravcaster.sentinel")]
    public class AuditT2_VpeGravcaster
    {
        private static Type gravshieldAbType, satAbType, meteorWinType, sentinelUtilType, gravDefOfType;
        private static FieldInfo mwDropPosF, mwMapF, mwCountF, mwCasterF;
        private static FieldInfo gsHediffDefF, satDefF;
        private static MethodInfo canAffordM;

        private static object activeMeteorWin;
        private static float pendingFocusCost;

        public AuditT2_VpeGravcaster(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                gravshieldAbType = AccessTools.TypeByName("VPE_Gravmancer.Ability_GreaterGravshield");
                satAbType = AccessTools.TypeByName("VPE_Gravmancer.Ability_TelekineticSatellite");
                meteorWinType = AccessTools.TypeByName("VPE_Gravmancer.Window_SelectMeteorContents");
                sentinelUtilType = AccessTools.TypeByName("SentinelFramework_STNL.SentinelPsycastUtility");
                gravDefOfType = AccessTools.TypeByName("VPE_Gravmancer.GravmancerDefOf");
                gsHediffDefF = gravDefOfType == null ? null : AccessTools.Field(gravDefOfType, "VPE_Gravcaster_Greater_Gravshield_STNL");

                MP.RegisterSyncMethod(typeof(AuditT2_VpeGravcaster), nameof(SyncRemoveHediffDef)).CancelIfAnyArgNull();
                if (gravshieldAbType != null)
                {
                    var gz = AccessTools.DeclaredMethod(gravshieldAbType, "GetGizmo");
                    if (gz != null && gsHediffDefF != null)
                    {
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeGravcaster), nameof(PostGravshieldGizmo)));
                        patched++;
                    }
                }
                if (satAbType != null)
                {
                    satDefF = AccessTools.Field(satAbType, "satDef");
                    var gz = AccessTools.DeclaredMethod(satAbType, "GetGizmo");
                    if (gz != null && satDefF != null)
                    {
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeGravcaster), nameof(PostSatGizmo)));
                        patched++;
                    }
                }

                if (meteorWinType != null)
                {
                    mwDropPosF = AccessTools.Field(meteorWinType, "dropPos");
                    mwMapF = AccessTools.Field(meteorWinType, "map");
                    mwCountF = AccessTools.Field(meteorWinType, "countToSpawn");
                    mwCasterF = AccessTools.Field(meteorWinType, "caster");
                    canAffordM = sentinelUtilType == null ? null : AccessTools.Method(sentinelUtilType, "CanAffordFocusDrain");

                    MethodInfo spawnMeteorM = null;
                    foreach (var m in meteorWinType.GetMethods(AccessTools.all))
                    {
                        if (m.Name.Contains("g__SpawnMeteor") && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(ThingDef))
                        {
                            spawnMeteorM = m;
                            break;
                        }
                    }
                    var doWinM = AccessTools.DeclaredMethod(meteorWinType, "DoWindowContents", new[] { typeof(Rect) });
                    if (doWinM != null && spawnMeteorM != null && mwDropPosF != null && mwMapF != null && mwCountF != null && mwCasterF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeGravcaster), nameof(SyncSpawnMeteor));
                        h.Patch(doWinM,
                            prefix: new HarmonyMethod(typeof(AuditT2_VpeGravcaster), nameof(PreMeteorWin)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_VpeGravcaster), nameof(FinalMeteorWin)));
                        h.Patch(spawnMeteorM, prefix: new HarmonyMethod(typeof(AuditT2_VpeGravcaster), nameof(PreSpawnMeteor)));
                        if (canAffordM != null)
                            h.Patch(canAffordM, prefix: new HarmonyMethod(typeof(AuditT2_VpeGravcaster), nameof(PreCanAffordDrain)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("VPE Gravcaster", $"synced {patched} ability/meteor hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VPE Gravcaster", "setup", e);
            }
        }

        private static void PostGravshieldGizmo(object __instance, Gizmo __result)
        {
            if (__result is not Command_Action cmd || cmd.action == null) return;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            var def = gsHediffDefF?.GetValue(null) as HediffDef;
            if (pawn == null || def == null) return;
            var orig = cmd.action;
            cmd.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                SyncRemoveHediffDef(pawn, def);
            };
        }

        private static void PostSatGizmo(object __instance, Gizmo __result)
        {
            if (__result is not Command_Action cmd || cmd.action == null) return;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            var def = satDefF?.GetValue(__instance) as HediffDef;
            if (pawn == null || def == null) return;
            var orig = cmd.action;
            cmd.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                SyncRemoveHediffDef(pawn, def);
            };
        }

        private static void SyncRemoveHediffDef(Pawn pawn, HediffDef def)
        {
            var hediff = pawn?.health?.hediffSet?.GetFirstHediffOfDef(def, false);
            if (hediff != null) pawn.health.RemoveHediff(hediff);
        }

        private static void PreMeteorWin(object __instance, out bool __state)
        {
            __state = false;
            if (!Track2UiLog.ShouldSyncDirect()) return;
            activeMeteorWin = __instance;
            pendingFocusCost = 0f;
            Rand.PushState();
            __state = true;
        }

        private static void FinalMeteorWin(bool __state)
        {
            if (!__state) return;
            Rand.PopState();
            activeMeteorWin = null;
        }

        private static void PreCanAffordDrain(float focusCostPCT, ref bool drain)
        {
            if (activeMeteorWin != null && drain && Track2UiLog.ShouldSyncDirect())
            {
                pendingFocusCost = focusCostPCT;
                drain = false;
            }
        }

        private static bool PreSpawnMeteor(object __instance, ThingDef resourceDef)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null || resourceDef == null) return true;
            var caster = mwCasterF.GetValue(__instance) as Pawn;
            var map = mwMapF.GetValue(__instance) as Map;
            var dropPos = (IntVec3)mwDropPosF.GetValue(__instance);
            int count = (int)mwCountF.GetValue(__instance);
            if (caster != null && map != null)
                SyncSpawnMeteor(caster, map, dropPos, count, pendingFocusCost, resourceDef);
            return false;
        }

        private static void SyncSpawnMeteor(Pawn caster, Map map, IntVec3 dropPos, int countToSpawn, float cost, ThingDef resourceDef)
        {
            if (caster == null || map == null || resourceDef == null || caster.Destroyed) return;
            // Close any open Window_SelectMeteorContents on all clients
            var windows = Find.WindowStack?.Windows;
            if (windows != null)
                for (int i = windows.Count - 1; i >= 0; i--)
                    if (meteorWinType.IsInstanceOfType(windows[i]))
                        windows[i].Close(false);

            if (canAffordM != null && cost > 0f)
            {
                bool ok = (bool)canAffordM.Invoke(null, new object[] { caster, cost, false, true });
                if (!ok) return;
            }

            var drops = new List<Thing>();
            for (int i = countToSpawn - 1; i >= 0; i--)
                drops.Add(ThingMaker.MakeThing(resourceDef));
            var sf = SkyfallerMaker.MakeSkyfaller(ThingDefOf.MeteoriteIncoming, drops);
            GenSpawn.Spawn(sf, dropPos, map, WipeMode.Vanish);
        }
    }

    // =========================================================================
    // 12c. VPE - Luminis (vpe.luminis.sentinel)
    // Fixes: Hediff_EternalLight cancel, HediffComp_RadiantBeacon cancel,
    // CompDestroyGizmo Disperse.
    // =========================================================================
    [MpCompatFor("vpe.luminis.sentinel")]
    public class AuditT2_VpeLuminis
    {
        private static Type eternalType, beaconCompType, destroyCompType;
        private static FieldInfo appliedCondF;

        public AuditT2_VpeLuminis(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;
                eternalType = AccessTools.TypeByName("VPE_Luminis.Hediff_EternalLight");
                beaconCompType = AccessTools.TypeByName("VPE_Luminis.HediffComp_RadiantBeacon");
                destroyCompType = AccessTools.TypeByName("VPE_Luminis.CompDestroyGizmo");

                if (eternalType != null)
                {
                    appliedCondF = AccessTools.Field(eternalType, "appliedCondition");
                    var gz = AccessTools.DeclaredMethod(eternalType, "GetGizmos");
                    if (gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeLuminis), nameof(SyncCancelEternalLight)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeLuminis), nameof(PostEternalGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (beaconCompType != null)
                {
                    var gz = AccessTools.DeclaredMethod(beaconCompType, "CompGetGizmos");
                    if (gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeLuminis), nameof(SyncRemoveBeaconHediff)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeLuminis), nameof(PostBeaconGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                if (destroyCompType != null)
                {
                    var gz = AccessTools.DeclaredMethod(destroyCompType, "CompGetGizmosExtra");
                    if (gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeLuminis), nameof(SyncDestroyDisperse)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeLuminis), nameof(PostDestroyCompGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                Track2UiLog.Ok("VPE Luminis", $"synced {patched} gizmo hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VPE Luminis", "setup", e);
            }
        }

        private static IEnumerable<Gizmo> PostEternalGizmos(IEnumerable<Gizmo> __result, Hediff __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.pawn != null)
                {
                    var pawn = __instance.pawn;
                    int id = __instance.loadID;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncCancelEternalLight(pawn, id);
                    };
                }
                yield return g;
            }
        }
        private static void SyncCancelEternalLight(Pawn pawn, int loadId)
        {
            var hediff = Track2UiLog.FindHediffByLoadId(pawn, loadId);
            if (hediff == null) return;
            if (appliedCondF?.GetValue(hediff) is GameCondition gc)
                gc.TicksLeft = 1;
            pawn.health.RemoveHediff(hediff);
        }

        private static IEnumerable<Gizmo> PostBeaconGizmos(IEnumerable<Gizmo> __result, HediffComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.parent?.pawn != null)
                {
                    var pawn = __instance.parent.pawn;
                    int id = __instance.parent.loadID;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncRemoveBeaconHediff(pawn, id);
                    };
                }
                yield return g;
            }
        }
        private static void SyncRemoveBeaconHediff(Pawn pawn, int loadId)
        {
            var hediff = Track2UiLog.FindHediffByLoadId(pawn, loadId);
            if (hediff != null) pawn.health.RemoveHediff(hediff);
        }

        private static IEnumerable<Gizmo> PostDestroyCompGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.parent != null)
                {
                    var parent = __instance.parent;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncDestroyDisperse(parent);
                    };
                }
                yield return g;
            }
        }
        private static void SyncDestroyDisperse(Thing t)
        {
            if (t != null && !t.Destroyed) t.Destroy(DestroyMode.Vanish);
        }
    }

    // =========================================================================
    // 12d. VPE - Sentinel Framework (vpe.framework.sentinel)
    // Fixes: Ability_ForceCondition cancel gizmo, Comp_DestroyGizmo.
    // =========================================================================
    [MpCompatFor("vpe.framework.sentinel")]
    public class AuditT2_VpeSentinelFramework
    {
        private static Type forceCondType, destroyCompType;
        private static MethodInfo globalCondM, localCondM;
        private static FieldInfo isGlobalF;
        private static PropertyInfo modExtProp;
        private static FieldInfo extGlobalF;

        public AuditT2_VpeSentinelFramework(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;
                forceCondType = AccessTools.TypeByName("SentinelFramework_STNL.Ability_ForceCondition");
                destroyCompType = AccessTools.TypeByName("SentinelFramework_STNL.Comp_DestroyGizmo");

                if (forceCondType != null)
                {
                    globalCondM = AccessTools.DeclaredMethod(forceCondType, "GlobalCondition");
                    localCondM = AccessTools.DeclaredMethod(forceCondType, "LocalCondition");
                    isGlobalF = AccessTools.Field(forceCondType, "isGlobal");
                    modExtProp = AccessTools.Property(forceCondType, "ModExt");
                    if (modExtProp != null) extGlobalF = AccessTools.Field(modExtProp.PropertyType, "global");
                    var gz = AccessTools.DeclaredMethod(forceCondType, "GetGizmo");
                    if (gz != null && (globalCondM != null || localCondM != null))
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeSentinelFramework), nameof(SyncForceConditionToggle)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeSentinelFramework), nameof(PostForceCondGizmo)));
                        patched++;
                    }
                }
                if (destroyCompType != null)
                {
                    var gz = AccessTools.DeclaredMethod(destroyCompType, "CompGetGizmosExtra");
                    if (gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_VpeSentinelFramework), nameof(SyncDestroyThing)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpeSentinelFramework), nameof(PostDestroyGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }
                Track2UiLog.Ok("VPE Sentinel Framework", $"synced {patched} gizmo hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VPE Sentinel Framework", "setup", e);
            }
        }

        private static void PostForceCondGizmo(object __instance, Gizmo __result)
        {
            if (__result is not Command_Action cmd || cmd.action == null) return;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            var def = AccessTools.Field(__instance.GetType(), "def")?.GetValue(__instance) as Def;
            if (pawn == null || def == null) return;
            var orig = cmd.action;
            cmd.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                bool global = isGlobalF != null
                    ? (bool)isGlobalF.GetValue(__instance)
                    : (modExtProp != null && extGlobalF != null && modExtProp.GetValue(__instance) is object ext && (bool)extGlobalF.GetValue(ext));
                SyncForceConditionToggle(pawn, def.defName, global);
            };
        }
        private static void SyncForceConditionToggle(Pawn pawn, string defName, bool global)
        {
            var ab = Track2UiLog.FindVefAbility(pawn, defName, forceCondType);
            if (ab == null) return;
            if (global) globalCondM?.Invoke(ab, null);
            else localCondM?.Invoke(ab, null);
        }

        private static IEnumerable<Gizmo> PostDestroyGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.parent != null)
                {
                    var parent = __instance.parent;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncDestroyThing(parent);
                    };
                }
                yield return g;
            }
        }
        private static void SyncDestroyThing(Thing t)
        {
            if (t != null && !t.Destroyed) t.Destroy(DestroyMode.Vanish);
        }
    }

    // =========================================================================
    // 12e. VPE - Pyromancer (vpe.pyromancer.sentinel)
    // Fixes: Ability_Warmth cancel gizmo (-> DestroyWarmth).
    // =========================================================================
    [MpCompatFor("vpe.pyromancer.sentinel")]
    public class AuditT2_VpePyromancer
    {
        private static Type warmthType;
        private static FieldInfo activeWarmthF;

        public AuditT2_VpePyromancer(ModContentPack mod)
        {
            try
            {
                warmthType = AccessTools.TypeByName("VPE_Pyromancer_STNL.Ability_Warmth");
                if (warmthType == null)
                {
                    Track2UiLog.Warn("VPE Pyromancer", "Ability_Warmth not found, skipping");
                    return;
                }
                activeWarmthF = AccessTools.Field(warmthType, "activeWarmth");
                var gz = AccessTools.DeclaredMethod(warmthType, "GetGizmo");
                if (gz == null || activeWarmthF == null)
                {
                    Track2UiLog.Warn("VPE Pyromancer", "Ability_Warmth members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_VpePyromancer), nameof(SyncCancelWarmth)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_VpePyromancer), nameof(PostWarmthGizmo)));
                Track2UiLog.Ok("VPE Pyromancer", "Ability_Warmth cancel gizmo synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("VPE Pyromancer", "setup", e);
            }
        }

        private static void PostWarmthGizmo(object __instance, Gizmo __result)
        {
            if (__result is not Command_Action cmd || cmd.action == null) return;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            var def = AccessTools.Field(__instance.GetType(), "def")?.GetValue(__instance) as Def;
            if (pawn == null || def == null) return;
            var orig = cmd.action;
            cmd.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                SyncCancelWarmth(pawn, def.defName);
            };
        }
        private static void SyncCancelWarmth(Pawn pawn, string defName)
        {
            var ab = Track2UiLog.FindVefAbility(pawn, defName, warmthType);
            if (ab == null) return;
            if (activeWarmthF.GetValue(ab) is Thing warmth && !warmth.Destroyed)
                warmth.Destroy(DestroyMode.Vanish);
            activeWarmthF.SetValue(ab, null);
        }
    }

    // =========================================================================
    // 13a. Infiltrator Protocol (asunib.infiltratorprotocol)
    // Fixes: Hediff_SkinSuit.GetGizmos Unveil action ONLY (NOT Infiltrator.Unveil
    // itself because Notice() calls Unveil in sim!).
    // =========================================================================
    [MpCompatFor("asunib.infiltratorprotocol")]
    public class AuditT2_InfiltratorProtocol
    {
        private static Type skinSuitType, infiltratorType;
        private static MethodInfo unveilM;

        public AuditT2_InfiltratorProtocol(ModContentPack mod)
        {
            try
            {
                skinSuitType = AccessTools.TypeByName("InfiltratorProtocol.Hediff_SkinSuit");
                infiltratorType = AccessTools.TypeByName("InfiltratorProtocol.Infiltrator");
                unveilM = infiltratorType == null ? null : AccessTools.DeclaredMethod(infiltratorType, "Unveil", new[] { typeof(Pawn) });
                var gz = skinSuitType == null ? null : AccessTools.DeclaredMethod(skinSuitType, "GetGizmos");
                if (gz == null || unveilM == null)
                {
                    Track2UiLog.Warn("Infiltrator Protocol", "Hediff_SkinSuit / Infiltrator.Unveil not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_InfiltratorProtocol), nameof(SyncUnveil)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_InfiltratorProtocol), nameof(PostSkinSuitGizmos)) { priority = Priority.Last });
                Track2UiLog.Ok("Infiltrator Protocol", "Hediff_SkinSuit Unveil gizmo synced (sim Notice() preserved)");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Infiltrator Protocol", "setup", e);
            }
        }

        private static IEnumerable<Gizmo> PostSkinSuitGizmos(IEnumerable<Gizmo> __result, Hediff __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.pawn != null)
                {
                    var pawn = __instance.pawn;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect())
                        {
                            unveilM.Invoke(null, new object[] { pawn });
                            return;
                        }
                        SyncUnveil(pawn);
                    };
                }
                yield return g;
            }
        }
        private static void SyncUnveil(Pawn suited)
        {
            if (suited != null && !suited.Destroyed)
                unveilM.Invoke(null, new object[] { suited });
        }
    }

    // =========================================================================
    // 13b. Salvage Gravlock (asunib.gravlock)
    // Fixes: CompTractorEmitter.Launch (deterministic Depart without camera-frame Snap),
    // TransitWreck.BreakUp, Designator_PlaceWreck.DesignateSingleCell (Priority.First + 2).
    // =========================================================================
    [MpCompatFor("asunib.gravlock")]
    public class AuditT2_Gravlock
    {
        private static Type emitterType, wreckType, placeDesigType, descentType, captureType, refitType, cargoType;
        private static MethodInfo departM, breakUpM, descentPlayM, refitM, hullCellsM;
        private static PropertyInfo refitAllowedProp;
        private static FieldInfo desigWreckF, desigTargetF, wreckCargoF;

        public AuditT2_Gravlock(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                emitterType = AccessTools.TypeByName("Gravlock.CompTractorEmitter");
                wreckType = AccessTools.TypeByName("Gravlock.TransitWreck");
                placeDesigType = AccessTools.TypeByName("Gravlock.Designator_PlaceWreck");
                descentType = AccessTools.TypeByName("Gravlock.GravlockDescent");
                captureType = AccessTools.TypeByName("Gravlock.GravlockCapture");
                refitType = AccessTools.TypeByName("Gravlock.TractorRefit");
                cargoType = AccessTools.TypeByName("Gravlock.WreckCargo");

                if (emitterType != null)
                {
                    var launchM = AccessTools.DeclaredMethod(emitterType, "Launch");
                    departM = AccessTools.DeclaredMethod(emitterType, "Depart");
                    refitM = captureType == null ? null : AccessTools.Method(captureType, "Refit");
                    refitAllowedProp = refitType == null ? null : AccessTools.Property(refitType, "Allowed");
                    hullCellsM = cargoType == null ? null : AccessTools.Method(cargoType, "HullCells");
                    if (launchM != null && departM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Gravlock), nameof(SyncGravlockLaunch)).CancelIfAnyArgNull();
                        h.Patch(launchM, prefix: new HarmonyMethod(typeof(AuditT2_Gravlock), nameof(PreGravlockLaunch)));
                        patched++;
                    }
                }
                if (wreckType != null)
                {
                    breakUpM = AccessTools.DeclaredMethod(wreckType, "BreakUp");
                    wreckCargoF = AccessTools.Field(wreckType, "cargo");
                    if (breakUpM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Gravlock), nameof(SyncGravlockBreakUp)).CancelIfAnyArgNull();
                        h.Patch(breakUpM, prefix: new HarmonyMethod(typeof(AuditT2_Gravlock), nameof(PreGravlockBreakUp)));
                        patched++;
                    }
                }
                if (placeDesigType != null && descentType != null && wreckCargoF != null)
                {
                    desigWreckF = AccessTools.Field(placeDesigType, "wreck");
                    desigTargetF = AccessTools.Field(placeDesigType, "target");
                    descentPlayM = AccessTools.Method(descentType, "Play");
                    var desigCellM = AccessTools.DeclaredMethod(placeDesigType, "DesignateSingleCell", new[] { typeof(IntVec3) });
                    if (desigWreckF != null && desigTargetF != null && descentPlayM != null && desigCellM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_Gravlock), nameof(SyncGravlockPlaceWreck)).CancelIfAnyArgNull();
                        h.Patch(desigCellM, prefix: new HarmonyMethod(typeof(AuditT2_Gravlock), nameof(PreGravlockPlaceWreck)) { priority = Priority.First + 2 });
                        patched++;
                    }
                }

                Track2UiLog.Ok("Gravlock", $"synced {patched} emitter/wreck/designator hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Gravlock", "setup", e);
            }
        }

        private static bool PreGravlockLaunch(ThingComp __instance, MapParent chosen)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null || chosen == null) return true;
            SyncGravlockLaunch(__instance, chosen);
            return false;
        }
        private static void SyncGravlockLaunch(ThingComp emitter, WorldObject chosenObj)
        {
            if (emitter == null || chosenObj is not MapParent chosen || !chosen.HasMap || !emitterType.IsInstanceOfType(emitter))
                return;
            var source = chosen.Map;
            if (refitAllowedProp != null && (bool)refitAllowedProp.GetValue(null))
                refitM?.Invoke(null, new object[] { source });
            if (hullCellsM != null && hullCellsM.Invoke(null, new object[] { source }) is IList cells && cells.Count == 0)
                return;
            departM.Invoke(emitter, new object[] { chosen, source, null });
        }

        private static bool PreGravlockBreakUp(WorldObject __instance)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null) return true;
            SyncGravlockBreakUp(__instance);
            return false;
        }
        private static void SyncGravlockBreakUp(WorldObject wreck)
        {
            if (wreck != null && !wreck.Destroyed && wreckType.IsInstanceOfType(wreck))
                breakUpM.Invoke(wreck, null);
        }

        private static bool PreGravlockPlaceWreck(object __instance, IntVec3 c)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            var wreck = desigWreckF.GetValue(__instance) as WorldObject;
            var target = desigTargetF.GetValue(__instance) as Map;
            Find.DesignatorManager.Deselect();
            if (wreck != null && target != null)
                SyncGravlockPlaceWreck(wreck, target, c);
            return false;
        }
        private static void SyncGravlockPlaceWreck(WorldObject wreck, Map target, IntVec3 c)
        {
            if (wreck == null || wreck.Destroyed || target == null || !wreckType.IsInstanceOfType(wreck)) return;
            var cargo = wreckCargoF.GetValue(wreck);
            if (cargo == null) return;
            // Place wreck deterministically inside the synced tick instead of GravlockDescent.Play(),
            // whose MapComponentUpdate timer is gated on playMap == Find.CurrentMap and Time.deltaTime.
            var placeM = AccessTools.Method(cargo.GetType(), "Place", new[] { typeof(IntVec3), typeof(Map) });
            if (placeM != null)
                placeM.Invoke(cargo, new object[] { c, target });
            else
                descentPlayM.Invoke(null, new object[] { target, c, cargo });
            wreck.Destroy();
        }
    }

    // =========================================================================
    // 13c. Dryads & Gauranlen Trees Reworked (redmattis.dryads)
    // Fixes: Dryad.CompNewTreeConnection.DeleteConnection (verified singular namespace Dryad).
    // =========================================================================
    [MpCompatFor("redmattis.dryads")]
    public class AuditT2_DryadsReworked
    {
        private static Type compType;
        private static MethodInfo deleteConnM;

        public AuditT2_DryadsReworked(ModContentPack mod)
        {
            try
            {
                compType = AccessTools.TypeByName("Dryad.CompNewTreeConnection") ?? AccessTools.TypeByName("Dryads.CompNewTreeConnection");
                deleteConnM = compType == null ? null : AccessTools.DeclaredMethod(compType, "DeleteConnection");
                if (deleteConnM == null)
                {
                    Track2UiLog.Warn("Dryads Reworked", "CompNewTreeConnection.DeleteConnection not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_DryadsReworked), nameof(SyncDeleteConnection)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(deleteConnM, prefix: new HarmonyMethod(typeof(AuditT2_DryadsReworked), nameof(PreDeleteConnection)));
                Track2UiLog.Ok("Dryads Reworked", "CompNewTreeConnection.DeleteConnection synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Dryads Reworked", "setup", e);
            }
        }

        private static bool PreDeleteConnection(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncDeleteConnection(__instance);
            return false;
        }
        private static void SyncDeleteConnection(ThingComp comp)
        {
            if (comp != null && compType.IsInstanceOfType(comp)) deleteConnM.Invoke(comp, null);
        }
    }

    // =========================================================================
    // 13d. Medieval Visible Pants Addon (aqued.medievalpants) & CVN Mechanoid Warfare Core (shunthewitch.cvnmechanoidwarfarecore)
    // Fixes: ApparelSwitch.CompSwitchApparel.TrySwitchApparel (covers both GetFloatMenuOptions and CompGetWornGizmosExtra).
    // =========================================================================
    [MpCompatFor("aqued.medievalpants")]
    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    public class AuditT2_ApparelSwitch
    {
        private static bool initialized;
        private static Type compType, modType;
        private static PropertyInfo propsProp, pawnProp;
        private static FieldInfo apparelListF, curOptF, ticksF, jobDefF;
        private static MethodInfo switchM;

        public AuditT2_ApparelSwitch(ModContentPack mod)
        {
            if (initialized) return;
            try
            {
                compType = AccessTools.TypeByName("ApparelSwitch.CompSwitchApparel");
                modType = AccessTools.TypeByName("ApparelSwitch.ApparelSwitchMod");
                if (compType == null)
                {
                    Track2UiLog.Warn("ApparelSwitch", "ApparelSwitch.CompSwitchApparel not found, skipping");
                    return;
                }
                propsProp = AccessTools.Property(compType, "Props");
                pawnProp = AccessTools.Property(compType, "Pawn");
                apparelListF = propsProp == null ? null : AccessTools.Field(propsProp.PropertyType, "apparelToSwitch");
                curOptF = AccessTools.Field(compType, "curApparelSwitchOption");
                switchM = AccessTools.DeclaredMethod(compType, "SwitchApparel");
                jobDefF = modType == null ? null : AccessTools.Field(modType, "AS_SwitchApparel");
                var trySwitchM = AccessTools.DeclaredMethod(compType, "TrySwitchApparel");

                if (trySwitchM == null || propsProp == null || pawnProp == null || apparelListF == null || curOptF == null || switchM == null)
                {
                    Track2UiLog.Warn("ApparelSwitch", "CompSwitchApparel members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_ApparelSwitch), nameof(SyncSwitchApparel)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(trySwitchM, prefix: new HarmonyMethod(typeof(AuditT2_ApparelSwitch), nameof(PreTrySwitchApparel)) { priority = Priority.First });
                initialized = true;
                Track2UiLog.Ok("ApparelSwitch", "CompSwitchApparel.TrySwitchApparel (float menu + worn gizmo) synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("ApparelSwitch", "setup", e);
            }
        }

        private static bool PreTrySwitchApparel(ThingComp __instance, object apparelSwitchOption)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            if (__instance == null || apparelSwitchOption == null) return false;
            var props = propsProp.GetValue(__instance);
            if (props == null || apparelListF.GetValue(props) is not IList list) return false;
            int idx = list.IndexOf(apparelSwitchOption);
            if (idx < 0) return false;
            SyncSwitchApparel(__instance, idx);
            return false;
        }

        private static void SyncSwitchApparel(ThingComp comp, int optionIndex)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !compType.IsInstanceOfType(comp)) return;
            var pawn = pawnProp.GetValue(comp) as Pawn;
            if (pawn == null || pawn.Destroyed || pawn.Dead || pawn.apparel == null) return;
            if (comp.parent is not Apparel ap || !pawn.apparel.WornApparel.Contains(ap)) return;
            var props = propsProp.GetValue(comp);
            if (props == null || apparelListF.GetValue(props) is not IList list || optionIndex < 0 || optionIndex >= list.Count)
                return;
            var opt = list[optionIndex];
            if (opt == null) return;
            ticksF ??= AccessTools.Field(opt.GetType(), "ticksToSwitchApparel");
            int ticks = ticksF != null ? (int)ticksF.GetValue(opt) : 0;
            if (ticks > 0)
            {
                curOptF.SetValue(comp, opt);
                var jobDef = jobDefF?.GetValue(null) as JobDef;
                if (jobDef != null)
                    pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(jobDef, comp.parent), JobTag.Misc, false);
            }
            else
            {
                switchM.Invoke(comp, new[] { opt });
            }
        }
    }

    // =========================================================================
    // 13e. Shipcracker Warcasket (shunter.shipcrackerwarcasket)
    // Fixes: Ability_BreachJump.GetBlastToggleGizmo (landingBlast toggle).
    // =========================================================================
    [MpCompatFor("shunter.shipcrackerwarcasket")]
    public class AuditT2_ShipcrackerWarcasket
    {
        private static Type abType;
        private static FieldInfo landingBlastF;

        public AuditT2_ShipcrackerWarcasket(ModContentPack mod)
        {
            try
            {
                abType = AccessTools.TypeByName("ShipcrackerWarcasket.Ability_BreachJump");
                landingBlastF = abType == null ? null : AccessTools.Field(abType, "landingBlast");
                var gz = abType == null ? null : AccessTools.DeclaredMethod(abType, "GetBlastToggleGizmo");
                if (gz == null || landingBlastF == null)
                {
                    Track2UiLog.Warn("Shipcracker Warcasket", "Ability_BreachJump not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_ShipcrackerWarcasket), nameof(SyncLandingBlast)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_ShipcrackerWarcasket), nameof(PostBlastGizmo)));
                Track2UiLog.Ok("Shipcracker Warcasket", "Ability_BreachJump.landingBlast synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Shipcracker Warcasket", "setup", e);
            }
        }

        private static void PostBlastGizmo(object __instance, Gizmo __result)
        {
            if (__result is not Command_Toggle toggle || toggle.toggleAction == null) return;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            var def = AccessTools.Field(__instance.GetType(), "def")?.GetValue(__instance) as Def;
            if (pawn == null || def == null) return;
            var orig = toggle.toggleAction;
            toggle.toggleAction = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                SyncLandingBlast(pawn, def.defName, !(bool)landingBlastF.GetValue(__instance));
            };
        }

        private static void SyncLandingBlast(Pawn pawn, string defName, bool val)
        {
            object ab = Track2UiLog.FindVefAbility(pawn, defName, abType) ?? (object)Track2UiLog.FindVanillaAbility(pawn, defName);
            if (ab != null && abType.IsInstanceOfType(ab))
                landingBlastF.SetValue(ab, val);
        }
    }

    // =========================================================================
    // 13f. Overlord Warcasket (shunter.overlordwarcasket)
    // Fixes: CompMechResurrector.TargetCharges setter + PatchPushPopRand on
    // CompMechStunPulse.PlayDisplay.
    // =========================================================================
    [MpCompatFor("shunter.overlordwarcasket")]
    public class AuditT2_OverlordWarcasket
    {
        private static Type resType;
        private static MethodInfo setTargetChargesM;

        public AuditT2_OverlordWarcasket(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                resType = AccessTools.TypeByName("OverlordWarcasket.CompMechResurrector");
                setTargetChargesM = resType == null ? null : AccessTools.PropertySetter(resType, "TargetCharges");
                if (setTargetChargesM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_OverlordWarcasket), nameof(SyncTargetCharges)).CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(setTargetChargesM, prefix: new HarmonyMethod(typeof(AuditT2_OverlordWarcasket), nameof(PreSetTargetCharges)));
                    patched++;
                }
                if (AccessTools.Method("OverlordWarcasket.CompMechStunPulse:PlayDisplay") != null)
                {
                    PatchingUtilities.PatchPushPopRand("OverlordWarcasket.CompMechStunPulse:PlayDisplay");
                    patched++;
                }
                Track2UiLog.Ok("Overlord Warcasket", $"synced {patched} resurrector/stun hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Overlord Warcasket", "setup", e);
            }
        }

        private static bool PreSetTargetCharges(ThingComp __instance, int value)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncTargetCharges(__instance, value);
            return false;
        }
        private static void SyncTargetCharges(ThingComp comp, int value)
        {
            if (comp != null && resType.IsInstanceOfType(comp))
                setTargetChargesM.Invoke(comp, new object[] { value });
        }
    }

    // =========================================================================
    // 13g. Hemophage Warcasket (shunter.hemophagewarcasket)
    // Fixes: Ability_HemogenRush.Toggle.
    // =========================================================================
    [MpCompatFor("shunter.hemophagewarcasket")]
    public class AuditT2_HemophageWarcasket
    {
        private static Type abType;
        private static MethodInfo toggleM;

        public AuditT2_HemophageWarcasket(ModContentPack mod)
        {
            try
            {
                abType = AccessTools.TypeByName("HemophageWarcasket.Ability_HemogenRush");
                toggleM = abType == null ? null : AccessTools.DeclaredMethod(abType, "Toggle");
                if (toggleM == null)
                {
                    Track2UiLog.Warn("Hemophage Warcasket", "Ability_HemogenRush.Toggle not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditT2_HemophageWarcasket), nameof(SyncToggleHemogenRush)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(toggleM, prefix: new HarmonyMethod(typeof(AuditT2_HemophageWarcasket), nameof(PreToggle)));
                Track2UiLog.Ok("Hemophage Warcasket", "Ability_HemogenRush.Toggle synced");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Hemophage Warcasket", "setup", e);
            }
        }

        private static bool PreToggle(object __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            var def = AccessTools.Field(__instance.GetType(), "def")?.GetValue(__instance) as Def;
            if (pawn == null || def == null) return true;
            SyncToggleHemogenRush(pawn, def.defName);
            return false;
        }
        private static void SyncToggleHemogenRush(Pawn pawn, string defName)
        {
            object ab = Track2UiLog.FindVefAbility(pawn, defName, abType) ?? (object)Track2UiLog.FindVanillaAbility(pawn, defName);
            if (ab != null && abType.IsInstanceOfType(ab))
                toggleM.Invoke(ab, null);
        }
    }

    // =========================================================================
    // 14a. Museums + Hospitality Integration (nightmare.museums)
    // Fixes: Building_TourGatherSpot cancel tour, ThingComp_WatchableMuseumBuilding
    // (ToggleWatchableGizmo, ChangeProviderTypeTo), Designator_AddDisplayWatchCell &
    // Designator_RemoveDisplayWatchCell (verified namespace Museums),
    // ThingComp_SelectableExtraGraphic, MuseumsIntegration_Hospitality StartTour.
    // =========================================================================
    [MpCompatFor("nightmare.museums")]
    public class AuditT2_NightmareMuseums
    {
        private static Type gatherSpotType, watchableCompType, cellProvType, addDesigType, remDesigType, extraGfxType, hospPatchType;
        private static FieldInfo isWatchableF, cellProviderF, activeExtraGfxF;
        private static PropertyInfo cellProviderProp, extraGfxPropsProp;
        private static MethodInfo makeProviderM, addCellM, remCellM, hospStartTourM;

        public AuditT2_NightmareMuseums(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                gatherSpotType = AccessTools.TypeByName("Museums.Building_TourGatherSpot");
                watchableCompType = AccessTools.TypeByName("Museums.ThingComp_WatchableMuseumBuilding");
                cellProvType = AccessTools.TypeByName("Museums.WatchableCellProvider");
                addDesigType = AccessTools.TypeByName("Museums.Designator_AddDisplayWatchCell");
                remDesigType = AccessTools.TypeByName("Museums.Designator_RemoveDisplayWatchCell");
                extraGfxType = AccessTools.TypeByName("Museums.ThingComp_SelectableExtraGraphic");
                hospPatchType = AccessTools.TypeByName("MuseumsIntegration_Hospitality.Patch_Building_TourGatherSpot");

                if (gatherSpotType != null)
                {
                    var gz = AccessTools.DeclaredMethod(gatherSpotType, "GetGizmos");
                    if (gz != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_NightmareMuseums), nameof(SyncCancelMuseumTour)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PostGatherSpotGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (watchableCompType != null)
                {
                    isWatchableF = AccessTools.Field(watchableCompType, "isAllowedToBeWatched");
                    cellProviderF = AccessTools.Field(watchableCompType, "_cellProvider");
                    cellProviderProp = AccessTools.Property(watchableCompType, "CellProvider");
                    makeProviderM = cellProvType == null ? null : AccessTools.Method(cellProvType, "MakeProvider");
                    addCellM = cellProvType == null ? null : AccessTools.Method(cellProvType, "AddAbsoluteCell", new[] { typeof(IntVec3) });
                    remCellM = cellProvType == null ? null : AccessTools.Method(cellProvType, "RemoveAbsoluteCell", new[] { typeof(IntVec3) });

                    var toggleProp = AccessTools.PropertyGetter(watchableCompType, "ToggleWatchableGizmo");
                    if (toggleProp != null && isWatchableF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_NightmareMuseums), nameof(SyncToggleWatchable)).CancelIfAnyArgNull();
                        h.Patch(toggleProp, postfix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PostToggleWatchableGizmo)));
                        patched++;
                    }
                    var chgProvM = AccessTools.DeclaredMethod(watchableCompType, "ChangeProviderTypeTo", new[] { typeof(Type) });
                    if (chgProvM != null && cellProviderF != null && makeProviderM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_NightmareMuseums), nameof(SyncChangeProviderType));
                        h.Patch(chgProvM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PreChangeProviderType)));
                        patched++;
                    }
                    if (cellProviderProp != null && addCellM != null && remCellM != null)
                    {
                        var addM = addDesigType == null ? null : AccessTools.DeclaredMethod(addDesigType, "DesignateSingleCell", new[] { typeof(IntVec3) });
                        var remM = remDesigType == null ? null : AccessTools.DeclaredMethod(remDesigType, "DesignateSingleCell", new[] { typeof(IntVec3) });
                        if (addM != null || remM != null)
                        {
                            MP.RegisterSyncMethod(typeof(AuditT2_NightmareMuseums), nameof(SyncModifyWatchCell));
                            MP.RegisterSyncMethod(typeof(AuditT2_NightmareMuseums), nameof(SyncModifyWatchCells));
                            if (addM != null) h.Patch(addM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PreAddWatchCell)) { priority = Priority.First + 2 });
                            if (remM != null) h.Patch(remM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PreRemWatchCell)) { priority = Priority.First + 2 });
                            var multiM = AccessTools.DeclaredMethod(typeof(Designator), nameof(Designator.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) });
                            if (multiM != null)
                                h.Patch(multiM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PreMultiWatchCells)) { priority = Priority.First + 2 });
                            patched++;
                        }
                    }
                }

                if (extraGfxType != null)
                {
                    activeExtraGfxF = AccessTools.Field(extraGfxType, "activeSelectableExtraGraphic");
                    extraGfxPropsProp = AccessTools.Property(extraGfxType, "Props");
                    var openMenuM = AccessTools.DeclaredMethod(extraGfxType, "OpenFloatMenu");
                    if (openMenuM != null && activeExtraGfxF != null && extraGfxPropsProp != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_NightmareMuseums), nameof(SyncExtraGraphic)).CancelIfAnyArgNull();
                        h.Patch(openMenuM, postfix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PostExtraGfxFloatMenu)));
                        patched++;
                    }
                }

                if (hospPatchType != null)
                {
                    hospStartTourM = AccessTools.DeclaredMethod(hospPatchType, "StartTour");
                    if (hospStartTourM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_NightmareMuseums), nameof(SyncHospStartTour)).CancelIfAnyArgNull();
                        h.Patch(hospStartTourM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareMuseums), nameof(PreHospStartTour)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Museums", $"synced {patched} museum/hospitality hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Museums", "setup", e);
            }
        }

        private static IEnumerable<Gizmo> PostGatherSpotGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && cmd.icon == TexCommand.ClearPrioritizedWork)
                {
                    var spot = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncCancelMuseumTour(spot);
                    };
                }
                yield return g;
            }
        }
        private static void SyncCancelMuseumTour(Thing spot)
        {
            if (spot?.Map == null || !gatherSpotType.IsInstanceOfType(spot)) return;
            var lords = spot.Map.lordManager?.lords;
            if (lords == null) return;
            var tourJobType = AccessTools.TypeByName("Museums.LordJob_Joinable_GuidedMuseumTour")
                ?? AccessTools.TypeByName("Museums.GuidedTour.LordJob_GuidedTour")
                ?? AccessTools.TypeByName("Museums.LordJob_GuidedTour");
            for (int i = 0; i < lords.Count; i++)
            {
                var lj = lords[i]?.LordJob;
                if (lj != null && (tourJobType == null ? (lj.GetType().Name.Contains("GuidedTour") || lj.GetType().Name.Contains("GuidedMuseumTour")) : tourJobType.IsInstanceOfType(lj)))
                {
                    var td = AccessTools.Property(lj.GetType(), "TourData")?.GetValue(lj) ?? AccessTools.Field(lj.GetType(), "tourData")?.GetValue(lj);
                    if (td != null)
                    {
                        var spotRef = AccessTools.Property(td.GetType(), "GatherSpot")?.GetValue(td) ?? AccessTools.Field(td.GetType(), "gatherSpot")?.GetValue(td);
                        if (spotRef == null || ReferenceEquals(spotRef, spot))
                            AccessTools.Property(td.GetType(), "IsManuallyCancelled")?.SetValue(td, true);
                    }
                }
            }
        }

        private static void PostToggleWatchableGizmo(ThingComp __instance, Gizmo __result)
        {
            if (__result is Command_Toggle toggle && toggle.toggleAction != null)
            {
                var comp = __instance;
                var orig = toggle.toggleAction;
                toggle.toggleAction = () =>
                {
                    if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                    SyncToggleWatchable(comp, !(bool)isWatchableF.GetValue(comp));
                };
            }
        }
        private static void SyncToggleWatchable(ThingComp comp, bool val)
        {
            if (comp != null && watchableCompType.IsInstanceOfType(comp))
                isWatchableF.SetValue(comp, val);
        }

        private static List<Thing> GetSelectedWatchableThings()
        {
            var list = new List<Thing>();
            if (Find.Selector?.SelectedObjects == null) return list;
            foreach (var obj in Find.Selector.SelectedObjects)
                if (obj is ThingWithComps twc && Track2UiLog.FindCompByType(twc, watchableCompType) != null)
                    list.Add(twc);
            return list;
        }

        private static bool PreChangeProviderType(Type type)
        {
            if (!Track2UiLog.ShouldSyncDirect() || type == null) return true;
            var things = GetSelectedWatchableThings();
            if (things.Count > 0)
                SyncChangeProviderType(things, type.FullName);
            return false;
        }
        private static void SyncChangeProviderType(List<Thing> things, string typeFullName)
        {
            if (things == null || string.IsNullOrEmpty(typeFullName)) return;
            var t = AccessTools.TypeByName(typeFullName);
            if (t == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                var comp = Track2UiLog.FindCompByType(things[i], watchableCompType);
                if (comp != null)
                    cellProviderF.SetValue(comp, makeProviderM.Invoke(null, new object[] { t, comp.parent }));
            }
        }

        private static bool PreAddWatchCell(IntVec3 c) => InterceptWatchCell(c, true);
        private static bool PreRemWatchCell(IntVec3 c) => InterceptWatchCell(c, false);
        private static bool InterceptWatchCell(IntVec3 c, bool add)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            var things = GetSelectedWatchableThings();
            if (things.Count > 0)
                SyncModifyWatchCell(things, c, add);
            return false;
        }
        private static void SyncModifyWatchCell(List<Thing> things, IntVec3 c, bool add)
        {
            if (things == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                var comp = Track2UiLog.FindCompByType(things[i], watchableCompType);
                var prov = comp == null ? null : cellProviderProp.GetValue(comp);
                if (prov == null) continue;
                if (add) addCellM.Invoke(prov, new object[] { c });
                else remCellM.Invoke(prov, new object[] { c });
            }
        }
        private static bool PreMultiWatchCells(Designator __instance, IEnumerable<IntVec3> cells)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null || cells == null) return true;
            bool isAdd = addDesigType != null && addDesigType.IsInstanceOfType(__instance);
            bool isRem = !isAdd && remDesigType != null && remDesigType.IsInstanceOfType(__instance);
            if (!isAdd && !isRem) return true;
            var things = GetSelectedWatchableThings();
            var cellList = cells.ToList();
            if (things.Count > 0 && cellList.Count > 0)
                SyncModifyWatchCells(things, cellList, isAdd);
            return false;
        }
        private static void SyncModifyWatchCells(List<Thing> things, List<IntVec3> cells, bool add)
        {
            if (things == null || cells == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                var comp = Track2UiLog.FindCompByType(things[i], watchableCompType);
                var prov = comp == null ? null : cellProviderProp.GetValue(comp);
                if (prov == null) continue;
                for (int k = 0; k < cells.Count; k++)
                {
                    if (add) addCellM.Invoke(prov, new object[] { cells[k] });
                    else remCellM.Invoke(prov, new object[] { cells[k] });
                }
            }
        }

        private static void PostExtraGfxFloatMenu(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null) return;
            var windows = Find.WindowStack?.Windows;
            if (windows == null || windows.Count == 0 || windows[windows.Count - 1] is not FloatMenu menu || menu.options == null)
                return;
            var comp = __instance;
            var props = extraGfxPropsProp.GetValue(comp);
            var entries = props == null ? null : (AccessTools.Field(props.GetType(), "selectableExtraGraphics")?.GetValue(props) as IList
                ?? AccessTools.Field(props.GetType(), "extraGraphics")?.GetValue(props) as IList);
            for (int i = 0; i < menu.options.Count; i++)
            {
                var opt = menu.options[i];
                if (opt?.action == null) continue;
                var origOpt = opt.action;
                opt.action = () =>
                {
                    if (!Track2UiLog.ShouldSyncDirect()) { origOpt(); return; }
                    var before = activeExtraGfxF.GetValue(comp);
                    origOpt();
                    var after = activeExtraGfxF.GetValue(comp);
                    if (!ReferenceEquals(after, before))
                    {
                        activeExtraGfxF.SetValue(comp, before);
                        int idx = after == null ? -1 : (entries != null ? entries.IndexOf(after) : -1);
                        if (after == null || idx >= 0)
                            SyncExtraGraphic(comp, idx);
                    }
                };
            }
        }
        private static void SyncExtraGraphic(ThingComp comp, int idx)
        {
            if (comp == null || !extraGfxType.IsInstanceOfType(comp)) return;
            if (idx < 0)
            {
                activeExtraGfxF.SetValue(comp, null);
                return;
            }
            var props = extraGfxPropsProp.GetValue(comp);
            var entries = props == null ? null : (AccessTools.Field(props.GetType(), "selectableExtraGraphics")?.GetValue(props) as IList
                ?? AccessTools.Field(props.GetType(), "extraGraphics")?.GetValue(props) as IList);
            if (entries != null && idx < entries.Count)
                activeExtraGfxF.SetValue(comp, entries[idx]);
        }

        private static bool PreHospStartTour(Thing gatherSpot)
        {
            if (!Track2UiLog.ShouldSyncDirect() || gatherSpot == null) return true;
            SyncHospStartTour(gatherSpot);
            return false;
        }
        private static void SyncHospStartTour(Thing gatherSpot)
        {
            if (gatherSpot != null && !gatherSpot.Destroyed && gatherSpotType.IsInstanceOfType(gatherSpot))
                hospStartTourM.Invoke(null, new object[] { gatherSpot });
        }
    }

    // =========================================================================
    // 14b. Nightmare Core (nightmare.core)
    // Fixes: MapComponent_AutoHaulTracker.ScheduleFill & ScheduleEmpty (shared
    // by NightmareCore displays AND Aquariums!).
    // =========================================================================
    [MpCompatFor("nightmare.core")]
    public class AuditT2_NightmareCore
    {
        private static Type trackerType;
        private static MethodInfo schedFillM, schedEmptyM;

        public AuditT2_NightmareCore(ModContentPack mod)
        {
            try
            {
                trackerType = AccessTools.TypeByName("NightmareCore.MapComponent_AutoHaulTracker");
                if (trackerType == null)
                {
                    Track2UiLog.Warn("Nightmare Core", "MapComponent_AutoHaulTracker not found, skipping");
                    return;
                }
                schedFillM = AccessTools.DeclaredMethod(trackerType, "ScheduleFill", new[] { typeof(Building), typeof(Thing) });
                schedEmptyM = AccessTools.DeclaredMethod(trackerType, "ScheduleEmpty", new[] { typeof(Building), typeof(Thing) });

                int patched = 0;
                if (schedFillM != null || schedEmptyM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_NightmareCore), nameof(SyncAutoHaul)).CancelIfAnyArgNull();
                    if (schedFillM != null)
                    {
                        MpCompat.harmony.Patch(schedFillM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareCore), nameof(PreScheduleFill)));
                        patched++;
                    }
                    if (schedEmptyM != null)
                    {
                        MpCompat.harmony.Patch(schedEmptyM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareCore), nameof(PreScheduleEmpty)));
                        patched++;
                    }
                }
                Track2UiLog.Ok("Nightmare Core", $"synced {patched} AutoHaulTracker hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Nightmare Core", "setup", e);
            }
        }

        private static bool PreScheduleFill(MapComponent __instance, Building building, Thing fillThing)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance?.map == null || building == null || fillThing == null) return true;
            SyncAutoHaul(__instance.map, building, fillThing, true);
            return false;
        }
        private static bool PreScheduleEmpty(MapComponent __instance, Building building, Thing emptyThing)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance?.map == null || building == null || emptyThing == null) return true;
            SyncAutoHaul(__instance.map, building, emptyThing, false);
            return false;
        }
        private static void SyncAutoHaul(Map map, Thing buildingObj, Thing item, bool fill)
        {
            if (map == null || buildingObj is not Building building || item == null) return;
            var mc = map.GetComponent(trackerType);
            if (mc == null) return;
            if (fill) schedFillM?.Invoke(mc, new object[] { building, item });
            else schedEmptyM?.Invoke(mc, new object[] { building, item });
        }
    }

    // =========================================================================
    // 14c. Aquariums (nightmare.aquariums)
    // Fixes: HygieneGizmo (isAllowedToClean + autoCleanThresholdRange),
    // NutrientContentGizmo (targetNutrition), PatchPushPopRand on UI Randomize(),
    // ThingComp_CustomizableFishTank.RemoveAllDecorations.
    // (Note: Tank ScheduleFill/ScheduleEmpty are fixed via AuditT2_NightmareCore.)
    // =========================================================================
    [MpCompatFor("nightmare.aquariums")]
    public class AuditT2_NightmareAquariums
    {
        private static Type hygieneGizType, nutrientGizType, customTankType;
        private static FieldInfo hygProviderF, isAllowedCleanF, autoCleanRangeF, nutProviderF, targetNutF;
        private static MethodInfo removeAllDecoM;

        public AuditT2_NightmareAquariums(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                hygieneGizType = AccessTools.TypeByName("Aquariums.HygieneGizmo");
                if (hygieneGizType != null)
                {
                    hygProviderF = AccessTools.Field(hygieneGizType, "provider");
                    var provType = hygProviderF?.FieldType;
                    isAllowedCleanF = provType == null ? null : AccessTools.Field(provType, "isAllowedToClean");
                    autoCleanRangeF = provType == null ? null : AccessTools.Field(provType, "autoCleanThresholdRange");
                    var onGuiM = AccessTools.DeclaredMethod(hygieneGizType, "GizmoOnGUI");
                    if (onGuiM != null && isAllowedCleanF != null && autoCleanRangeF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_NightmareAquariums), nameof(SyncHygiene)).CancelIfAnyArgNull();
                        h.Patch(onGuiM,
                            prefix: new HarmonyMethod(typeof(AuditT2_NightmareAquariums), nameof(PreHygieneGui)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_NightmareAquariums), nameof(FinalHygieneGui)));
                        patched++;
                    }
                }

                var nutCompType = AccessTools.TypeByName("Aquariums.ThingComp_TankNutritionProvider");
                nutrientGizType = nutCompType == null ? null : AccessTools.Inner(nutCompType, "NutrientContentGizmo");
                if (nutrientGizType != null && nutCompType != null)
                {
                    nutProviderF = AccessTools.Field(nutrientGizType, "providerComp");
                    targetNutF = AccessTools.Field(nutCompType, "targetNutrition");
                    var onGuiM = AccessTools.DeclaredMethod(nutrientGizType, "GizmoOnGUI");
                    if (onGuiM != null && nutProviderF != null && targetNutF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_NightmareAquariums), nameof(SyncTargetNutrition)).CancelIfAnyArgNull();
                        h.Patch(onGuiM,
                            prefix: new HarmonyMethod(typeof(AuditT2_NightmareAquariums), nameof(PreNutrientGui)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_NightmareAquariums), nameof(FinalNutrientGui)));
                        patched++;
                    }
                }

                // UI-thread Randomize() RNG isolation
                if (AccessTools.Method("Aquariums.ThingComp_CustomizableFishTank:Randomize") != null)
                {
                    PatchingUtilities.PatchPushPopRand("Aquariums.ThingComp_CustomizableFishTank:Randomize");
                    patched++;
                }
                if (AccessTools.Method("Aquariums.FishTankDecorationDef:Randomize") != null)
                {
                    PatchingUtilities.PatchPushPopRand("Aquariums.FishTankDecorationDef:Randomize");
                    patched++;
                }

                customTankType = AccessTools.TypeByName("Aquariums.ThingComp_CustomizableFishTank");
                removeAllDecoM = customTankType == null ? null : AccessTools.DeclaredMethod(customTankType, "RemoveAllDecorations");
                if (removeAllDecoM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_NightmareAquariums), nameof(SyncRemoveAllDecorations)).CancelIfAnyArgNull();
                    h.Patch(removeAllDecoM, prefix: new HarmonyMethod(typeof(AuditT2_NightmareAquariums), nameof(PreRemoveAllDecorations)));
                    patched++;
                }

                Track2UiLog.Ok("Aquariums", $"synced {patched} hygiene/nutrition/deco/RNG hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Aquariums", "setup", e);
            }
        }

        private static void PreHygieneGui(object __instance, out (ThingComp comp, bool allow, FloatRange range) __state)
        {
            __state = (null, false, default);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            if (hygProviderF.GetValue(__instance) is ThingComp comp)
                __state = (comp, (bool)isAllowedCleanF.GetValue(comp), (FloatRange)autoCleanRangeF.GetValue(comp));
        }
        private static void FinalHygieneGui((ThingComp comp, bool allow, FloatRange range) __state)
        {
            if (__state.comp == null) return;
            bool aAllow = (bool)isAllowedCleanF.GetValue(__state.comp);
            var aRange = (FloatRange)autoCleanRangeF.GetValue(__state.comp);
            if (aAllow != __state.allow || !Mathf.Approximately(aRange.min, __state.range.min) || !Mathf.Approximately(aRange.max, __state.range.max))
            {
                isAllowedCleanF.SetValue(__state.comp, __state.allow);
                autoCleanRangeF.SetValue(__state.comp, __state.range);
                SyncHygiene(__state.comp, aAllow, aRange.min, aRange.max);
            }
        }
        private static void SyncHygiene(ThingComp comp, bool allow, float min, float max)
        {
            if (comp == null) return;
            isAllowedCleanF.SetValue(comp, allow);
            autoCleanRangeF.SetValue(comp, new FloatRange(min, max));
        }

        private static void PreNutrientGui(object __instance, out (ThingComp comp, float target) __state)
        {
            __state = (null, 0f);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            if (nutProviderF.GetValue(__instance) is ThingComp comp)
                __state = (comp, (float)targetNutF.GetValue(comp));
        }
        private static void FinalNutrientGui((ThingComp comp, float target) __state)
        {
            if (__state.comp == null) return;
            float after = (float)targetNutF.GetValue(__state.comp);
            if (!Mathf.Approximately(after, __state.target))
            {
                targetNutF.SetValue(__state.comp, __state.target);
                SyncTargetNutrition(__state.comp, after);
            }
        }
        private static void SyncTargetNutrition(ThingComp comp, float target)
        {
            if (comp != null) targetNutF.SetValue(comp, target);
        }

        private static bool PreRemoveAllDecorations(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncRemoveAllDecorations(__instance);
            return false;
        }
        private static void SyncRemoveAllDecorations(ThingComp comp)
        {
            if (comp != null && customTankType.IsInstanceOfType(comp))
                removeAllDecoM.Invoke(comp, null);
        }
    }

    // =========================================================================
    // 14d. IVF Equality (kathanon.ivfequality)
    // Fixes: FarmState (hemogen/genes/ovumOrSperm + Update*), FertilizeWithComp,
    // SpermSample (FertilizeOvum, Cancel Insemination, AddSurgery).
    // =========================================================================
    [MpCompatFor("kathanon.ivfequality")]
    public class AuditT2_IvfEquality
    {
        private static Type farmStateType, fertWithType, spermType;
        private static FieldInfo fsPawnF, fsHemF, fsGenesF, fsOvumF, spermToInsemF;
        private static MethodInfo fsForM, updHemM, updGenesM, updOvumM, fertWithM, spermFertM;

        public AuditT2_IvfEquality(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                farmStateType = AccessTools.TypeByName("IVFEquality.FarmState");
                if (farmStateType != null)
                {
                    fsPawnF = AccessTools.Field(farmStateType, "pawn");
                    fsHemF = AccessTools.Field(farmStateType, "hemogen");
                    fsGenesF = AccessTools.Field(farmStateType, "genes");
                    fsOvumF = AccessTools.Field(farmStateType, "ovumOrSperm");
                    fsForM = AccessTools.DeclaredMethod(farmStateType, "For", new[] { typeof(Pawn) });
                    updHemM = AccessTools.DeclaredMethod(farmStateType, "UpdateHemogen", new[] { typeof(Pawn), typeof(bool) });
                    updGenesM = AccessTools.DeclaredMethod(farmStateType, "UpdateGenes", new[] { typeof(Pawn), typeof(bool) });
                    updOvumM = AccessTools.DeclaredMethod(farmStateType, "UpdateOvumOrSperm", new[] { typeof(Pawn), typeof(bool) });

                    if (fsForM != null && fsPawnF != null && fsHemF != null && fsGenesF != null && fsOvumF != null)
                    {
                        int ivfUpdPatched = 0;
                        if (updHemM != null || updGenesM != null || updOvumM != null)
                        {
                            MP.RegisterSyncMethod(typeof(AuditT2_IvfEquality), nameof(SyncFarmFlag)).CancelIfAnyArgNull();
                            if (updHemM != null) { h.Patch(updHemM, prefix: new HarmonyMethod(typeof(AuditT2_IvfEquality), nameof(PreUpdHem))); ivfUpdPatched++; }
                            if (updGenesM != null) { h.Patch(updGenesM, prefix: new HarmonyMethod(typeof(AuditT2_IvfEquality), nameof(PreUpdGenes))); ivfUpdPatched++; }
                            if (updOvumM != null) { h.Patch(updOvumM, prefix: new HarmonyMethod(typeof(AuditT2_IvfEquality), nameof(PreUpdOvum))); ivfUpdPatched++; }
                        }
                        if (ivfUpdPatched > 0)
                            patched++;
                        else
                            Track2UiLog.Warn("IVF Equality", "FarmState Update* methods not found (0/3 patched)");
                    }
                }

                fertWithType = AccessTools.TypeByName("IVFEquality.FertilizeWithComp");
                if (fertWithType != null)
                {
                    fertWithM = AccessTools.DeclaredMethod(fertWithType, "FertilizeWith");
                    if (fertWithM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_IvfEquality), nameof(SyncFertilizeWith));
                        h.Patch(fertWithM, prefix: new HarmonyMethod(typeof(AuditT2_IvfEquality), nameof(PreFertilizeWith)));
                        patched++;
                    }
                }

                spermType = AccessTools.TypeByName("IVFEquality.SpermSample");
                if (spermType != null)
                {
                    spermToInsemF = AccessTools.Field(spermType, "toInseminate");
                    spermFertM = AccessTools.DeclaredMethod(spermType, "FertilizeOvum");
                    if (spermFertM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_IvfEquality), nameof(SyncSpermFertilizeOvum));
                        h.Patch(spermFertM, prefix: new HarmonyMethod(typeof(AuditT2_IvfEquality), nameof(PreSpermFertilizeOvum)));
                        patched++;
                    }
                    var gz = AccessTools.DeclaredMethod(spermType, "GetGizmos");
                    if (gz != null && spermToInsemF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_IvfEquality), nameof(SyncSpermCancelInsem)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_IvfEquality), nameof(PostSpermGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                    var canInsemM = AccessTools.DeclaredMethod(spermType, "CanInseminateFloatOption");
                    if (canInsemM != null && spermToInsemF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_IvfEquality), nameof(SyncSpermSetInsem));
                        h.Patch(canInsemM, postfix: new HarmonyMethod(typeof(AuditT2_IvfEquality), nameof(PostCanInseminate)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("IVF Equality", $"synced {patched} farm/fertilize/inseminate hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("IVF Equality", "setup", e);
            }
        }

        private static bool PreUpdHem(Pawn pawn, bool add) => InterceptFarm(pawn, 0, add);
        private static bool PreUpdGenes(Pawn pawn, bool add) => InterceptFarm(pawn, 1, add);
        private static bool PreUpdOvum(Pawn pawn, bool add) => InterceptFarm(pawn, 2, add);
        private static bool InterceptFarm(Pawn pawn, int kind, bool add)
        {
            if (!Track2UiLog.ShouldSyncUi() || pawn == null) return true;
            SyncFarmFlag(pawn, kind, add);
            return false;
        }
        private static void SyncFarmFlag(Pawn pawn, int kind, bool add)
        {
            if (pawn == null || pawn.Destroyed) return;
            var fs = fsForM.Invoke(null, new object[] { pawn });
            if (fs == null) return;
            if (kind == 0) { fsHemF.SetValue(fs, add); updHemM?.Invoke(null, new object[] { pawn, add }); }
            else if (kind == 1) { fsGenesF.SetValue(fs, add); updGenesM?.Invoke(null, new object[] { pawn, add }); }
            else if (kind == 2) { fsOvumF.SetValue(fs, add); updOvumM?.Invoke(null, new object[] { pawn, add }); }
        }

        private static bool PreFertilizeWith(ThingComp __instance, LocalTargetInfo obj)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncFertilizeWith(__instance, obj.Thing);
            return false;
        }
        private static void SyncFertilizeWith(ThingComp comp, Thing sampleThing)
        {
            if (comp != null && fertWithType.IsInstanceOfType(comp))
                fertWithM.Invoke(comp, new object[] { new LocalTargetInfo(sampleThing) });
        }

        private static bool PreSpermFertilizeOvum(Thing __instance, LocalTargetInfo obj)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncSpermFertilizeOvum(__instance, obj.Thing);
            return false;
        }
        private static void SyncSpermFertilizeOvum(Thing sample, Thing ovum)
        {
            if (sample != null && spermType.IsInstanceOfType(sample))
                spermFertM.Invoke(sample, new object[] { new LocalTargetInfo(ovum) });
        }

        private static IEnumerable<Gizmo> PostSpermGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && spermToInsemF.GetValue(__instance) != null && cmd.activateSound == SoundDefOf.Designate_Cancel)
                {
                    var sample = __instance;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncSpermCancelInsem(sample);
                    };
                }
                yield return g;
            }
        }
        private static void SyncSpermCancelInsem(Thing sample)
        {
            if (sample == null || !spermType.IsInstanceOfType(sample)) return;
            var mother = spermToInsemF.GetValue(sample) as Pawn;
            var insemDef = DefDatabase<RecipeDef>.GetNamedSilentFail("kathanon_IVFEquality_Inseminate");
            if (mother?.BillStack != null && insemDef != null)
            {
                var bills = mother.BillStack.Bills;
                for (int i = bills.Count - 1; i >= 0; i--)
                    if (bills[i].recipe == insemDef)
                        mother.BillStack.Delete(bills[i]);
            }
            spermToInsemF.SetValue(sample, null);
        }

        private static void PostCanInseminate(Thing __instance, Pawn mother, FloatMenuOption __result)
        {
            if (__result?.action == null || __instance == null || mother == null) return;
            var sample = __instance;
            var orig = __result.action;
            __result.action = () =>
            {
                if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                var before = spermToInsemF.GetValue(sample) as Pawn;
                orig();
                var after = spermToInsemF.GetValue(sample) as Pawn;
                if (after != before)
                {
                    spermToInsemF.SetValue(sample, before);
                    SyncSpermSetInsem(sample, after);
                }
            };
        }
        private static void SyncSpermSetInsem(Thing sample, Pawn mother)
        {
            if (sample != null && spermType.IsInstanceOfType(sample))
                spermToInsemF.SetValue(sample, mother);
        }
    }

    // =========================================================================
    // 14e. Trader Ships (automatic.traderships)
    // Fixes: CompShip.SendAway & FulfillTradeRequest.
    // =========================================================================
    [MpCompatFor("automatic.traderships")]
    public class AuditT2_TraderShips
    {
        private static Type compShipType;
        private static MethodInfo sendAwayM, fulfillM;

        public AuditT2_TraderShips(ModContentPack mod)
        {
            try
            {
                compShipType = AccessTools.TypeByName("TraderShips.CompShip");
                if (compShipType == null)
                {
                    Track2UiLog.Warn("Trader Ships", "TraderShips.CompShip not found, skipping");
                    return;
                }
                sendAwayM = AccessTools.DeclaredMethod(compShipType, "SendAway");
                fulfillM = AccessTools.DeclaredMethod(compShipType, "FulfillTradeRequest");

                int patched = 0;
                if (sendAwayM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_TraderShips), nameof(SyncSendAway)).CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(sendAwayM, prefix: new HarmonyMethod(typeof(AuditT2_TraderShips), nameof(PreSendAway)));
                    patched++;
                }
                if (fulfillM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_TraderShips), nameof(SyncFulfillTradeRequest)).CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(fulfillM, prefix: new HarmonyMethod(typeof(AuditT2_TraderShips), nameof(PreFulfill)));
                    patched++;
                }
                Track2UiLog.Ok("Trader Ships", $"synced {patched} CompShip gizmo hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Trader Ships", "setup", e);
            }
        }

        private static bool PreSendAway(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncSendAway(__instance);
            return false;
        }
        private static void SyncSendAway(ThingComp comp)
        {
            if (comp != null && compShipType.IsInstanceOfType(comp)) sendAwayM.Invoke(comp, null);
        }

        private static bool PreFulfill(ThingComp __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncFulfillTradeRequest(__instance);
            return false;
        }
        private static void SyncFulfillTradeRequest(ThingComp comp)
        {
            if (comp != null && compShipType.IsInstanceOfType(comp)) fulfillM.Invoke(comp, null);
        }
    }

    // =========================================================================
    // 14f. Crypto Coffins Forked (echotidefish.cryptocoffinsforked)
    // Fixes: CryptoCoffinProduction Resume / Stop / Cancel / Complete.
    // =========================================================================
    [MpCompatFor("echotidefish.cryptocoffinsforked")]
    public class AuditT2_CryptoCoffins
    {
        private static Type coffinType, prodType;
        private static FieldInfo prodParentF;
        private static PropertyInfo coffinProdProp;
        private static MethodInfo resumeM, stopM, cancelM, completeM;

        public AuditT2_CryptoCoffins(ModContentPack mod)
        {
            try
            {
                coffinType = AccessTools.TypeByName("CC_CryptoCoffin.Building_CryptoCoffin");
                prodType = AccessTools.TypeByName("CC_CryptoCoffin.CryptoCoffinProduction");
                if (coffinType == null || prodType == null)
                {
                    Track2UiLog.Warn("Crypto Coffins", "Building_CryptoCoffin / CryptoCoffinProduction not found, skipping");
                    return;
                }
                prodParentF = AccessTools.Field(prodType, "parent");
                coffinProdProp = AccessTools.Property(coffinType, "Production");
                resumeM = AccessTools.DeclaredMethod(prodType, "Resume");
                stopM = AccessTools.DeclaredMethod(prodType, "Stop");
                cancelM = AccessTools.DeclaredMethod(prodType, "Cancel");
                completeM = AccessTools.DeclaredMethod(prodType, "Complete");

                if (prodParentF == null || coffinProdProp == null)
                {
                    Track2UiLog.Warn("Crypto Coffins", "parent/Production member not found, skipping");
                    return;
                }

                int patched = 0;
                MP.RegisterSyncMethod(typeof(AuditT2_CryptoCoffins), nameof(SyncProductionAction)).CancelIfAnyArgNull();
                var h = MpCompat.harmony;
                if (resumeM != null) { h.Patch(resumeM, prefix: new HarmonyMethod(typeof(AuditT2_CryptoCoffins), nameof(PreResume))); patched++; }
                if (stopM != null) { h.Patch(stopM, prefix: new HarmonyMethod(typeof(AuditT2_CryptoCoffins), nameof(PreStop))); patched++; }
                if (cancelM != null) { h.Patch(cancelM, prefix: new HarmonyMethod(typeof(AuditT2_CryptoCoffins), nameof(PreCancel))); patched++; }
                if (completeM != null) { h.Patch(completeM, prefix: new HarmonyMethod(typeof(AuditT2_CryptoCoffins), nameof(PreComplete))); patched++; }

                Track2UiLog.Ok("Crypto Coffins", $"synced {patched} production control hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Crypto Coffins", "setup", e);
            }
        }

        private static bool PreResume(object __instance) => InterceptProd(__instance, 0);
        private static bool PreStop(object __instance) => InterceptProd(__instance, 1);
        private static bool PreCancel(object __instance) => InterceptProd(__instance, 2);
        private static bool PreComplete(object __instance, ref bool __result)
        {
            if (!Track2UiLog.ShouldSyncUi()) return true;
            if (prodParentF.GetValue(__instance) is Thing coffin)
            {
                SyncProductionAction(coffin, 3);
                __result = true;
                return false;
            }
            return true;
        }
        private static bool InterceptProd(object prod, int kind)
        {
            if (!Track2UiLog.ShouldSyncUi()) return true;
            if (prodParentF.GetValue(prod) is Thing coffin)
            {
                SyncProductionAction(coffin, kind);
                return false;
            }
            return true;
        }
        private static void SyncProductionAction(Thing coffin, int kind)
        {
            if (coffin == null || coffin.Destroyed || !coffinType.IsInstanceOfType(coffin)) return;
            var prod = coffinProdProp.GetValue(coffin);
            if (prod == null) return;
            switch (kind)
            {
                case 0: resumeM?.Invoke(prod, null); break;
                case 1: stopM?.Invoke(prod, null); break;
                case 2: cancelM?.Invoke(prod, null); break;
                case 3: completeM?.Invoke(prod, null); break;
            }
        }
    }

    // =========================================================================
    // 14g. Trauma Team Missions (edelweisspirate.traumateammissions)
    // Fixes: Dialog_TraumaTeam (TryGenerateContract, tracker.registered Enlist/Retire,
    // TraumaTeamTrader.EnsureStock), ArrivalAction_ClientDistress SyncWorker.
    // =========================================================================
    [MpCompatFor("edelweisspirate.traumateammissions")]
    public class AuditT2_TraumaTeam
    {
        private static Type dlgType, trackerType, traderType, arrivalType;
        private static FieldInfo dlgPawnF, trackerRegF, arrivalSiteF;
        private static PropertyInfo trackerGetProp, traderGetProp;
        private static MethodInfo genContractM, ensureStockM;

        public AuditT2_TraumaTeam(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                dlgType = AccessTools.TypeByName("TraumaTeam.Dialog_TraumaTeam");
                trackerType = AccessTools.TypeByName("TraumaTeam.TraumaTeamRankTracker");
                traderType = AccessTools.TypeByName("TraumaTeam.TraumaTeamTrader");
                arrivalType = AccessTools.TypeByName("TraumaTeam.ArrivalAction_ClientDistress");

                if (trackerType != null)
                {
                    trackerGetProp = AccessTools.Property(trackerType, "Get");
                    trackerRegF = AccessTools.Field(trackerType, "registered");
                }
                if (traderType != null)
                {
                    traderGetProp = AccessTools.Property(traderType, "Get");
                    ensureStockM = AccessTools.DeclaredMethod(traderType, "EnsureStock", new[] { typeof(Map) });
                }

                if (dlgType != null)
                {
                    dlgPawnF = AccessTools.Field(dlgType, "pawn");
                    genContractM = AccessTools.DeclaredMethod(dlgType, "TryGenerateContract");
                    var drawCtrlM = AccessTools.DeclaredMethod(dlgType, "DrawControls");

                    if (genContractM != null && dlgPawnF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TraumaTeam), nameof(SyncGenerateContract));
                        h.Patch(genContractM, prefix: new HarmonyMethod(typeof(AuditT2_TraumaTeam), nameof(PreGenerateContract)));
                        patched++;
                    }
                    if (drawCtrlM != null && trackerRegF != null && trackerGetProp != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TraumaTeam), nameof(SyncSetRegistered));
                        h.Patch(drawCtrlM,
                            prefix: new HarmonyMethod(typeof(AuditT2_TraumaTeam), nameof(PreDrawControls)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_TraumaTeam), nameof(FinalDrawControls)));
                        patched++;
                    }
                }

                if (ensureStockM != null && traderGetProp != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditT2_TraumaTeam), nameof(SyncEnsureStock)).CancelIfAnyArgNull();
                    h.Patch(ensureStockM, prefix: new HarmonyMethod(typeof(AuditT2_TraumaTeam), nameof(PreEnsureStock)));
                    patched++;
                }

                if (arrivalType != null)
                {
                    arrivalSiteF = AccessTools.Field(arrivalType, "site");
                    if (arrivalSiteF != null)
                    {
                        MP.RegisterSyncWorker<TransportersArrivalAction>(SyncClientDistressArrival, arrivalType, isImplicit: false, shouldConstruct: true);
                        patched++;
                    }
                }

                Track2UiLog.Ok("Trauma Team", $"synced {patched} dialog/trader/arrival hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Trauma Team", "setup", e);
            }
        }

        private static bool PreGenerateContract(object __instance)
        {
            if (!Track2UiLog.ShouldSyncDirect()) return true;
            var pawn = dlgPawnF.GetValue(__instance) as Pawn;
            SyncGenerateContract(pawn);
            return false;
        }
        private static void SyncGenerateContract(Pawn pawn)
        {
            if (dlgType == null) return;
            var dummy = Activator.CreateInstance(dlgType, new object[] { pawn });
            genContractM.Invoke(dummy, null);
        }

        private static void PreDrawControls(object tracker, out (object tracker, bool beforeReg) __state)
        {
            __state = (null, false);
            if (!Track2UiLog.ShouldSyncDirect() || tracker == null) return;
            __state = (tracker, (bool)trackerRegF.GetValue(tracker));
        }
        private static void FinalDrawControls((object tracker, bool beforeReg) __state)
        {
            if (__state.tracker == null) return;
            bool after = (bool)trackerRegF.GetValue(__state.tracker);
            if (after != __state.beforeReg)
            {
                trackerRegF.SetValue(__state.tracker, __state.beforeReg);
                SyncSetRegistered(after);
            }
        }
        private static void SyncSetRegistered(bool reg)
        {
            var t = trackerGetProp?.GetValue(null);
            if (t != null) trackerRegF.SetValue(t, reg);
        }

        private static bool PreEnsureStock(Map map)
        {
            if (!Track2UiLog.ShouldSyncUi() || map == null) return true;
            SyncEnsureStock(map);
            return false;
        }
        private static void SyncEnsureStock(Map map)
        {
            var trader = traderGetProp?.GetValue(null);
            if (trader != null && map != null)
                ensureStockM.Invoke(trader, new object[] { map });
        }

        private static void SyncClientDistressArrival(SyncWorker sync, ref TransportersArrivalAction action)
        {
            if (sync.isWriting)
                sync.Write(arrivalSiteF.GetValue(action) as WorldObject);
            else
                arrivalSiteF.SetValue(action, sync.Read<WorldObject>() as Site);
        }
    }

    // =========================================================================
    // 14h. Sling Framework (yaroslav.slingframework)
    // Fixes: SlingApproach.GenerateLandingMap, SlingSkyfaller.Divert,
    // SlingTargeting.Recover skyfaller spawn commit.
    // (Note: SlingTradeDialog / SlingRouteWindow multi-step sessions noted in report.)
    // =========================================================================
    [MpCompatFor("yaroslav.slingframework")]
    public class AuditT2_SlingFramework
    {
        private static Type approachType, skyfallerType, targetingType, compSlingType;
        private static MethodInfo genLandingMapM, positionsM, configArrivalM;
        private static PropertyInfo slingLoadProp;
        private static FieldInfo sfVehicleF;

        public AuditT2_SlingFramework(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                approachType = AccessTools.TypeByName("CherokeeSling.SlingApproach");
                skyfallerType = AccessTools.TypeByName("CherokeeSling.SlingSkyfaller");
                targetingType = AccessTools.TypeByName("CherokeeSling.SlingTargeting");
                compSlingType = AccessTools.TypeByName("CherokeeSling.CompSling");

                if (approachType != null)
                {
                    genLandingMapM = AccessTools.DeclaredMethod(approachType, "GenerateLandingMap");
                    if (genLandingMapM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_SlingFramework), nameof(SyncGenerateLandingMap)).CancelIfAnyArgNull();
                        h.Patch(genLandingMapM, prefix: new HarmonyMethod(typeof(AuditT2_SlingFramework), nameof(PreGenLandingMap)));
                        patched++;
                    }
                }
                if (skyfallerType != null)
                {
                    // Vlad List 2 Row 52: Divert() is pure UI (opens SlingRouteWindow); moved InterruptApproach + route/targeter
                    // syncs to VladL2_SlingFrameworkFull in FieldV2VladList2SecABAndVehicles.cs.
                    configArrivalM = AccessTools.DeclaredMethod(skyfallerType, "ConfigureArrival");
                    sfVehicleF = AccessTools.Field(skyfallerType, "vehicle");
                }
                if (targetingType != null && compSlingType != null && skyfallerType != null && configArrivalM != null && sfVehicleF != null)
                {
                    slingLoadProp = AccessTools.Property(compSlingType, "Load");
                    positionsM = null;
                    foreach (var m in targetingType.GetMethods(AccessTools.allDeclared))
                    {
                        if (m.Name == "Positions" && m.GetParameters().Length == 4)
                        {
                            positionsM = m;
                            break;
                        }
                    }
                    var recoverM = AccessTools.DeclaredMethod(targetingType, "Recover");
                    if (recoverM != null && positionsM != null && slingLoadProp != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_SlingFramework), nameof(SyncSlingRecover)).CancelIfAnyArgNull();
                        h.Patch(recoverM, prefix: new HarmonyMethod(typeof(AuditT2_SlingFramework), nameof(PreSlingRecover)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Sling Framework", $"synced {patched} approach/divert/recover hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Sling Framework", "setup", e);
            }
        }

        private static bool PreGenLandingMap(WorldObject __instance)
        {
            if (!Track2UiLog.ShouldSyncDirect() || __instance == null) return true;
            SyncGenerateLandingMap(__instance);
            return false;
        }
        private static void SyncGenerateLandingMap(WorldObject approach)
        {
            if (approach != null && !approach.Destroyed && approachType.IsInstanceOfType(approach))
                genLandingMapM.Invoke(approach, null);
        }

        private static bool PreSlingRecover(Pawn carrier)
        {
            if (!Track2UiLog.ShouldSyncDirect() || carrier == null) return true;
            var comp = Track2UiLog.FindCompByType(carrier, compSlingType);
            var load = comp == null ? null : slingLoadProp.GetValue(comp) as Thing;
            if (load == null) return false;
            Action<IntVec3, Rot4, IntVec3, Rot4> cb = (drop, dr, land, lr) =>
            {
                SyncSlingRecover(carrier, drop, dr.AsByte, land, lr.AsByte);
            };
            var parms = positionsM.GetParameters();
            var args = new object[parms.Length];
            args[0] = carrier;
            args[1] = load;
            args[2] = carrier.Map;
            args[3] = cb;
            positionsM.Invoke(null, args);
            return false;
        }

        private static void SyncSlingRecover(Pawn carrier, IntVec3 drop, byte drByte, IntVec3 land, byte lrByte)
        {
            if (carrier == null || carrier.Destroyed || !carrier.Spawned || carrier.Map == null) return;
            var def = DefDatabase<ThingDef>.GetNamedSilentFail("CS_SlingSkyfaller");
            if (def == null) return;
            var sf = ThingMaker.MakeThing(def);
            if (sf == null || !skyfallerType.IsInstanceOfType(sf)) return;
            sfVehicleF.SetValue(sf, carrier);
            configArrivalM.Invoke(sf, new object[] { drop, new Rot4(drByte), land, new Rot4(lrByte) });
            GenSpawn.Spawn(sf, carrier.Position, carrier.Map, carrier.Rotation, WipeMode.Vanish, false, false);
        }
    }

    // =========================================================================
    // 14i. Tabula Rasa (neronix17.toolbox)
    // Shared framework fixes: Building_Switcher, Comp_ExtraGraphics, Comp_Recall,
    // Comp_Shield (radius/offsetX/offsetY/visibility/color), Comp_SlotLoadable
    // (TryGiveLoadSlotJob/TryEmptySlot/TryCancel), Comp_Teleporter (target +
    // TeleportToDestination), Comp_TransformThing, Comp_VerbSwitch,
    // Gene_HediffActivator, Dialog_NameThing (Comp_Renameable), ITab_Hologram,
    // ITab_Mining (MiningFilter).
    // =========================================================================
    [MpCompatFor("neronix17.toolbox")]
    public class AuditT2_TabulaRasa
    {
        private static Type switcherType, extraGfxType, recallType, shieldType, colourPickerType;
        private static Type slotLoadableType, teleporterType, transformType, verbSwitchType, geneActType;
        private static Type renameCompType, nameDlgType, holoCompType, holoTabType, miningTabType, miningCompType;

        private static MethodInfo switchBldgM, setGraphicM, setRadiusM, setOffXM, setOffYM;
        private static MethodInfo loadSlotM, emptySlotM, cancelSlotM, teleportToM, transformM, switchFireModeM, applyHediffM, resetHoloColorsM;
        private static FieldInfo recallTargetF, shieldShowF, shieldColorF, pickerShieldF, slotListF, tpTargetF;
        private static FieldInfo geneCooldownF, renameLabelF, dlgThingF, holoDefF, miningSettingsF, miningFilterF, miningAllowedDefsF;
        private static PropertyInfo extraGfxPropsProp, holoTabCompProp, miningTabSelProp;
        private static FieldInfo extraGfxListF;

        public AuditT2_TabulaRasa(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var h = MpCompat.harmony;

                switcherType = AccessTools.TypeByName("TabulaRasa.Building_Switcher");
                if (switcherType != null)
                {
                    switchBldgM = AccessTools.DeclaredMethod(switcherType, "SwitchBuilding");
                    if (switchBldgM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncSwitchBuilding)).CancelIfAnyArgNull();
                        h.Patch(switchBldgM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreSwitchBuilding)));
                        patched++;
                    }
                }

                extraGfxType = AccessTools.TypeByName("TabulaRasa.Comp_ExtraGraphics");
                if (extraGfxType != null)
                {
                    setGraphicM = AccessTools.DeclaredMethod(extraGfxType, "SetGraphic");
                    extraGfxPropsProp = AccessTools.Property(extraGfxType, "Props");
                    extraGfxListF = extraGfxPropsProp == null ? null : AccessTools.Field(extraGfxPropsProp.PropertyType, "extraGraphics");
                    if (setGraphicM != null && extraGfxPropsProp != null && extraGfxListF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncSetGraphic)).CancelIfAnyArgNull();
                        h.Patch(setGraphicM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreSetGraphic)));
                        patched++;
                    }
                }

                recallType = AccessTools.TypeByName("TabulaRasa.Comp_Recall");
                if (recallType != null)
                {
                    recallTargetF = AccessTools.Field(recallType, "target");
                    var optsM = AccessTools.DeclaredMethod(recallType, "DestinationFloatMenuOptions");
                    if (recallTargetF != null && optsM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncRecallTarget));
                        h.Patch(optsM, postfix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PostRecallOptions)) { priority = Priority.Last });
                        patched++;
                    }
                }

                shieldType = AccessTools.TypeByName("TabulaRasa.Comp_Shield");
                colourPickerType = AccessTools.TypeByName("TabulaRasa.Popup_ColourPicker");
                if (shieldType != null)
                {
                    setRadiusM = AccessTools.PropertySetter(shieldType, "SetShieldRadius");
                    setOffXM = AccessTools.PropertySetter(shieldType, "SetShieldOffsetX");
                    setOffYM = AccessTools.PropertySetter(shieldType, "SetShieldOffsetY");
                    shieldShowF = AccessTools.Field(shieldType, "showShieldToggle");
                    shieldColorF = AccessTools.Field(shieldType, "currentColor");
                    if (setRadiusM != null && setOffXM != null && setOffYM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncShieldInt)).CancelIfAnyArgNull();
                        h.Patch(setRadiusM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreShieldRadius)));
                        h.Patch(setOffXM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreShieldOffX)));
                        h.Patch(setOffYM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreShieldOffY)));
                        patched++;
                    }
                    var gz = AccessTools.DeclaredMethod(shieldType, "CompGetGizmosExtra");
                    if (gz != null && shieldShowF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncShieldToggle)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PostShieldGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                    if (colourPickerType != null && shieldColorF != null)
                    {
                        pickerShieldF = AccessTools.Field(colourPickerType, "shield");
                        var doWin = AccessTools.DeclaredMethod(colourPickerType, "DoWindowContents", new[] { typeof(Rect) });
                        if (doWin != null && pickerShieldF != null)
                        {
                            MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncShieldColor)).CancelIfAnyArgNull();
                            h.Patch(doWin,
                                prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreShieldColorPicker)),
                                finalizer: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(FinalShieldColorPicker)));
                            patched++;
                        }
                    }
                }

                slotLoadableType = AccessTools.TypeByName("TabulaRasa.Comp_SlotLoadable");
                if (slotLoadableType != null)
                {
                    slotListF = AccessTools.Field(slotLoadableType, "slots");
                    loadSlotM = AccessTools.DeclaredMethod(slotLoadableType, "TryGiveLoadSlotJob", new[] { typeof(Thing) });
                    emptySlotM = AccessTools.DeclaredMethod(slotLoadableType, "TryEmptySlot");
                    cancelSlotM = AccessTools.DeclaredMethod(slotLoadableType, "TryCancel");
                    if (loadSlotM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncLoadSlot)).CancelIfAnyArgNull();
                        h.Patch(loadSlotM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreLoadSlot)));
                        patched++;
                    }
                    if (emptySlotM != null && slotListF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncEmptySlot)).CancelIfAnyArgNull();
                        h.Patch(emptySlotM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreEmptySlot)));
                        patched++;
                    }
                    if (cancelSlotM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncCancelSlot)).CancelIfAnyArgNull();
                        h.Patch(cancelSlotM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreCancelSlot)));
                        patched++;
                    }
                }

                teleporterType = AccessTools.TypeByName("TabulaRasa.Comp_Teleporter");
                if (teleporterType != null)
                {
                    tpTargetF = AccessTools.Field(teleporterType, "target");
                    teleportToM = AccessTools.DeclaredMethod(teleporterType, "TeleportToDestination", new[] { typeof(Thing) });
                    if (teleportToM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncTeleportTo)).CancelIfAnyArgNull();
                        h.Patch(teleportToM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreTeleportTo)));
                        patched++;
                    }
                    var fmM = AccessTools.DeclaredMethod(teleporterType, "CompFloatMenuOptions", new[] { typeof(Pawn) });
                    if (fmM != null && tpTargetF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncTeleporterTarget));
                        h.Patch(fmM, postfix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PostTeleporterFloatMenu)) { priority = Priority.Last });
                        patched++;
                    }
                }

                transformType = AccessTools.TypeByName("TabulaRasa.Comp_TransformThing");
                if (transformType != null)
                {
                    transformM = AccessTools.DeclaredMethod(transformType, "Transform", new[] { typeof(Building), typeof(ThingDef) });
                    if (transformM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncTransformThing)).CancelIfAnyArgNull();
                        h.Patch(transformM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreTransformThing)));
                        patched++;
                    }
                }

                verbSwitchType = AccessTools.TypeByName("TabulaRasa.Comp_VerbSwitch");
                if (verbSwitchType != null)
                {
                    switchFireModeM = AccessTools.DeclaredMethod(verbSwitchType, "SwitchFireMode", new[] { typeof(int) });
                    if (switchFireModeM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncSwitchFireMode)).CancelIfAnyArgNull();
                        h.Patch(switchFireModeM, prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreSwitchFireMode)));
                        patched++;
                    }
                }

                geneActType = AccessTools.TypeByName("TabulaRasa.Gene_HediffActivator");
                if (geneActType != null)
                {
                    geneCooldownF = AccessTools.Field(geneActType, "cooldownTicks");
                    applyHediffM = AccessTools.DeclaredMethod(geneActType, "ApplyHediff", new[] { typeof(HediffDef) });
                    var gz = AccessTools.DeclaredMethod(geneActType, "GetGizmos");
                    if (gz != null && geneCooldownF != null && applyHediffM != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncGeneActivate)).CancelIfAnyArgNull();
                        h.Patch(gz, postfix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PostGeneActGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                renameCompType = AccessTools.TypeByName("TabulaRasa.Comp_Renameable");
                nameDlgType = AccessTools.TypeByName("TabulaRasa.Dialog_NameThing");
                if (renameCompType != null && nameDlgType != null)
                {
                    renameLabelF = AccessTools.Field(renameCompType, "customLabel");
                    dlgThingF = AccessTools.Field(nameDlgType, "thing");
                    var doWin = AccessTools.DeclaredMethod(nameDlgType, "DoWindowContents", new[] { typeof(Rect) });
                    if (doWin != null && renameLabelF != null && dlgThingF != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncRenameThing));
                        h.Patch(doWin,
                            prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreRenameDlg)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(FinalRenameDlg)));
                        patched++;
                    }
                }

                holoCompType = AccessTools.TypeByName("TabulaRasa.Comp_HologramProjection");
                holoTabType = AccessTools.TypeByName("TabulaRasa.ITab_Hologram");
                if (holoCompType != null && holoTabType != null)
                {
                    holoDefF = AccessTools.Field(holoCompType, "holoDef");
                    resetHoloColorsM = AccessTools.DeclaredMethod(holoCompType, "ResetHoloColors");
                    holoTabCompProp = AccessTools.Property(holoTabType, "HoloComp");
                    var fillM = AccessTools.DeclaredMethod(holoTabType, "FillTab");
                    if (fillM != null && holoDefF != null && holoTabCompProp != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncHoloDef));
                        h.Patch(fillM,
                            prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreHoloTab)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(FinalHoloTab)));
                        patched++;
                    }
                }

                miningCompType = AccessTools.TypeByName("TabulaRasa.Comp_Mining");
                miningTabType = AccessTools.TypeByName("TabulaRasa.ITab_Mining");
                if (miningCompType != null && miningTabType != null)
                {
                    miningSettingsF = AccessTools.Field(miningCompType, "mineableThings");
                    miningFilterF = miningSettingsF == null ? null : AccessTools.Field(miningSettingsF.FieldType, "filter");
                    miningAllowedDefsF = miningFilterF == null ? null : AccessTools.Field(miningFilterF.FieldType, "allowedDefs");
                    miningTabSelProp = AccessTools.Property(miningTabType, "SelectedMiner");
                    var fillM = AccessTools.DeclaredMethod(miningTabType, "FillTab");
                    if (fillM != null && miningAllowedDefsF != null && miningTabSelProp != null)
                    {
                        MP.RegisterSyncMethod(typeof(AuditT2_TabulaRasa), nameof(SyncMiningFilter));
                        h.Patch(fillM,
                            prefix: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(PreMiningTab)),
                            finalizer: new HarmonyMethod(typeof(AuditT2_TabulaRasa), nameof(FinalMiningTab)));
                        patched++;
                    }
                }

                Track2UiLog.Ok("Tabula Rasa", $"synced {patched} shared framework hooks");
            }
            catch (Exception e)
            {
                Track2UiLog.Fail("Tabula Rasa", "setup", e);
            }
        }

        private static bool PreSwitchBuilding(Thing __instance)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncSwitchBuilding(__instance);
            return false;
        }
        private static void SyncSwitchBuilding(Thing b)
        {
            if (b != null && !b.Destroyed && switcherType.IsInstanceOfType(b)) switchBldgM.Invoke(b, null);
        }

        private static bool PreSetGraphic(ThingComp __instance, object egd)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || egd == null) return true;
            var props = extraGfxPropsProp.GetValue(__instance);
            if (props == null || extraGfxListF.GetValue(props) is not IList list) return true;
            int idx = list.IndexOf(egd);
            if (idx < 0) return true;
            SyncSetGraphic(__instance, idx);
            return false;
        }
        private static void SyncSetGraphic(ThingComp comp, int idx)
        {
            if (comp == null || !extraGfxType.IsInstanceOfType(comp)) return;
            var props = extraGfxPropsProp.GetValue(comp);
            if (props != null && extraGfxListF.GetValue(props) is IList list && idx >= 0 && idx < list.Count)
                setGraphicM.Invoke(comp, new[] { list[idx] });
        }

        private static IEnumerable<FloatMenuOption> PostRecallOptions(IEnumerable<FloatMenuOption> __result, ThingComp __instance)
        {
            foreach (var opt in __result)
            {
                if (opt?.action != null)
                {
                    var comp = __instance;
                    var orig = opt.action;
                    opt.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        var before = recallTargetF.GetValue(comp) as Thing;
                        orig();
                        var after = recallTargetF.GetValue(comp) as Thing;
                        if (after != before)
                        {
                            recallTargetF.SetValue(comp, before);
                            SyncRecallTarget(comp, after);
                        }
                    };
                }
                yield return opt;
            }
        }
        private static void SyncRecallTarget(ThingComp comp, Thing receiver)
        {
            if (comp != null && recallType.IsInstanceOfType(comp)) recallTargetF.SetValue(comp, receiver);
        }

        private static bool PreShieldRadius(ThingComp __instance, int value) => InterceptShieldInt(__instance, 0, value);
        private static bool PreShieldOffX(ThingComp __instance, int value) => InterceptShieldInt(__instance, 1, value);
        private static bool PreShieldOffY(ThingComp __instance, int value) => InterceptShieldInt(__instance, 2, value);
        private static bool InterceptShieldInt(ThingComp comp, int kind, int val)
        {
            if (!Track2UiLog.ShouldSyncUi() || comp == null) return true;
            SyncShieldInt(comp, kind, val);
            return false;
        }
        private static void SyncShieldInt(ThingComp comp, int kind, int val)
        {
            if (comp == null || !shieldType.IsInstanceOfType(comp)) return;
            if (kind == 0) setRadiusM.Invoke(comp, new object[] { val });
            else if (kind == 1) setOffXM.Invoke(comp, new object[] { val });
            else if (kind == 2) setOffYM.Invoke(comp, new object[] { val });
        }

        private static IEnumerable<Gizmo> PostShieldGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null)
                {
                    var comp = __instance;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncShieldToggle(comp, !(bool)shieldShowF.GetValue(comp));
                    };
                }
                yield return g;
            }
        }
        private static void SyncShieldToggle(ThingComp comp, bool val)
        {
            if (comp != null && shieldType.IsInstanceOfType(comp)) shieldShowF.SetValue(comp, val);
        }

        private static void PreShieldColorPicker(object __instance, out (ThingComp comp, Color before) __state)
        {
            __state = (null, Color.white);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            if (pickerShieldF.GetValue(__instance) is ThingComp comp)
                __state = (comp, (Color)shieldColorF.GetValue(comp));
        }
        private static void FinalShieldColorPicker((ThingComp comp, Color before) __state)
        {
            if (__state.comp == null) return;
            var after = (Color)shieldColorF.GetValue(__state.comp);
            if (after != __state.before)
            {
                shieldColorF.SetValue(__state.comp, __state.before);
                SyncShieldColor(__state.comp, after.r, after.g, after.b, after.a);
            }
        }
        private static void SyncShieldColor(ThingComp comp, float r, float g, float b, float a)
        {
            if (comp != null && shieldType.IsInstanceOfType(comp))
                shieldColorF.SetValue(comp, new Color(r, g, b, a));
        }

        private static bool PreLoadSlot(ThingComp __instance, Thing itemToLoad)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || itemToLoad == null) return true;
            SyncLoadSlot(__instance, itemToLoad);
            return false;
        }
        private static void SyncLoadSlot(ThingComp comp, Thing item)
        {
            if (comp != null && item != null && slotLoadableType.IsInstanceOfType(comp))
                loadSlotM.Invoke(comp, new object[] { item });
        }

        private static bool PreEmptySlot(ThingComp __instance, object slot)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || slot == null) return true;
            if (slotListF.GetValue(__instance) is not IList list) return true;
            int idx = list.IndexOf(slot);
            if (idx < 0) return true;
            SyncEmptySlot(__instance, idx);
            return false;
        }
        private static void SyncEmptySlot(ThingComp comp, int idx)
        {
            if (comp == null || !slotLoadableType.IsInstanceOfType(comp)) return;
            if (slotListF.GetValue(comp) is IList list && idx >= 0 && idx < list.Count)
                emptySlotM.Invoke(comp, new[] { list[idx] });
        }

        private static bool PreCancelSlot(ThingComp __instance, string reason)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncCancelSlot(__instance, reason ?? "");
            return false;
        }
        private static void SyncCancelSlot(ThingComp comp, string reason)
        {
            if (comp != null && slotLoadableType.IsInstanceOfType(comp))
                cancelSlotM.Invoke(comp, new object[] { reason });
        }

        private static bool PreTeleportTo(ThingComp __instance, Thing destination)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || destination == null) return true;
            SyncTeleportTo(__instance, destination);
            return false;
        }
        private static void SyncTeleportTo(ThingComp comp, Thing dest)
        {
            if (comp != null && dest != null && teleporterType.IsInstanceOfType(comp))
                teleportToM.Invoke(comp, new object[] { dest });
        }

        private static IEnumerable<FloatMenuOption> PostTeleporterFloatMenu(IEnumerable<FloatMenuOption> __result, ThingComp __instance)
        {
            foreach (var opt in __result)
            {
                if (opt?.action != null && opt.Label != null && opt.Label.StartsWith("Teleport To:"))
                {
                    var comp = __instance;
                    var orig = opt.action;
                    opt.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        var before = tpTargetF.GetValue(comp) as Thing;
                        orig();
                        var after = tpTargetF.GetValue(comp) as Thing;
                        if (after != before)
                        {
                            tpTargetF.SetValue(comp, before);
                            SyncTeleporterTarget(comp, after);
                        }
                    };
                }
                yield return opt;
            }
        }
        private static void SyncTeleporterTarget(ThingComp comp, Thing receiver)
        {
            if (comp != null && teleporterType.IsInstanceOfType(comp))
                tpTargetF.SetValue(comp, receiver);
        }

        private static bool PreTransformThing(ThingComp __instance, Building building, ThingDef thingDef)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null || building == null || thingDef == null) return true;
            SyncTransformThing(__instance, building, thingDef);
            return false;
        }
        private static void SyncTransformThing(ThingComp comp, Thing buildingObj, ThingDef targetDef)
        {
            if (comp != null && buildingObj is Building b && targetDef != null && transformType.IsInstanceOfType(comp))
                transformM.Invoke(comp, new object[] { b, targetDef });
        }

        private static bool PreSwitchFireMode(ThingComp __instance, int x)
        {
            if (!Track2UiLog.ShouldSyncUi() || __instance == null) return true;
            SyncSwitchFireMode(__instance, x);
            return false;
        }
        private static void SyncSwitchFireMode(ThingComp comp, int x)
        {
            if (comp != null && verbSwitchType.IsInstanceOfType(comp))
                switchFireModeM.Invoke(comp, new object[] { x });
        }

        private static IEnumerable<Gizmo> PostGeneActGizmos(IEnumerable<Gizmo> __result, Gene __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && __instance?.pawn != null && __instance.def != null)
                {
                    var pawn = __instance.pawn;
                    var gDef = __instance.def;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!Track2UiLog.ShouldSyncDirect()) { orig(); return; }
                        SyncGeneActivate(pawn, gDef);
                    };
                }
                yield return g;
            }
        }
        private static void SyncGeneActivate(Pawn pawn, GeneDef geneDef)
        {
            var genes = pawn?.genes?.GenesListForReading;
            if (genes == null || geneDef == null) return;
            for (int i = 0; i < genes.Count; i++)
            {
                if (genes[i].def == geneDef && geneActType.IsInstanceOfType(genes[i]))
                {
                    var extType = AccessTools.TypeByName("TabulaRasa.DefModExt_GeneHediffActivator");
                    if (extType == null || geneDef.modExtensions == null) return;
                    object modExt = null;
                    for (int k = 0; k < geneDef.modExtensions.Count; k++)
                        if (extType.IsInstanceOfType(geneDef.modExtensions[k])) { modExt = geneDef.modExtensions[k]; break; }
                    if (modExt == null) return;
                    var hDef = AccessTools.Field(extType, "hediff")?.GetValue(modExt) as HediffDef;
                    int cd = (int)(AccessTools.Field(extType, "cooldown")?.GetValue(modExt) ?? 0);
                    if (hDef != null) applyHediffM.Invoke(genes[i], new object[] { hDef });
                    geneCooldownF.SetValue(genes[i], cd);
                    return;
                }
            }
        }

        private static void PreRenameDlg(object __instance, out (ThingComp comp, string before) __state)
        {
            __state = (null, null);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            var t = dlgThingF.GetValue(__instance) as Thing;
            var comp = Track2UiLog.FindCompByType(t, renameCompType);
            if (comp != null)
                __state = (comp, renameLabelF.GetValue(comp) as string);
        }
        private static void FinalRenameDlg((ThingComp comp, string before) __state)
        {
            if (__state.comp == null) return;
            var after = renameLabelF.GetValue(__state.comp) as string;
            if (after != __state.before)
            {
                renameLabelF.SetValue(__state.comp, __state.before);
                SyncRenameThing(__state.comp, after ?? "");
            }
        }
        private static void SyncRenameThing(ThingComp comp, string label)
        {
            if (comp != null && renameCompType.IsInstanceOfType(comp))
                renameLabelF.SetValue(comp, string.IsNullOrEmpty(label) ? null : label);
        }

        private static void PreHoloTab(object __instance, out (ThingComp comp, Def before) __state)
        {
            __state = (null, null);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            if (holoTabCompProp.GetValue(__instance) is ThingComp comp)
                __state = (comp, holoDefF.GetValue(comp) as Def);
        }
        private static void FinalHoloTab((ThingComp comp, Def before) __state)
        {
            if (__state.comp == null) return;
            var after = holoDefF.GetValue(__state.comp) as Def;
            if (after != __state.before)
            {
                holoDefF.SetValue(__state.comp, __state.before);
                SyncHoloDef(__state.comp, after?.defName ?? "");
            }
        }
        private static void SyncHoloDef(ThingComp comp, string defName)
        {
            if (comp == null || !holoCompType.IsInstanceOfType(comp)) return;
            var def = string.IsNullOrEmpty(defName) ? null : GenDefDatabase.GetDefSilentFail(holoDefF.FieldType, defName, false);
            holoDefF.SetValue(comp, def);
            resetHoloColorsM?.Invoke(comp, null);
        }

        private static void PreMiningTab(object __instance, out (ThingComp comp, HashSet<ThingDef> before) __state)
        {
            __state = (null, null);
            if (!Track2UiLog.ShouldSyncDirect()) return;
            var sel = miningTabSelProp.GetValue(__instance) as Thing;
            var comp = Track2UiLog.FindCompByType(sel, miningCompType);
            if (comp == null) return;
            var settings = miningSettingsF.GetValue(comp);
            var filter = settings == null ? null : miningFilterF.GetValue(settings);
            if (filter != null && miningAllowedDefsF.GetValue(filter) is HashSet<ThingDef> set)
                __state = (comp, new HashSet<ThingDef>(set));
        }
        private static void FinalMiningTab((ThingComp comp, HashSet<ThingDef> before) __state)
        {
            if (__state.comp == null || __state.before == null) return;
            var settings = miningSettingsF.GetValue(__state.comp);
            var filter = settings == null ? null : miningFilterF.GetValue(settings);
            if (filter == null || miningAllowedDefsF.GetValue(filter) is not HashSet<ThingDef> cur) return;
            if (!cur.SetEquals(__state.before))
            {
                var desired = new List<ThingDef>(cur);
                cur.Clear();
                foreach (var d in __state.before) cur.Add(d);
                SyncMiningFilter(__state.comp, desired);
            }
        }
        private static void SyncMiningFilter(ThingComp comp, List<ThingDef> allowedDefs)
        {
            if (comp == null || !miningCompType.IsInstanceOfType(comp)) return;
            var settings = miningSettingsF.GetValue(comp);
            var filter = settings == null ? null : miningFilterF.GetValue(settings);
            if (filter == null || miningAllowedDefsF.GetValue(filter) is not HashSet<ThingDef> set) return;
            set.Clear();
            if (allowedDefs != null)
                for (int i = 0; i < allowedDefs.Count; i++)
                    if (allowedDefs[i] != null) set.Add(allowedDefs[i]);
        }
    }
}
