using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    /// <summary>
    /// AOBA.Framework (Fortified / FortifiedCE / FortifiedVF, 3498575851) multiplayer compatibility (Field v2 Phase B).
    /// 1. Early SyncMethod registration guard blocks 4 broken built-in [SyncMethod] attributes on DisplayClass/ByRef methods
    ///    so Sync.ValidateAll() does not flag loadingErrors or log broken handlers.
    /// 2. Persists CompTurretFacingRenderer idle-sway timers in PostExposeData() to stop instant join/resync RNG desync.
    /// 3. Ports CompCastFlecker RNG guards from retired FortificationsIndustrial 1.6 assembly.
    /// 4. Syncs FortifiedCE bunker eject, FortifiedVF vehicle deploy/stow, and unsynced ground turret/bridge/building gizmos.
    /// </summary>
    internal static class FieldV2FortifiedEarlyGuard
    {
        private const string Tag = "[MPCompat - Fortified] ";
        private static bool installed;

        internal static void InstallEarly(Harmony harmony)
        {
            if (installed || harmony == null) return;
            installed = true;
            try
            {
                var syncType = AccessTools.TypeByName("Multiplayer.Client.Sync");
                var regMethod = syncType == null
                    ? null
                    : AccessTools.DeclaredMethod(syncType, "RegisterSyncMethod", new[] { typeof(MethodInfo), typeof(SyncMethodAttribute) });
                if (regMethod == null)
                {
                    Log.Warning(Tag + "Multiplayer.Client.Sync.RegisterSyncMethod(MethodInfo, SyncMethodAttribute) not found; early guard skipped.");
                    return;
                }
                harmony.Patch(regMethod, prefix: new HarmonyMethod(typeof(FieldV2FortifiedEarlyGuard), nameof(PreRegisterSyncMethod)));
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "early SyncMethod guard failed: " + ex.Message);
            }
        }

        private static bool PreRegisterSyncMethod(MethodInfo method)
        {
            if (method?.DeclaringType == null) return true;
            if (!string.Equals(method.DeclaringType.Assembly?.GetName().Name, "Fortified", StringComparison.Ordinal))
                return true;

            bool badDeclaring = method.DeclaringType.Name.Contains("<>c__DisplayClass");
            bool badParam = false;
            var ps = method.GetParameters();
            for (int i = 0; i < ps.Length; i++)
            {
                var pt = ps[i].ParameterType;
                if (pt.IsByRef || pt.Name.Contains("<>c__DisplayClass"))
                {
                    badParam = true;
                    break;
                }
            }

            if (badDeclaring || badParam)
            {
                Log.Message($"{Tag}skipped invalid built-in [SyncMethod] on {method.DeclaringType.FullName}::{method.Name} (replaced by MPCompat).");
                return false;
            }
            return true;
        }
    }

    [MpCompatFor("AOBA.Framework")]
    public class FieldV2Fortified
    {
        private const string Tag = "[MPCompat - Fortified] ";

        // CompTurretFacingRenderer sway fields
        private static FieldInfo fTicksUntilIdleTurn, fIdleTurnTicksLeft, fIdleTurnClockwise, fAimOverrideUntilTick, fAimOverridePos;

        // CompBuildingTurretGun
        private static Type turretGunCompType;
        private static MethodInfo mTurretInRange, mTurretTrySetForcedTarget;

        // Building_RetractableBridge
        private static Type bridgeType;
        private static FieldInfo fBridgeAutoExtend;

        // CompSiloHatch
        private static Type siloHatchType;
        private static FieldInfo fSiloKeepClosed, fSiloHoldOpenUntil;

        // CompCamouflage
        private static Type camoType;
        private static FieldInfo fCamoActive, fCamoLastDetectedTick;
        private static PropertyInfo pCamoInvisibility;

        // CompMechDeactivate
        private static Type mechCapsuleUtilType;
        private static MethodInfo mDeactivateMech;

        // CompRelocatable + Designator_Relocate (Vlad List 2 Row 103)
        private static Type tDesigRelocate, tCompRelocatable;
        private static FieldInfo fRelocateComp;
        private static ConstructorInfo cRelocateCtor;

        // FloatMenuOptionProvider_RepairSelf
        private static FieldInfo fRepairSelfJob;

        // RoyalTitlePermitWorker_Targeted shared fields + Fortified permit types
        private static FieldInfo fTargetedCaller, fTargetedMap, fTargetedFree;
        private static Type mechJoinType, pawnJoinType, callShuttleCustomType;
        private static FieldInfo fMechJoinFaction, fMechJoinMechanitor;
        private static FieldInfo fPawnJoinFaction;
        private static FieldInfo fShuttleCustomCalledFaction;
        private static MethodInfo mMechJoinCaravan, mPawnJoinCaravan, pShuttleShipDef;
        private static FieldInfo fLaunchThis, fLaunchCaller, fLaunchFaction, fLaunchFree;

        public FieldV2Fortified(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);
        }

        private static void LatePatch()
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                // 1. CompCastFlecker RNG isolation (ported from 1.6 FortificationsIndustrial)
                if (AccessTools.TypeByName("Fortified.CompCastFlecker") != null)
                {
                    if (AccessTools.DeclaredMethod("Fortified.CompCastFlecker:BurstFleck") != null)
                    {
                        PatchingUtilities.PatchPushPopRand("Fortified.CompCastFlecker:BurstFleck");
                        patched++;
                    }
                    if (AccessTools.DeclaredMethod("Fortified.CompCastFlecker:DrawPos") != null)
                    {
                        PatchingUtilities.PatchUnityRand("Fortified.CompCastFlecker:DrawPos");
                        patched++;
                    }
                }

                // 2. P0 join/resync desync fix: save CompTurretFacingRenderer idle-sway fields in PostExposeData()
                var facingType = AccessTools.TypeByName("Fortified.CompTurretFacingRenderer");
                if (facingType != null)
                {
                    fTicksUntilIdleTurn = AccessTools.DeclaredField(facingType, "ticksUntilIdleTurn");
                    fIdleTurnTicksLeft = AccessTools.DeclaredField(facingType, "idleTurnTicksLeft");
                    fIdleTurnClockwise = AccessTools.DeclaredField(facingType, "idleTurnClockwise");
                    fAimOverrideUntilTick = AccessTools.DeclaredField(facingType, "aimOverrideUntilTick");
                    fAimOverridePos = AccessTools.DeclaredField(facingType, "aimOverridePos");
                    var expose = AccessTools.DeclaredMethod(facingType, "PostExposeData", Type.EmptyTypes);
                    if (expose != null && fTicksUntilIdleTurn != null)
                    {
                        h.Patch(expose, postfix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PostFacingExposeData)));
                        patched++;
                    }
                }

                // 3. FortifiedCE (optional)
                var turretCapCe = AccessTools.DeclaredMethod("FortifiedCE.Building_TurretCapacityCE:GetOut", Type.EmptyTypes);
                if (turretCapCe != null)
                {
                    MP.RegisterSyncMethod(turretCapCe);
                    patched++;
                }

                // 4. FortifiedVF (optional)
                var vfDeployType = AccessTools.TypeByName("FortifiedVF.CompVehicleDeployment");
                if (vfDeployType != null)
                {
                    var mDeploy = AccessTools.DeclaredMethod(vfDeployType, "Deploy", Type.EmptyTypes);
                    var mStow = AccessTools.DeclaredMethod(vfDeployType, "Stow", Type.EmptyTypes);
                    if (mDeploy != null) { MP.RegisterSyncMethod(mDeploy); patched++; }
                    if (mStow != null) { MP.RegisterSyncMethod(mStow); patched++; }
                }

                // 5. CompBuildingTurretGun
                turretGunCompType = AccessTools.TypeByName("Fortified.CompBuildingTurretGun");
                if (turretGunCompType != null)
                {
                    var mReset = AccessTools.DeclaredMethod(turretGunCompType, "ResetForcedTarget", Type.EmptyTypes);
                    var mHold = AccessTools.DeclaredMethod(turretGunCompType, "SetHoldFire", new[] { typeof(bool) });
                    mTurretInRange = AccessTools.DeclaredMethod(turretGunCompType, "InRange", new[] { typeof(LocalTargetInfo), typeof(string).MakeByRefType() });
                    mTurretTrySetForcedTarget = AccessTools.DeclaredMethod(turretGunCompType, "TrySetForcedTarget", new[] { typeof(LocalTargetInfo), typeof(string).MakeByRefType() });
                    if (mReset != null) { MP.RegisterSyncMethod(mReset); patched++; }
                    if (mHold != null) { MP.RegisterSyncMethod(mHold); patched++; }
                    if (mTurretTrySetForcedTarget != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncTurretForcedTarget)).CancelIfAnyArgNull();
                        h.Patch(mTurretTrySetForcedTarget, prefix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PreTurretTrySetForcedTarget)));
                        patched++;
                    }
                }

                // 6. Building_RetractableBridge
                bridgeType = AccessTools.TypeByName("Fortified.Building_RetractableBridge");
                if (bridgeType != null)
                {
                    var mExtend = AccessTools.DeclaredMethod(bridgeType, "Extend", Type.EmptyTypes);
                    var mRetract = AccessTools.DeclaredMethod(bridgeType, "Retract", Type.EmptyTypes);
                    fBridgeAutoExtend = AccessTools.DeclaredField(bridgeType, "autoExtend");
                    if (mExtend != null) { MP.RegisterSyncMethod(mExtend); patched++; }
                    if (mRetract != null) { MP.RegisterSyncMethod(mRetract); patched++; }
                    var mGizmos = AccessTools.DeclaredMethod(bridgeType, "GetGizmos", Type.EmptyTypes);
                    if (mGizmos != null && fBridgeAutoExtend != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncBridgeAutoExtend)).CancelIfAnyArgNull();
                        h.Patch(mGizmos, postfix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PostBridgeGizmos)));
                        patched++;
                    }
                }

                // 7. Direct-sync Fortified building/comp/subturret methods
                RegisterDirect(ref patched, "Fortified.Building_Overseer", "OrderForceTarget", new[] { typeof(LocalTargetInfo) });
                RegisterDirect(ref patched, "Fortified.CompContinuousDamager", "Activate", Type.EmptyTypes);
                RegisterDirect(ref patched, "Fortified.CompContinuousDamager", "Deactivate", Type.EmptyTypes);
                RegisterDirect(ref patched, "Fortified.CompDockingClamp", "SetEngaged", new[] { typeof(bool) });
                RegisterDirect(ref patched, "Fortified.CompRelocatable", "SetOrder", new[] { typeof(IntVec3), typeof(Rot4) });
                RegisterDirect(ref patched, "Fortified.CompRelocatable", "CancelOrder", Type.EmptyTypes);
                // Vlad List 2 Row 103: Designator_Relocate requires CompRelocatable in ctor; explicit SyncWorker carries comp + placingRot
                tDesigRelocate = AccessTools.TypeByName("Fortified.Designator_Relocate");
                tCompRelocatable = AccessTools.TypeByName("Fortified.CompRelocatable");
                if (tDesigRelocate != null && tCompRelocatable != null)
                {
                    fRelocateComp = AccessTools.DeclaredField(tDesigRelocate, "comp");
                    cRelocateCtor = AccessTools.DeclaredConstructor(tDesigRelocate, new[] { tCompRelocatable });
                    if (fRelocateComp != null && cRelocateCtor != null)
                    {
                        MP.RegisterSyncWorker<Designator_Place>(SyncDesignatorRelocate, tDesigRelocate, isImplicit: false, shouldConstruct: false);
                        patched++;
                    }
                }
                RegisterDirect(ref patched, "Fortified.SubTurret", "SwitchAutoFire", new[] { typeof(bool) });
                RegisterDirect(ref patched, "Fortified.SubTurret", "RemoveWeapon", new[] { typeof(bool) });

                // 7b. FloatMenuOptionProvider_RepairSelf (replaces skipped built-in DisplayClass SyncRepairMech)
                var repairSelfType = AccessTools.TypeByName("Fortified.FloatMenuOptionProvider_RepairSelf");
                var mRepairSelfOpt = repairSelfType == null ? null : AccessTools.DeclaredMethod(repairSelfType, "GetSingleOptionFor");
                fRepairSelfJob = AccessTools.Field("Fortified.FFF_DefOf:FFF_RepairSelf");
                if (mRepairSelfOpt != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncRepairSelf)).CancelIfAnyArgNull();
                    h.Patch(mRepairSelfOpt, postfix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PostRepairSelfOption)));
                    patched++;
                }
                else
                {
                    Log.Error(Tag + "failed to find Fortified.FloatMenuOptionProvider_RepairSelf::GetSingleOptionFor!");
                }

                // 7c. Fortified RoyalTitlePermitWorker subclasses (MechJoin, PawnJoin, CallShuttle_Custom)
                // MP only auto-syncs vanilla assembly ITargetingSource types and SyncDictDlc does not carry Fortified's private fields.
                fTargetedCaller = AccessTools.Field(typeof(RoyalTitlePermitWorker_Targeted), "caller");
                fTargetedMap = AccessTools.Field(typeof(RoyalTitlePermitWorker_Targeted), "map");
                fTargetedFree = AccessTools.Field(typeof(RoyalTitlePermitWorker_Targeted), "free");

                mechJoinType = AccessTools.TypeByName("Fortified.RoyalTitlePermitWorker_MechJoin");
                if (mechJoinType != null)
                {
                    fMechJoinFaction = AccessTools.DeclaredField(mechJoinType, "faction");
                    fMechJoinMechanitor = AccessTools.DeclaredField(mechJoinType, "mechanitor");
                    var mOrder = AccessTools.DeclaredMethod(mechJoinType, "OrderForceTarget", new[] { typeof(LocalTargetInfo) });
                    mMechJoinCaravan = AccessTools.DeclaredMethod(mechJoinType, "CallPawnToCaravan", new[] { typeof(Pawn), typeof(Faction), typeof(bool) });
                    if (mOrder != null && fMechJoinFaction != null && fMechJoinMechanitor != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncMechJoinOrder));
                        h.Patch(mOrder, prefix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PreMechJoinOrder)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "failed to hook RoyalTitlePermitWorker_MechJoin::OrderForceTarget!");
                    }
                    if (mMechJoinCaravan != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncMechJoinCaravan));
                        h.Patch(mMechJoinCaravan, prefix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PreMechJoinCaravan)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "failed to hook RoyalTitlePermitWorker_MechJoin::CallPawnToCaravan!");
                    }
                }

                pawnJoinType = AccessTools.TypeByName("Fortified.RoyalTitlePermitWorker_PawnJoin");
                if (pawnJoinType != null)
                {
                    fPawnJoinFaction = AccessTools.DeclaredField(pawnJoinType, "faction");
                    var mOrder = AccessTools.DeclaredMethod(pawnJoinType, "OrderForceTarget", new[] { typeof(LocalTargetInfo) });
                    mPawnJoinCaravan = AccessTools.DeclaredMethod(pawnJoinType, "CallPawnToCaravan", new[] { typeof(Pawn), typeof(Faction), typeof(bool) });
                    if (mOrder != null && fPawnJoinFaction != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncPawnJoinOrder));
                        h.Patch(mOrder, prefix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PrePawnJoinOrder)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "failed to hook RoyalTitlePermitWorker_PawnJoin::OrderForceTarget!");
                    }
                    if (mPawnJoinCaravan != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncPawnJoinCaravan));
                        h.Patch(mPawnJoinCaravan, prefix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PrePawnJoinCaravan)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "failed to hook RoyalTitlePermitWorker_PawnJoin::CallPawnToCaravan!");
                    }
                }

                callShuttleCustomType = AccessTools.TypeByName("Fortified.RoyalTitlePermitWorker_CallShuttle_Custom");
                if (callShuttleCustomType != null)
                {
                    fShuttleCustomCalledFaction = AccessTools.DeclaredField(callShuttleCustomType, "calledFaction");
                    pShuttleShipDef = AccessTools.PropertyGetter(callShuttleCustomType, "ShipDef");
                    var mOrder = AccessTools.DeclaredMethod(callShuttleCustomType, "OrderForceTarget", new[] { typeof(LocalTargetInfo) });
                    if (mOrder != null && fShuttleCustomCalledFaction != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncCallShuttleCustomOrder));
                        h.Patch(mOrder, prefix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PreCallShuttleCustomOrder)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "failed to hook RoyalTitlePermitWorker_CallShuttle_Custom::OrderForceTarget!");
                    }

                    MethodInfo mLaunch = null;
                    foreach (var nt in callShuttleCustomType.GetNestedTypes(BindingFlags.NonPublic))
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(nt))
                        {
                            var ps = m.GetParameters();
                            if (m.Name.Contains("Launch") && ps.Length == 2
                                && ps[0].ParameterType == typeof(PlanetTile)
                                && ps[1].ParameterType == typeof(TransportersArrivalAction))
                            {
                                mLaunch = m;
                                fLaunchThis = AccessTools.DeclaredField(nt, "<>4__this");
                                fLaunchCaller = AccessTools.DeclaredField(nt, "caller");
                                fLaunchFaction = AccessTools.DeclaredField(nt, "faction");
                                fLaunchFree = AccessTools.DeclaredField(nt, "free");
                                break;
                            }
                        }
                        if (mLaunch != null) break;
                    }
                    if (mLaunch != null && fLaunchThis != null && fLaunchCaller != null && fLaunchFaction != null && fLaunchFree != null && pShuttleShipDef != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncCallShuttleCustomCaravan)).ExposeParameter(5);
                        h.Patch(mLaunch, prefix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PreCallShuttleCustomLaunch)));
                        patched++;
                    }
                    else
                    {
                        Log.Error(Tag + "failed to hook RoyalTitlePermitWorker_CallShuttle_Custom::CallShuttleToCaravan Launch!");
                    }
                }

                // CompPowerThrottle.Step setter (used by FloatMenu in CompGetGizmosExtra)
                var throttleType = AccessTools.TypeByName("Fortified.CompPowerThrottle");
                var stepSetter = throttleType == null ? null : AccessTools.PropertySetter(throttleType, "Step");
                if (stepSetter != null)
                {
                    MP.RegisterSyncMethod(stepSetter);
                    patched++;
                }

                // 8. CompSiloHatch keepClosed toggle
                siloHatchType = AccessTools.TypeByName("Fortified.CompSiloHatch");
                if (siloHatchType != null)
                {
                    fSiloKeepClosed = AccessTools.DeclaredField(siloHatchType, "keepClosed");
                    fSiloHoldOpenUntil = AccessTools.DeclaredField(siloHatchType, "holdOpenUntil");
                    var mGiz = AccessTools.DeclaredMethod(siloHatchType, "CompGetGizmosExtra", Type.EmptyTypes);
                    if (mGiz != null && fSiloKeepClosed != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncSiloHatchKeepClosed)).CancelIfAnyArgNull();
                        h.Patch(mGiz, postfix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PostSiloHatchGizmos)));
                        patched++;
                    }
                }

                // 9. CompCamouflage active toggle
                camoType = AccessTools.TypeByName("Fortified.CompCamouflage");
                if (camoType != null)
                {
                    fCamoActive = AccessTools.DeclaredField(camoType, "active");
                    fCamoLastDetectedTick = AccessTools.DeclaredField(camoType, "lastDetectedTick");
                    pCamoInvisibility = AccessTools.Property(camoType, "Invisibility");
                    var mGiz = AccessTools.DeclaredMethod(camoType, "CompGetGizmosExtra", Type.EmptyTypes);
                    if (mGiz != null && fCamoActive != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncCamouflageToggle)).CancelIfAnyArgNull();
                        h.Patch(mGiz, postfix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PostCamouflageGizmos)));
                        patched++;
                    }
                }

                // 10. CompMechDeactivate gizmo
                var mechDeactType = AccessTools.TypeByName("Fortified.CompMechDeactivate");
                mechCapsuleUtilType = AccessTools.TypeByName("Fortified.MechCapsuleUtility");
                mDeactivateMech = mechCapsuleUtilType == null ? null : AccessTools.DeclaredMethod(mechCapsuleUtilType, "DeactivateMech", new[] { typeof(Pawn) });
                if (mechDeactType != null && mDeactivateMech != null)
                {
                    var mGiz = AccessTools.DeclaredMethod(mechDeactType, "CompGetGizmosExtra", Type.EmptyTypes);
                    if (mGiz != null)
                    {
                        MP.RegisterSyncMethod(typeof(FieldV2Fortified), nameof(SyncMechDeactivate)).CancelIfAnyArgNull();
                        h.Patch(mGiz, postfix: new HarmonyMethod(typeof(FieldV2Fortified), nameof(PostMechDeactivateGizmos)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}installed {patched} hooks (CompCastFlecker RNG, CompTurretFacingRenderer sway save, FortifiedCE/VF & ground turret/building gizmos).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void RegisterDirect(ref int patched, string typeName, string methodName, Type[] parameters)
        {
            var t = AccessTools.TypeByName(typeName);
            var m = t == null ? null : AccessTools.DeclaredMethod(t, methodName, parameters);
            if (m != null)
            {
                MP.RegisterSyncMethod(m);
                patched++;
            }
            else
            {
                Log.Error($"{Tag}failed to find sync target {typeName}::{methodName}!");
            }
        }

        // ---- CompTurretFacingRenderer sway persistence ----
        private static void PostFacingExposeData(object __instance)
        {
            if (__instance == null) return;
            if (fTicksUntilIdleTurn != null)
            {
                int v = (int)fTicksUntilIdleTurn.GetValue(__instance);
                Scribe_Values.Look(ref v, "mp_ticksUntilIdleTurn", 0);
                if (Scribe.mode == LoadSaveMode.LoadingVars) fTicksUntilIdleTurn.SetValue(__instance, v);
            }
            if (fIdleTurnTicksLeft != null)
            {
                int v = (int)fIdleTurnTicksLeft.GetValue(__instance);
                Scribe_Values.Look(ref v, "mp_idleTurnTicksLeft", 0);
                if (Scribe.mode == LoadSaveMode.LoadingVars) fIdleTurnTicksLeft.SetValue(__instance, v);
            }
            if (fIdleTurnClockwise != null)
            {
                bool v = (bool)fIdleTurnClockwise.GetValue(__instance);
                Scribe_Values.Look(ref v, "mp_idleTurnClockwise", false);
                if (Scribe.mode == LoadSaveMode.LoadingVars) fIdleTurnClockwise.SetValue(__instance, v);
            }
            if (fAimOverrideUntilTick != null)
            {
                int v = (int)fAimOverrideUntilTick.GetValue(__instance);
                Scribe_Values.Look(ref v, "mp_aimOverrideUntilTick", -1);
                if (Scribe.mode == LoadSaveMode.LoadingVars) fAimOverrideUntilTick.SetValue(__instance, v);
            }
            if (fAimOverridePos != null)
            {
                Vector3 v = (Vector3)fAimOverridePos.GetValue(__instance);
                Scribe_Values.Look(ref v, "mp_aimOverridePos", default(Vector3));
                if (Scribe.mode == LoadSaveMode.LoadingVars) fAimOverridePos.SetValue(__instance, v);
            }
        }

        // ---- CompBuildingTurretGun.TrySetForcedTarget ----
        private static bool PreTurretTrySetForcedTarget(ThingComp __instance, LocalTargetInfo target, out string reason, ref bool __result)
        {
            reason = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (__instance == null || (target.HasThing && ReferenceEquals(target.Thing, __instance.parent)))
            {
                __result = false;
                return false;
            }
            if (mTurretInRange != null)
            {
                var args = new object[] { target, null };
                bool inRange = (bool)mTurretInRange.Invoke(__instance, args);
                reason = args[1] as string;
                if (!inRange)
                {
                    __result = false;
                    return false;
                }
            }
            SyncTurretForcedTarget(__instance, target);
            __result = true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTurretForcedTarget(ThingComp comp, LocalTargetInfo target)
        {
            if (comp == null || !turretGunCompType.IsInstanceOfType(comp)) return;
            var args = new object[] { target, null };
            mTurretTrySetForcedTarget?.Invoke(comp, args);
        }

        // ---- Building_RetractableBridge autoExtend ----
        private static IEnumerable<Gizmo> PostBridgeGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            string autoLabel = "FFF.Bridge.AutoExtend".Translate();
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null && toggle.defaultLabel == autoLabel)
                {
                    var bridge = __instance;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        bool cur = (bool)fBridgeAutoExtend.GetValue(bridge);
                        SyncBridgeAutoExtend(bridge, !cur);
                    };
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncBridgeAutoExtend(Thing bridge, bool val)
        {
            if (bridge != null && !bridge.Destroyed && bridgeType.IsInstanceOfType(bridge))
                fBridgeAutoExtend.SetValue(bridge, val);
        }

        // ---- CompSiloHatch keepClosed ----
        private static IEnumerable<Gizmo> PostSiloHatchGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null)
                {
                    var comp = __instance;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        bool cur = (bool)fSiloKeepClosed.GetValue(comp);
                        SyncSiloHatchKeepClosed(comp, !cur);
                    };
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSiloHatchKeepClosed(ThingComp comp, bool keepClosed)
        {
            if (comp == null || !siloHatchType.IsInstanceOfType(comp)) return;
            fSiloKeepClosed.SetValue(comp, keepClosed);
            if (!keepClosed && fSiloHoldOpenUntil != null)
                fSiloHoldOpenUntil.SetValue(comp, -1);
        }

        // ---- CompCamouflage active ----
        private static IEnumerable<Gizmo> PostCamouflageGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Toggle toggle && toggle.toggleAction != null)
                {
                    var comp = __instance;
                    var orig = toggle.toggleAction;
                    toggle.toggleAction = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        bool cur = (bool)fCamoActive.GetValue(comp);
                        SyncCamouflageToggle(comp, !cur);
                    };
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCamouflageToggle(ThingComp comp, bool active)
        {
            if (comp == null || !camoType.IsInstanceOfType(comp)) return;
            fCamoActive.SetValue(comp, active);
            if (!active && pCamoInvisibility?.GetValue(comp) is HediffComp_Invisibility invis)
                invis.BecomeVisible(false);
            if (fCamoLastDetectedTick != null && Find.TickManager != null)
                fCamoLastDetectedTick.SetValue(comp, Find.TickManager.TicksGame);
        }

        // ---- CompMechDeactivate ----
        private static IEnumerable<Gizmo> PostMechDeactivateGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action act && act.action != null && __instance?.parent is Pawn p)
                {
                    var pawn = p;
                    var orig = act.action;
                    act.action = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        SyncMechDeactivate(pawn);
                    };
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncMechDeactivate(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || !pawn.Spawned || mDeactivateMech == null) return;
            var cap = mDeactivateMech.Invoke(null, new object[] { pawn }) as Thing;
            if (cap != null && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message("FFF.MechDeactivated".Translate(pawn.LabelCap), cap, MessageTypeDefOf.NeutralEvent, true);
        }

        // ---- FloatMenuOptionProvider_RepairSelf ----
        private static void PostRepairSelfOption(ref FloatMenuOption __result, Pawn clickedPawn)
        {
            if (__result?.action == null || clickedPawn == null) return;
            var pawn = clickedPawn;
            var orig = __result.action;
            __result.action = () =>
            {
                if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                SyncRepairSelf(pawn);
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRepairSelf(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || !pawn.Spawned || pawn.jobs == null || !MechRepairUtility.CanRepair(pawn)) return;
            var jobDef = (fRepairSelfJob?.GetValue(null) as JobDef) ?? DefDatabase<JobDef>.GetNamedSilentFail("FFF_RepairSelf");
            if (jobDef == null) return;
            Job job = JobMaker.MakeJob(jobDef, pawn);
            pawn.jobs.StartJob(job, JobCondition.None, null, false, true, null, null, false, false, null, false, true, false);
        }

        // ---- RoyalTitlePermitWorker_MechJoin ----
        private static bool PreMechJoinOrder(RoyalTitlePermitWorker_Targeted __instance, LocalTargetInfo target)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            var caller = fTargetedCaller?.GetValue(__instance) as Pawn;
            var map = fTargetedMap?.GetValue(__instance) as Map;
            bool free = fTargetedFree != null && (bool)fTargetedFree.GetValue(__instance);
            var faction = fMechJoinFaction?.GetValue(__instance) as Faction;
            var mechanitor = fMechJoinMechanitor?.GetValue(__instance) as Pawn;
            SyncMechJoinOrder(__instance.def, caller, map, faction, free, mechanitor, target);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncMechJoinOrder(RoyalTitlePermitDef permitDef, Pawn caller, Map map, Faction faction, bool free, Pawn mechanitor, LocalTargetInfo target)
        {
            var worker = permitDef?.Worker as RoyalTitlePermitWorker_Targeted;
            if (worker == null || !mechJoinType.IsInstanceOfType(worker) || caller == null || map == null) return;
            fTargetedCaller?.SetValue(worker, caller);
            fTargetedMap?.SetValue(worker, map);
            fTargetedFree?.SetValue(worker, free);
            fMechJoinFaction?.SetValue(worker, faction);
            fMechJoinMechanitor?.SetValue(worker, mechanitor);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caller.Faction, map, out var pushedMap);
            try { worker.OrderForceTarget(target); }
            finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
        }

        private static bool PreMechJoinCaravan(RoyalTitlePermitWorker_Targeted __instance, Pawn caller, Faction faction, bool free)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            SyncMechJoinCaravan(__instance.def, caller, faction, free);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncMechJoinCaravan(RoyalTitlePermitDef permitDef, Pawn caller, Faction faction, bool free)
        {
            var worker = permitDef?.Worker;
            if (worker == null || !mechJoinType.IsInstanceOfType(worker) || caller == null || mMechJoinCaravan == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caller.Faction, null, out var pushedMap);
            try { mMechJoinCaravan.Invoke(worker, new object[] { caller, faction, free }); }
            finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
        }

        // ---- RoyalTitlePermitWorker_PawnJoin ----
        private static bool PrePawnJoinOrder(RoyalTitlePermitWorker_Targeted __instance, LocalTargetInfo target)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            var caller = fTargetedCaller?.GetValue(__instance) as Pawn;
            var map = fTargetedMap?.GetValue(__instance) as Map;
            bool free = fTargetedFree != null && (bool)fTargetedFree.GetValue(__instance);
            var faction = fPawnJoinFaction?.GetValue(__instance) as Faction;
            SyncPawnJoinOrder(__instance.def, caller, map, faction, free, target);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncPawnJoinOrder(RoyalTitlePermitDef permitDef, Pawn caller, Map map, Faction faction, bool free, LocalTargetInfo target)
        {
            var worker = permitDef?.Worker as RoyalTitlePermitWorker_Targeted;
            if (worker == null || !pawnJoinType.IsInstanceOfType(worker) || caller == null || map == null) return;
            fTargetedCaller?.SetValue(worker, caller);
            fTargetedMap?.SetValue(worker, map);
            fTargetedFree?.SetValue(worker, free);
            fPawnJoinFaction?.SetValue(worker, faction);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caller.Faction, map, out var pushedMap);
            try { worker.OrderForceTarget(target); }
            finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
        }

        private static bool PrePawnJoinCaravan(RoyalTitlePermitWorker_Targeted __instance, Pawn caller, Faction faction, bool free)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            SyncPawnJoinCaravan(__instance.def, caller, faction, free);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncPawnJoinCaravan(RoyalTitlePermitDef permitDef, Pawn caller, Faction faction, bool free)
        {
            var worker = permitDef?.Worker;
            if (worker == null || !pawnJoinType.IsInstanceOfType(worker) || caller == null || mPawnJoinCaravan == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caller.Faction, null, out var pushedMap);
            try { mPawnJoinCaravan.Invoke(worker, new object[] { caller, faction, free }); }
            finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
        }

        // ---- RoyalTitlePermitWorker_CallShuttle_Custom ----
        private static bool PreCallShuttleCustomOrder(RoyalTitlePermitWorker_Targeted __instance, LocalTargetInfo target)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            var caller = fTargetedCaller?.GetValue(__instance) as Pawn;
            var map = fTargetedMap?.GetValue(__instance) as Map;
            bool free = fTargetedFree != null && (bool)fTargetedFree.GetValue(__instance);
            var calledFaction = fShuttleCustomCalledFaction?.GetValue(__instance) as Faction;
            SyncCallShuttleCustomOrder(__instance.def, caller, map, calledFaction, free, target);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCallShuttleCustomOrder(RoyalTitlePermitDef permitDef, Pawn caller, Map map, Faction calledFaction, bool free, LocalTargetInfo target)
        {
            var worker = permitDef?.Worker as RoyalTitlePermitWorker_Targeted;
            if (worker == null || !callShuttleCustomType.IsInstanceOfType(worker) || caller == null || map == null) return;
            fTargetedCaller?.SetValue(worker, caller);
            fTargetedMap?.SetValue(worker, map);
            fTargetedFree?.SetValue(worker, free);
            fShuttleCustomCalledFaction?.SetValue(worker, calledFaction);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caller.Faction, map, out var pushedMap);
            try { worker.OrderForceTarget(target); }
            finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
        }

        private static bool PreCallShuttleCustomLaunch(object __instance, PlanetTile tile, TransportersArrivalAction arrivalAction)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            var worker = fLaunchThis?.GetValue(__instance) as RoyalTitlePermitWorker;
            var caller = fLaunchCaller?.GetValue(__instance) as Pawn;
            var faction = fLaunchFaction?.GetValue(__instance) as Faction;
            bool free = fLaunchFree != null && (bool)fLaunchFree.GetValue(__instance);
            if (worker == null || caller == null) return true;
            SyncCallShuttleCustomCaravan(worker.def, caller, faction, free, tile, arrivalAction);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCallShuttleCustomCaravan(RoyalTitlePermitDef permitDef, Pawn caller, Faction faction, bool free, PlanetTile tile, TransportersArrivalAction arrivalAction)
        {
            var worker = permitDef?.Worker;
            if (worker == null || !callShuttleCustomType.IsInstanceOfType(worker) || caller == null) return;
            var caravan = CaravanUtility.GetCaravan(caller);
            if (caravan == null || caravan.Destroyed) return;
            var shipDef = pShuttleShipDef?.Invoke(worker, null) as TransportShipDef;
            if (shipDef == null) return;
            var originTile = caravan.Tile;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caller.Faction, null, out var pushedMap);
            try
            {
                var info = new ActiveTransporterInfo();
                info.innerContainer.TryAddRangeOrTransfer(CaravanInventoryUtility.AllInventoryItems(caravan), true, false);
                info.innerContainer.TryAddRangeOrTransfer(caravan.GetDirectlyHeldThings(), true, false);
                caravan.Destroy();
                var travelling = (TravellingTransporters)WorldObjectMaker.MakeWorldObject(shipDef.worldObject);
                travelling.Tile = originTile;
                travelling.SetFaction(caller.Faction ?? Faction.OfPlayer);
                travelling.destinationTile = tile;
                travelling.arrivalAction = arrivalAction;
                travelling.AddTransporter(info, true);
                Find.WorldObjects.Add(travelling);
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Find.WorldTargeter.StopTargeting();
                caller.royalty?.GetPermit(permitDef, faction)?.Notify_Used();
                if (!free)
                    caller.royalty?.TryRemoveFavor(faction, permitDef.royalAid.favorCost);
            }
            finally
            {
                FieldV2NewModsUtil.SafePop(pushed, pushedMap);
            }
        }

        private static void SyncDesignatorRelocate(SyncWorker sync, ref Designator_Place desig)
        {
            if (sync.isWriting)
            {
                var comp = desig != null ? fRelocateComp?.GetValue(desig) as ThingComp : null;
                sync.Write(comp);
                sync.Write(desig != null ? desig.placingRot : Rot4.North);
            }
            else
            {
                var comp = sync.Read<ThingComp>();
                var rot = sync.Read<Rot4>();
                if (comp != null && tCompRelocatable != null && tCompRelocatable.IsInstanceOfType(comp) && cRelocateCtor != null)
                {
                    desig = (Designator_Place)cRelocateCtor.Invoke(new object[] { comp });
                    desig.placingRot = rot;
                }
            }
        }
    }
}
