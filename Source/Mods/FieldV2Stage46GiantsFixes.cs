using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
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
    // =========================================================================
    // Shared Exposable Boxes for Wave 3A Giants (zero Sync.ValidateAll warnings)
    // =========================================================================
    public sealed class Wave3aExposableBox : IExposable
    {
        public IExposable item;

        public Wave3aExposableBox() { }
        public Wave3aExposableBox(IExposable item) { this.item = item; }

        public void ExposeData()
        {
            Scribe_Deep.Look(ref item, "item");
        }
    }

    public sealed class Wave3aExposableListBox : IExposable
    {
        public List<IExposable> items = new List<IExposable>();

        public Wave3aExposableListBox() { }

        public void ExposeData()
        {
            Scribe_Collections.Look(ref items, "items", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && items == null)
                items = new List<IExposable>();
        }
    }

    // =========================================================================
    // 1. AOBA.Framework (Fortified + FortifiedCE + FortifiedVF)
    // =========================================================================
    [MpCompatFor("AOBA.Framework")]
    public class FieldV2Wave3aFortified
    {
        private const string Tag = "[MPCompat - Wave3A Fortified] ";

        // Shared reflection caches
        private static readonly MethodInfo MShouldSpawnMotes3 = AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(Vector3), typeof(Map), typeof(bool) });
        private static readonly MethodInfo MShouldSpawnMotesMpTrue = AccessTools.Method(typeof(FieldV2Wave3aFortified), nameof(ShouldSpawnMotesAlwaysTrueInMp));
        private static readonly MethodInfo MAddWeatherEvent = AccessTools.Method(typeof(WeatherEventHandler), nameof(WeatherEventHandler.AddEvent), new[] { typeof(WeatherEvent) });
        private static readonly MethodInfo MAddWeatherEventSkipInMp = AccessTools.Method(typeof(FieldV2Wave3aFortified), nameof(AddWeatherEventSkipInMp));

        // Transfer ship separation & landing
        private static MethodInfo mShipSeparate;
        private static MethodInfo mShipHandleOrigin;
        private static MethodInfo mShipSendLetter;
        private static FieldInfo fSep18ShipMap, fSep18Origin, fSep18Report, fSep18Ship, fSep18ConsoleThing;
        private static FieldInfo fSkipLandingCutscene;
        private static MethodInfo mTransferBeginLanding, mTransferLandAuto, mTransferLand;
        private static MethodInfo mTransferCanLandAt, mTransferTryFindOffset, mTransferTextKey;
        private static FieldInfo fDesigLandShip, fDesigLandMap, fDesigLandTurns, fDesigLandCells, fDesigLandRotBlock;
        private static MethodInfo mDesigLandOffsetFor;
        private static FieldInfo fTransferLandingTarget;
        private static MethodInfo mTransferDebugNextPhase, mTransferImpact, mTransferArrive;

        // EWControl & WarRoom
        private static Type tEwControl, tEwDeviceGroup, tEngagePolicy, tEngagePriority, tHoldFireClassDef;
        private static MethodInfo mEwSilence, mEwRestore, mEwSetPower, mEwSetThrottle;
        private static FieldInfo fEwAutoEngage, fEwEngagePolicy, fEwPriority, fEwEngageNeutral, fEwChannelCap, fEwHoldFireClasses;

        // Missile launcher world targeting
        private static Type tMissileLauncherWorld;
        private static MethodInfo mTryLaunchRound;

        // StrikeConsole & Dialog_StrikePlan
        private static Type tStrikeConsole, tStrikeWave;
        private static MethodInfo mStrikeCommit, mStrikeApplyAdj, mStrikeTryFire, mStrikeCancel, mStrikeFinishComp;
        private static FieldInfo fStrikeMission, fMissionWaves, fMissionSorties, fSortieLaunchOrdered, fWaveAutoFire;
        private static FieldInfo fDlgStrikeConsole, fDlgStrikeMission;
        private static FieldInfo fMissionTargetParent, fSlotLauncher, fSlotRound, fSlotTrack, fSortieCraft, fSortieGate;

        // Assembly bench & missile inventory
        private static Type tAssemblyBench, tBenchOutputMode;
        private static MethodInfo mBenchSetDraft, mBenchPlaceOrder, mBenchSetRemaining, mBenchSetOutputMode, mBenchCancelOrder;
        private static MethodInfo mEjectMissile;

        // TransferConsole
        private static Type tTransferConsole;
        private static MethodInfo mTcSetPlan, mTcAbortPlan, mTcBeginLaunch, mTcSetShipName, mTcDebugFillFuel, mTcBeginCountdown;
        private static FieldInfo fTcCountdownEndTick;

        // Piles
        private static Type tStructuralPile;
        private static MethodInfo mPileOrderLink, mPileOrderDismantle, mPileCancelOrder, mPileCompleteOrder;
        private static FieldInfo fPileOrders, fPileDisp48This;
        private static PropertyInfo pPileCurrentOrder;

        // Artillery strike
        private static Type tArtilleryStrike;
        private static MethodInfo mArtStartSustained, mArtStopSustained, mArtSetFireForEffect;

        // Aerocraft
        private static Type tAerocraftLauncher, tAerocraftRunwayHead, tWorldAerocraft, tCompWorldFlight;
        private static Type tIAerocraftLaunchMount, tAerocraftVtolMount, tBuildingAerocraft;
        private static PropertyInfo pIMountParent, pIMountHeld;
        private static Type tAirDefenseNet, tIAirDefenseTrack;
        private static PropertyInfo pAdnCurrent, pAdnTracks, pIAirTrackSelf;
        private static Type tWorldFlightGroup;
        private static FieldInfo fWfgMembers;
        private static MethodInfo mWfgLaunch;
        private static PropertyInfo pWorldFlightHolder;
        private static MethodInfo mAerocraftSortieLaunch, mLauncherSetArming, mHardpointsDropAll;
        private static FieldInfo fRunwayNoRoof;
        private static MethodInfo mRunwayApplyNoRoof;
        private static MethodInfo mAeroAttackSite, mAeroFireIntoSite, mAeroOrderStrafe, mAeroLeaveSite, mAeroRetarget, mAeroReturnHome, mAeroLoiterHere, mAeroFireStore, mAeroFireAirToAir;
        private static FieldInfo fAeroFreeAttack, fAeroNextFreeAttackTick;
        private static MethodInfo mAeroGetHeld;

        // FortifiedCE explosive
        private static FieldInfo fCeCountdownTicksLeft;

        // MapComponent_InterceptEffects
        private static Type tInterceptEffects;
        private static FieldInfo fIeLastBurstTick, fIeRecentBursts, fIeLastWeatherFlashTick;

        public FieldV2Wave3aFortified(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aFortified);
            var h = MpCompat.harmony;

            // 1. APS & AntiBlasterSmoke ShouldSpawnMotesAt determinism + Fleck Rand isolation
            try
            {
                var apsMethods = new[]
                {
                    "Fortified.CompAbilityEffect_ActiveProtectionSystem:DoIntercept",
                    "FortifiedCE.CompAbilityEffect_ActiveProtectionSystem:DoIntercept",
                    "Fortified.CompAntiBlasterSmoke:DoIntercept",
                    "FortifiedCE.CompAntiBlasterSmoke:DoIntercept",
                };
                for (int i = 0; i < apsMethods.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(apsMethods[i]);
                    if (m != null && Track2SMF.Patch(m, me, transpiler: nameof(TranspileShouldSpawnMotesTrue), label: "FFF " + apsMethods[i]))
                        patched++;
                }

                var fleckTargets = new[]
                {
                    "Fortified.CompEffecterLaunch:ThrowExhaust",
                    "Fortified.CompAfterBurner:ThrowLaunchSmoke",
                    "Fortified.CompAfterBurner:ThrowExhaust",
                    "Fortified.CompBuildingMover:SpawnSlideFleck",
                    "Fortified.Projectile_FFF_Flare:EmitParticles",
                    "Fortified.WorldFlightPresentation:ThrowFleck",
                };
                for (int i = 0; i < fleckTargets.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(fleckTargets[i]);
                    if (m != null && Track2SMF.PatchPushPopRandMp(m, "FFF " + fleckTargets[i]))
                        patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "APS/fleck block failed: " + ex); }

            // 2. LaunchFxEmitter Rand isolation + WeatherEvent skip + CameraDriver null-guards
            try
            {
                var lfx = AccessTools.TypeByName("Fortified.LaunchFxEmitter");
                if (lfx != null)
                {
                    foreach (var name in new[] { "EjectionPuff", "EjectionColumn", "Burst", "Ignite" })
                    {
                        var m = AccessTools.DeclaredMethod(lfx, name);
                        if (m != null && Track2SMF.PatchPushPopRandMp(m, "FFF LaunchFxEmitter." + name))
                            patched++;
                    }
                    var mPuff = AccessTools.DeclaredMethod(lfx, "EjectionPuff");
                    if (mPuff != null && Wave3aUtil.PatchNullSafeCameraShake(mPuff, "FFF LaunchFxEmitter.EjectionPuff shake"))
                        patched++;

                    var mIgnite = AccessTools.DeclaredMethod(lfx, "Ignite");
                    if (mIgnite != null && Track2SMF.Patch(mIgnite, me, transpiler: nameof(TranspileLaunchFxIgnite), label: "FFF LaunchFxEmitter.Ignite"))
                        patched++;
                }

                var mTransferBurnTick = AccessTools.DeclaredMethod("Fortified.MapComponent_TransferBurn:MapComponentTick");
                if (mTransferBurnTick != null && Wave3aUtil.PatchNullSafeCameraShake(mTransferBurnTick, "FFF TransferBurn shake"))
                    patched++;

                var mMissileImpact = AccessTools.DeclaredMethod("Fortified.Projectile_MissileIncoming:MissileImpact");
                if (mMissileImpact != null && Wave3aUtil.PatchNullSafeCameraShake(mMissileImpact, "FFF MissileImpact shake"))
                    patched++;
            }
            catch (Exception ex) { Log.Error(Tag + "LaunchFx/camera block failed: " + ex); }

            // 3. ShipSeparationUtility / TransferLandingUtility / WorldObject_TransferShip / Designator_LandTransferShip
            try
            {
                var shipSepT = AccessTools.TypeByName("Fortified.ShipSeparationUtility");
                if (shipSepT != null)
                {
                    mShipSeparate = AccessTools.DeclaredMethod(shipSepT, "Separate");
                    mShipHandleOrigin = AccessTools.DeclaredMethod(shipSepT, "HandleOrigin");
                    mShipSendLetter = AccessTools.DeclaredMethod(shipSepT, "SendLetter");

                    var mLaunch = AccessTools.DeclaredMethod(shipSepT, "Launch");
                    var mDebugSep = AccessTools.DeclaredMethod(shipSepT, "DebugSeparateNow");
                    if (mLaunch != null && mShipSeparate != null)
                    {
                        Track2SMF.Patch(mLaunch, me, prefix: nameof(PreShipLaunchSync), label: "FFF ShipSeparationUtility.Launch");
                        patched++;
                    }
                    if (mDebugSep != null && mShipSeparate != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncShipDebugSeparateNow)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDebugSep, me, prefix: nameof(PreShipDebugSeparateNow), label: "FFF ShipSeparationUtility.DebugSeparateNow");
                        patched++;
                    }
                    if (mShipSeparate != null)
                    {
                        Track2SMF.Patch(mShipSeparate, typeof(Wave3aUtil), transpiler: nameof(Wave3aUtil.TranspileInlineExecuteWhenFinished), label: "FFF ShipSeparationUtility.Separate inline");
                        patched++;
                    }

                    // Intercept takeoff cutscene closure (<Separate>b__1) -> invoke onComplete directly
                    var dc18 = shipSepT.GetNestedType("<>c__DisplayClass18_0", BindingFlags.NonPublic | BindingFlags.Public);
                    if (dc18 != null)
                    {
                        fSep18ShipMap = AccessTools.Field(dc18, "shipMap");
                        fSep18Origin = AccessTools.Field(dc18, "origin");
                        fSep18Report = AccessTools.Field(dc18, "report");
                        fSep18Ship = AccessTools.Field(dc18, "ship");
                        fSep18ConsoleThing = AccessTools.Field(dc18, "consoleThing");
                        var mB1 = AccessTools.DeclaredMethod(dc18, "<Separate>b__1");
                        if (mB1 != null && mShipHandleOrigin != null && mShipSendLetter != null)
                        {
                            Track2SMF.Patch(mB1, me, prefix: nameof(PreShipSeparateCutsceneSkip), label: "FFF ShipSeparationUtility.<Separate>b__1");
                            patched++;
                        }
                    }
                }

                var tluT = AccessTools.TypeByName("Fortified.TransferLandingUtility");
                if (tluT != null)
                {
                    fSkipLandingCutscene = AccessTools.Field(tluT, "skipLandingCutscene");
                    mTransferBeginLanding = AccessTools.DeclaredMethod(tluT, "BeginLanding");
                    mTransferLandAuto = AccessTools.DeclaredMethod(tluT, "LandAutomatically");
                    mTransferLand = AccessTools.DeclaredMethod(tluT, "Land");
                    mTransferCanLandAt = AccessTools.DeclaredMethod(tluT, "CanLandAt");
                    mTransferTryFindOffset = AccessTools.DeclaredMethod(tluT, "TryFindLandingOffset");
                    mTransferTextKey = AccessTools.DeclaredMethod("Fortified.TransferText:Key", new[] { typeof(string), typeof(Map) });
                    var mStartTargeting = AccessTools.DeclaredMethod(tluT, "StartTargeting");

                    if (mTransferBeginLanding != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferBeginLanding)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTransferBeginLanding, me, prefix: nameof(PreTransferBeginLanding), label: "FFF TransferLandingUtility.BeginLanding sync");
                        Track2SMF.Patch(mTransferBeginLanding, typeof(Wave3aUtil), transpiler: nameof(Wave3aUtil.TranspileInlineQueueLongEvent), label: "FFF TransferLandingUtility.BeginLanding inline");
                        patched++;
                    }
                    var dc12 = tluT.GetNestedType("<>c__DisplayClass12_0", BindingFlags.NonPublic | BindingFlags.Public);
                    var m12b0 = dc12 == null ? null : AccessTools.DeclaredMethod(dc12, "<BeginLanding>b__0");
                    if (m12b0 != null)
                    {
                        Track2SMF.Patch(m12b0, typeof(Wave3aUtil), transpiler: nameof(Wave3aUtil.TranspileInlineExecuteWhenFinished), label: "FFF TransferLandingUtility.<BeginLanding>b__0");
                        patched++;
                    }
                    if (mStartTargeting != null)
                    {
                        Track2SMF.Patch(mStartTargeting, me, prefix: nameof(PreStartTargetingIssuerOnly), label: "FFF TransferLandingUtility.StartTargeting");
                        patched++;
                    }
                    if (mTransferLandAuto != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferLandAuto)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTransferLandAuto, me, prefix: nameof(PreTransferLandAuto), label: "FFF TransferLandingUtility.LandAutomatically");
                        patched++;
                    }
                    if (mTransferLand != null)
                    {
                        Track2SMF.Patch(mTransferLand, me, prefix: nameof(PreTransferLandSkipCutscene), finalizer: nameof(FinTransferLandSkipCutscene), label: "FFF TransferLandingUtility.Land skipCutscene");
                        Track2SMF.Patch(mTransferLand, typeof(Wave3aUtil), transpiler: nameof(Wave3aUtil.TranspileInlineQueueLongEvent), label: "FFF TransferLandingUtility.Land inline");
                        patched++;
                    }
                }

                var desigLandT = AccessTools.TypeByName("Fortified.Designator_LandTransferShip");
                if (desigLandT != null && mTransferLand != null)
                {
                    fDesigLandShip = AccessTools.Field(desigLandT, "ship");
                    fDesigLandMap = AccessTools.Field(desigLandT, "map");
                    fDesigLandTurns = AccessTools.Field(desigLandT, "turns");
                    fDesigLandCells = AccessTools.Field(desigLandT, "cells");
                    fDesigLandRotBlock = AccessTools.Field(desigLandT, "rotationBlock");
                    mDesigLandOffsetFor = AccessTools.DeclaredMethod(desigLandT, "OffsetFor");
                    var mDesigSingle = AccessTools.DeclaredMethod(desigLandT, "DesignateSingleCell", new[] { typeof(IntVec3) });
                    if (mDesigSingle != null && fDesigLandShip != null && fDesigLandMap != null && mDesigLandOffsetFor != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDesignateLandTransferShip));
                        Track2SMF.Patch(mDesigSingle, me, prefix: nameof(PreDesignateLandTransferShip), prefixPriority: Priority.First + 2, label: "FFF Designator_LandTransferShip.DesignateSingleCell");
                        patched++;
                    }
                }

                var woShipT = AccessTools.TypeByName("Fortified.WorldObject_TransferShip");
                if (woShipT != null)
                {
                    fTransferLandingTarget = AccessTools.Field(woShipT, "landingTarget");
                    mTransferDebugNextPhase = AccessTools.DeclaredMethod(woShipT, "DebugNextPhase");
                    mTransferImpact = AccessTools.DeclaredMethod(woShipT, "Impact");
                    mTransferArrive = AccessTools.DeclaredMethod(woShipT, "Arrive");

                    // Skip automatic ExecuteWhenFinished -> BeginLanding on arrival in MP
                    var mArriveAuto = AccessTools.DeclaredMethod(woShipT, "<Arrive>b__56_0");
                    if (mArriveAuto != null)
                    {
                        Track2SMF.Patch(mArriveAuto, me, prefix: nameof(PreSkipInMp), label: "FFF WorldObject_TransferShip.<Arrive>b__56_0");
                        patched++;
                    }

                    // Cancel landing target gizmo (<GetGizmos>b__69_2)
                    var mCancelLand = AccessTools.DeclaredMethod(woShipT, "<GetGizmos>b__69_2");
                    if (mCancelLand != null && fTransferLandingTarget != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferShipCancelLanding)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mCancelLand, me, prefix: nameof(PreTransferShipCancelLanding), label: "FFF WorldObject_TransferShip.<GetGizmos>b__69_2");
                        patched++;
                    }

                    // AbandonMap gizmo (<GetGizmos>b__69_4)
                    var mAbandon = AccessTools.DeclaredMethod(woShipT, "<GetGizmos>b__69_4");
                    if (mAbandon != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferShipAbandon)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAbandon, me, prefix: nameof(PreTransferShipAbandon), label: "FFF WorldObject_TransferShip.<GetGizmos>b__69_4");
                        patched++;
                    }

                    // Dev gizmos: DebugNextPhase, Impact, Arrive (UI-only)
                    if (mTransferDebugNextPhase != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferShipDebugNextPhase)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTransferDebugNextPhase, me, prefix: nameof(PreTransferShipDebugNextPhase), label: "FFF WorldObject_TransferShip.DebugNextPhase");
                        patched++;
                    }
                    if (mTransferImpact != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferShipImpact)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTransferImpact, me, prefix: nameof(PreTransferShipImpact), label: "FFF WorldObject_TransferShip.Impact");
                        patched++;
                    }
                    if (mTransferArrive != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferShipArrive)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTransferArrive, me, prefix: nameof(PreTransferShipArrive), label: "FFF WorldObject_TransferShip.Arrive");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "TransferShip block failed: " + ex); }

            // 4. MapComponent_EWControl & ITab_WarRoom
            try
            {
                tEwControl = AccessTools.TypeByName("Fortified.MapComponent_EWControl");
                tEwDeviceGroup = AccessTools.TypeByName("Fortified.EWDeviceGroup");
                tEngagePolicy = AccessTools.TypeByName("Fortified.EngagePolicy");
                tEngagePriority = AccessTools.TypeByName("Fortified.EngagePriority");
                tHoldFireClassDef = AccessTools.TypeByName("Fortified.HoldFireClassDef");
                if (tEwControl != null)
                {
                    mEwSilence = AccessTools.DeclaredMethod(tEwControl, "Silence");
                    mEwRestore = AccessTools.DeclaredMethod(tEwControl, "Restore");
                    mEwSetPower = AccessTools.DeclaredMethod(tEwControl, "SetPower");
                    mEwSetThrottle = AccessTools.DeclaredMethod(tEwControl, "SetThrottle");
                    fEwAutoEngage = AccessTools.Field(tEwControl, "autoEngage");
                    fEwEngagePolicy = AccessTools.Field(tEwControl, "engagePolicy");
                    fEwPriority = AccessTools.Field(tEwControl, "priority");
                    fEwEngageNeutral = AccessTools.Field(tEwControl, "engageNeutral");
                    fEwChannelCap = AccessTools.Field(tEwControl, "channelCap");
                    fEwHoldFireClasses = AccessTools.Field(tEwControl, "holdFireClasses");

                    if (mEwSilence != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncEwSilence)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mEwSilence, me, prefix: nameof(PreEwSilence), label: "FFF EWControl.Silence");
                        patched++;
                    }
                    if (mEwRestore != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncEwRestore)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mEwRestore, me, prefix: nameof(PreEwRestore), label: "FFF EWControl.Restore");
                        patched++;
                    }
                    if (mEwSetPower != null && tEwDeviceGroup != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncEwSetPower)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mEwSetPower, me, prefix: nameof(PreEwSetPower), label: "FFF EWControl.SetPower");
                        patched++;
                    }
                    if (mEwSetThrottle != null && tEwDeviceGroup != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncEwSetThrottle)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mEwSetThrottle, me, prefix: nameof(PreEwSetThrottle), label: "FFF EWControl.SetThrottle");
                        patched++;
                    }

                    var mDrawRoe = AccessTools.DeclaredMethod("Fortified.ITab_WarRoom:DrawRoe");
                    if (mDrawRoe != null && fEwAutoEngage != null && fEwEngagePolicy != null && fEwPriority != null && fEwEngageNeutral != null && fEwChannelCap != null && fEwHoldFireClasses != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncEwRoe));
                        Track2SMF.Patch(mDrawRoe, me, prefix: nameof(PreDrawRoe), finalizer: nameof(FinDrawRoe), label: "FFF ITab_WarRoom.DrawRoe");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "EWControl/WarRoom block failed: " + ex); }

            // 5. CompMissileLauncher_WorldTargeting
            try
            {
                tMissileLauncherWorld = AccessTools.TypeByName("Fortified.CompMissileLauncher_WorldTargeting");
                if (tMissileLauncherWorld != null)
                {
                    mTryLaunchRound = AccessTools.DeclaredMethod(tMissileLauncherWorld, "TryLaunchRound");
                    if (mTryLaunchRound != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncMissileLauncherTryLaunchRound));
                        Track2SMF.Patch(mTryLaunchRound, me, prefix: nameof(PreMissileLauncherTryLaunchRound), label: "FFF CompMissileLauncher_WorldTargeting.TryLaunchRound");
                        patched++;
                    }
                    var mCore = AccessTools.DeclaredMethod(tMissileLauncherWorld, "TryLaunchRoundCore");
                    if (mCore != null)
                    {
                        Track2SMF.Patch(mCore, me, transpiler: nameof(TranspileLauncherCoreFaction), label: "FFF CompMissileLauncher_WorldTargeting.TryLaunchRoundCore faction");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "MissileLauncherWorld block failed: " + ex); }

            // 6. CompStrikeConsole & Dialog_StrikePlan
            try
            {
                tStrikeConsole = AccessTools.TypeByName("Fortified.CompStrikeConsole");
                tStrikeWave = AccessTools.TypeByName("Fortified.StrikeWave");
                var tStrikeMission = AccessTools.TypeByName("Fortified.StrikeMission");
                var tStrikeSortie = AccessTools.TypeByName("Fortified.StrikeSortie");
                if (tStrikeConsole != null)
                {
                    mStrikeCommit = AccessTools.DeclaredMethod(tStrikeConsole, "Commit");
                    mStrikeApplyAdj = AccessTools.DeclaredMethod(tStrikeConsole, "ApplyAdjustment");
                    mStrikeTryFire = AccessTools.DeclaredMethod(tStrikeConsole, "TryFireFromUI");
                    mStrikeCancel = AccessTools.DeclaredMethod(tStrikeConsole, "CancelMission");
                    mStrikeFinishComp = AccessTools.DeclaredMethod(tStrikeConsole, "FinishComputation");
                    fStrikeMission = AccessTools.Field(tStrikeConsole, "mission");
                    fMissionWaves = tStrikeMission == null ? null : AccessTools.Field(tStrikeMission, "waves");
                    fMissionSorties = tStrikeMission == null ? null : AccessTools.Field(tStrikeMission, "sorties");
                    fSortieLaunchOrdered = tStrikeSortie == null ? null : AccessTools.Field(tStrikeSortie, "launchOrdered");
                    fWaveAutoFire = tStrikeWave == null ? null : AccessTools.Field(tStrikeWave, "autoFire");

                    if (mStrikeCommit != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStrikeCommit)).ExposeParameter(1);
                        Track2SMF.Patch(mStrikeCommit, me, prefix: nameof(PreStrikeCommit), label: "FFF CompStrikeConsole.Commit");
                        patched++;
                    }
                    if (mStrikeApplyAdj != null && tStrikeWave != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStrikeApplyAdjustment)).ExposeParameter(1);
                        Track2SMF.Patch(mStrikeApplyAdj, me, prefix: nameof(PreStrikeApplyAdjustment), label: "FFF CompStrikeConsole.ApplyAdjustment");
                        patched++;
                    }
                    if (mStrikeTryFire != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStrikeTryFire)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mStrikeTryFire, me, prefix: nameof(PreStrikeTryFire), label: "FFF CompStrikeConsole.TryFireFromUI");
                        patched++;
                    }
                    if (mStrikeCancel != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStrikeCancel));
                        Track2SMF.Patch(mStrikeCancel, me, prefix: nameof(PreStrikeCancel), label: "FFF CompStrikeConsole.CancelMission");
                        patched++;
                    }
                    if (mStrikeFinishComp != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStrikeFinishComputation)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mStrikeFinishComp, me, prefix: nameof(PreStrikeFinishComputation), label: "FFF CompStrikeConsole.FinishComputation");
                        patched++;
                    }

                    // Sortie launchOrdered gizmo lambda
                    var dc59_1 = tStrikeConsole.GetNestedType("<>c__DisplayClass59_1", BindingFlags.NonPublic | BindingFlags.Public);
                    var mSortieLaunch = dc59_1 == null ? null : AccessTools.DeclaredMethod(dc59_1, "<CompGetGizmosExtra>b__1");
                    if (mSortieLaunch != null && fStrikeMission != null && fMissionSorties != null && fSortieLaunchOrdered != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStrikeOrderSortie)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mSortieLaunch, me, prefix: nameof(PreStrikeOrderSortie), label: "FFF CompStrikeConsole.<CompGetGizmosExtra>b__1");
                        patched++;
                    }

                    // Dialog_StrikePlan wave.autoFire toggle
                    var dlgStrikeT = AccessTools.TypeByName("Fortified.Dialog_StrikePlan");
                    if (dlgStrikeT != null && fMissionWaves != null && fWaveAutoFire != null)
                    {
                        fDlgStrikeConsole = AccessTools.Field(dlgStrikeT, "console");
                        fDlgStrikeMission = AccessTools.Field(dlgStrikeT, "mission");
                        var mDrawWave = AccessTools.DeclaredMethod(dlgStrikeT, "DrawExecutionWave");
                        if (mDrawWave != null && fDlgStrikeConsole != null && fDlgStrikeMission != null)
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncStrikeSetWaveAutoFire)).CancelIfAnyArgNull();
                            Track2SMF.Patch(mDrawWave, me, prefix: nameof(PreStrikeDrawExecWave), finalizer: nameof(FinStrikeDrawExecWave), label: "FFF Dialog_StrikePlan.DrawExecutionWave");
                            patched++;
                        }
                    }

                    // M5: Snapshot/restore destroyed refs during Saving on StrikeMission, StrikeSlot, StrikeSortie so Host live state never mutates on save
                    var tStrikeSlot = AccessTools.TypeByName("Fortified.StrikeSlot");
                    fMissionTargetParent = tStrikeMission == null ? null : AccessTools.Field(tStrikeMission, "targetParent");
                    var mMissionExpose = tStrikeMission == null ? null : AccessTools.DeclaredMethod(tStrikeMission, "ExposeData");
                    if (mMissionExpose != null && fMissionTargetParent != null)
                    {
                        Track2SMF.Patch(mMissionExpose, me, prefix: nameof(PreStrikeMissionExpose), finalizer: nameof(FinStrikeMissionExpose), label: "FFF StrikeMission.ExposeData");
                        patched++;
                    }
                    fSlotLauncher = tStrikeSlot == null ? null : AccessTools.Field(tStrikeSlot, "launcher");
                    fSlotRound = tStrikeSlot == null ? null : AccessTools.Field(tStrikeSlot, "round");
                    fSlotTrack = tStrikeSlot == null ? null : AccessTools.Field(tStrikeSlot, "track");
                    var mSlotExpose = tStrikeSlot == null ? null : AccessTools.DeclaredMethod(tStrikeSlot, "ExposeData");
                    if (mSlotExpose != null && fSlotLauncher != null && fSlotRound != null && fSlotTrack != null)
                    {
                        Track2SMF.Patch(mSlotExpose, me, prefix: nameof(PreStrikeSlotExpose), finalizer: nameof(FinStrikeSlotExpose), label: "FFF StrikeSlot.ExposeData");
                        patched++;
                    }
                    fSortieCraft = tStrikeSortie == null ? null : AccessTools.Field(tStrikeSortie, "craft");
                    fSortieGate = tStrikeSortie == null ? null : AccessTools.Field(tStrikeSortie, "gate");
                    var mSortieExpose = tStrikeSortie == null ? null : AccessTools.DeclaredMethod(tStrikeSortie, "ExposeData");
                    if (mSortieExpose != null && fSortieCraft != null && fSortieGate != null)
                    {
                        Track2SMF.Patch(mSortieExpose, me, prefix: nameof(PreStrikeSortieExpose), finalizer: nameof(FinStrikeSortieExpose), label: "FFF StrikeSortie.ExposeData");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "StrikeConsole block failed: " + ex); }

            // 7. CompMissileAssemblyBench & ITab_MissileInventory
            try
            {
                tAssemblyBench = AccessTools.TypeByName("Fortified.CompMissileAssemblyBench");
                tBenchOutputMode = AccessTools.TypeByName("Fortified.BenchOutputMode");
                if (tAssemblyBench != null)
                {
                    mBenchSetDraft = AccessTools.DeclaredMethod(tAssemblyBench, "SetDraft");
                    mBenchPlaceOrder = AccessTools.DeclaredMethod(tAssemblyBench, "PlaceOrder");
                    mBenchSetRemaining = AccessTools.DeclaredMethod(tAssemblyBench, "SetRemaining");
                    mBenchSetOutputMode = AccessTools.DeclaredMethod(tAssemblyBench, "SetOutputMode");
                    mBenchCancelOrder = AccessTools.DeclaredMethod(tAssemblyBench, "CancelOrder");

                    if (mBenchSetDraft != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncBenchSetDraft)).ExposeParameter(1);
                        Track2SMF.Patch(mBenchSetDraft, me, prefix: nameof(PreBenchSetDraft), label: "FFF CompMissileAssemblyBench.SetDraft");
                        patched++;
                    }
                    if (mBenchPlaceOrder != null && tBenchOutputMode != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncBenchPlaceOrder)).ExposeParameter(1);
                        Track2SMF.Patch(mBenchPlaceOrder, me, prefix: nameof(PreBenchPlaceOrder), label: "FFF CompMissileAssemblyBench.PlaceOrder");
                        patched++;
                    }
                    if (mBenchSetRemaining != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncBenchSetRemaining)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mBenchSetRemaining, me, prefix: nameof(PreBenchSetRemaining), label: "FFF CompMissileAssemblyBench.SetRemaining");
                        patched++;
                    }
                    if (mBenchSetOutputMode != null && tBenchOutputMode != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncBenchSetOutputMode)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mBenchSetOutputMode, me, prefix: nameof(PreBenchSetOutputMode), label: "FFF CompMissileAssemblyBench.SetOutputMode");
                        patched++;
                    }
                    if (mBenchCancelOrder != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncBenchCancelOrder)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mBenchCancelOrder, me, prefix: nameof(PreBenchCancelOrder), label: "FFF CompMissileAssemblyBench.CancelOrder");
                        patched++;
                    }
                }

                mEjectMissile = AccessTools.DeclaredMethod("Fortified.ITab_MissileInventory:EjectMissile");
                if (mEjectMissile != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncEjectMissile));
                    Track2SMF.Patch(mEjectMissile, me, prefix: nameof(PreEjectMissile), label: "FFF ITab_MissileInventory.EjectMissile");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "AssemblyBench/Inventory block failed: " + ex); }

            // 8. CompTransferConsole
            try
            {
                tTransferConsole = AccessTools.TypeByName("Fortified.CompTransferConsole");
                if (tTransferConsole != null)
                {
                    mTcSetPlan = AccessTools.DeclaredMethod(tTransferConsole, "SetPlan");
                    mTcAbortPlan = AccessTools.DeclaredMethod(tTransferConsole, "AbortPlan");
                    mTcBeginLaunch = AccessTools.DeclaredMethod(tTransferConsole, "BeginLaunchSequence");
                    mTcSetShipName = AccessTools.DeclaredMethod(tTransferConsole, "SetShipName");
                    mTcDebugFillFuel = AccessTools.DeclaredMethod(tTransferConsole, "DebugFillFuel");
                    mTcBeginCountdown = AccessTools.DeclaredMethod(tTransferConsole, "BeginCountdown");
                    fTcCountdownEndTick = AccessTools.Field(tTransferConsole, "countdownEndTick");

                    if (mTcSetPlan != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTcSetPlan)).ExposeParameter(1);
                        Track2SMF.Patch(mTcSetPlan, me, prefix: nameof(PreTcSetPlan), label: "FFF CompTransferConsole.SetPlan");
                        patched++;
                    }
                    if (mTcAbortPlan != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTcAbortPlan)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTcAbortPlan, me, prefix: nameof(PreTcAbortPlan), label: "FFF CompTransferConsole.AbortPlan");
                        patched++;
                    }
                    if (mTcBeginLaunch != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTcBeginLaunch)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTcBeginLaunch, me, prefix: nameof(PreTcBeginLaunch), label: "FFF CompTransferConsole.BeginLaunchSequence");
                        patched++;
                    }
                    if (mTcSetShipName != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTcSetShipName));
                        Track2SMF.Patch(mTcSetShipName, me, prefix: nameof(PreTcSetShipName), label: "FFF CompTransferConsole.SetShipName");
                        patched++;
                    }
                    if (mTcDebugFillFuel != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTcDebugFillFuel)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTcDebugFillFuel, me, prefix: nameof(PreTcDebugFillFuel), label: "FFF CompTransferConsole.DebugFillFuel");
                        patched++;
                    }
                    if (mTcBeginCountdown != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTcBeginCountdown)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mTcBeginCountdown, me, prefix: nameof(PreTcBeginCountdown), label: "FFF CompTransferConsole.BeginCountdown");
                        patched++;
                    }
                    var mSkipCd = AccessTools.DeclaredMethod(tTransferConsole, "<CompGetGizmosExtra>b__63_5");
                    if (mSkipCd != null && fTcCountdownEndTick != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTcSkipCountdown)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mSkipCd, me, prefix: nameof(PreTcSkipCountdown), label: "FFF CompTransferConsole.<CompGetGizmosExtra>b__63_5");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "TransferConsole block failed: " + ex); }

            // 9. Piles + ArtilleryStrike + Aerocraft + WorldFlight
            try
            {
                tStructuralPile = AccessTools.TypeByName("Fortified.CompStructuralPile");
                mPileOrderLink = AccessTools.DeclaredMethod("Fortified.PileLinkUtility:OrderLink");
                mPileOrderDismantle = AccessTools.DeclaredMethod("Fortified.PileLinkUtility:OrderDismantle");
                if (tStructuralPile != null)
                {
                    mPileCancelOrder = AccessTools.DeclaredMethod(tStructuralPile, "CancelOrder");
                    mPileCompleteOrder = AccessTools.DeclaredMethod(tStructuralPile, "CompleteOrder");
                    fPileOrders = AccessTools.Field(tStructuralPile, "orders");
                    pPileCurrentOrder = AccessTools.Property(tStructuralPile, "CurrentOrder");

                    if (mPileOrderLink != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPileOrderLink)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mPileOrderLink, me, prefix: nameof(PrePileOrderLink), label: "FFF PileLinkUtility.OrderLink");
                        patched++;
                    }
                    if (mPileOrderDismantle != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPileOrderDismantle)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mPileOrderDismantle, me, prefix: nameof(PrePileOrderDismantle), label: "FFF PileLinkUtility.OrderDismantle");
                        patched++;
                    }
                    if (mPileCancelOrder != null && fPileOrders != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPileCancelOrder)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mPileCancelOrder, me, prefix: nameof(PrePileCancelOrder), label: "FFF CompStructuralPile.CancelOrder");
                        patched++;
                    }
                    var dc48 = tStructuralPile.GetNestedType("<>c__DisplayClass48_0", BindingFlags.NonPublic | BindingFlags.Public);
                    var mDevComp = dc48 == null ? null : AccessTools.DeclaredMethod(dc48, "<CompGetGizmosExtra>b__1");
                    fPileDisp48This = dc48 == null ? null : AccessTools.Field(dc48, "<>4__this");
                    if (mDevComp != null && fPileDisp48This != null && mPileCompleteOrder != null && pPileCurrentOrder != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPileDevCompleteOrder)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDevComp, me, prefix: nameof(PrePileDevCompleteOrder), label: "FFF CompStructuralPile.<CompGetGizmosExtra>b__1");
                        patched++;
                    }
                }

                tArtilleryStrike = AccessTools.TypeByName("Fortified.CompArtilleryStrike");
                if (tArtilleryStrike != null)
                {
                    mArtStartSustained = AccessTools.DeclaredMethod(tArtilleryStrike, "StartSustainedFire");
                    mArtStopSustained = AccessTools.DeclaredMethod(tArtilleryStrike, "StopSustainedFire");
                    mArtSetFireForEffect = AccessTools.DeclaredMethod(tArtilleryStrike, "SetFireForEffect", new[] { typeof(bool) });
                    if (mArtStartSustained != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncArtStartSustained)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mArtStartSustained, me, prefix: nameof(PreArtStartSustained), label: "FFF CompArtilleryStrike.StartSustainedFire");
                        patched++;
                    }
                    if (mArtStopSustained != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncArtStopSustained)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mArtStopSustained, me, prefix: nameof(PreArtStopSustained), label: "FFF CompArtilleryStrike.StopSustainedFire");
                        patched++;
                    }
                    if (mArtSetFireForEffect != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncArtSetFireForEffect)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mArtSetFireForEffect, me, prefix: nameof(PreArtSetFireForEffect), label: "FFF CompArtilleryStrike.SetFireForEffect");
                        patched++;
                    }
                }

                tIAerocraftLaunchMount = AccessTools.TypeByName("Fortified.IAerocraftLaunchMount");
                pIMountParent = tIAerocraftLaunchMount == null ? null : AccessTools.Property(tIAerocraftLaunchMount, "Parent");
                pIMountHeld = tIAerocraftLaunchMount == null ? null : AccessTools.Property(tIAerocraftLaunchMount, "HeldContainer");
                tAerocraftVtolMount = AccessTools.TypeByName("Fortified.AerocraftVtolMount");
                tBuildingAerocraft = AccessTools.TypeByName("Fortified.Building_Aerocraft");

                tAirDefenseNet = AccessTools.TypeByName("Fortified.WorldComponent_AirDefenseNetwork");
                pAdnCurrent = tAirDefenseNet == null ? null : AccessTools.Property(tAirDefenseNet, "Current");
                pAdnTracks = tAirDefenseNet == null ? null : AccessTools.Property(tAirDefenseNet, "Tracks");
                tIAirDefenseTrack = AccessTools.TypeByName("Fortified.IAirDefenseTrack");
                var tIAirTrack = AccessTools.TypeByName("Fortified.IAirTrack");
                pIAirTrackSelf = tIAirTrack == null ? null : AccessTools.Property(tIAirTrack, "Self");

                mAerocraftSortieLaunch = AccessTools.DeclaredMethod("Fortified.AerocraftSortie:Launch");
                if (mAerocraftSortieLaunch != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncAerocraftSortieLaunch));
                    Track2SMF.Patch(mAerocraftSortieLaunch, me, prefix: nameof(PreAerocraftSortieLaunch), label: "FFF AerocraftSortie.Launch");
                    patched++;
                }

                tAerocraftLauncher = AccessTools.TypeByName("Fortified.Building_AerocraftLauncher");
                if (tAerocraftLauncher != null)
                {
                    mLauncherSetArming = AccessTools.DeclaredMethod(tAerocraftLauncher, "SetArming");
                    mHardpointsDropAll = AccessTools.DeclaredMethod("Fortified.AerocraftHardpoints:DropAll");
                    if (mLauncherSetArming != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncLauncherSetArming));
                        Track2SMF.Patch(mLauncherSetArming, me, prefix: nameof(PreLauncherSetArming), label: "FFF Building_AerocraftLauncher.SetArming");
                        patched++;
                    }
                    var dc37 = tAerocraftLauncher.GetNestedType("<>c__DisplayClass37_0", BindingFlags.NonPublic | BindingFlags.Public);
                    var mDrop = dc37 == null ? null : AccessTools.DeclaredMethod(dc37, "<GetGizmos>b__0");
                    if (mDrop != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncLauncherDropAll)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDrop, me, prefix: nameof(PreLauncherDropAll), label: "FFF Building_AerocraftLauncher.<GetGizmos>b__0");
                        patched++;
                    }
                }

                tAerocraftRunwayHead = AccessTools.TypeByName("Fortified.Building_AerocraftRunwayHead");
                if (tAerocraftRunwayHead != null)
                {
                    fRunwayNoRoof = AccessTools.Field(tAerocraftRunwayHead, "noRoof");
                    mRunwayApplyNoRoof = AccessTools.DeclaredMethod(tAerocraftRunwayHead, "ApplyNoRoof");
                    var mToggleRoof = AccessTools.DeclaredMethod(tAerocraftRunwayHead, "<GetGizmos>b__35_1");
                    if (mToggleRoof != null && fRunwayNoRoof != null && mRunwayApplyNoRoof != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRunwayToggleNoRoof)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mToggleRoof, me, prefix: nameof(PreRunwayToggleNoRoof), label: "FFF Building_AerocraftRunwayHead.<GetGizmos>b__35_1");
                        patched++;
                    }
                }

                tWorldAerocraft = AccessTools.TypeByName("Fortified.WorldObject_Aerocraft");
                if (tWorldAerocraft != null)
                {
                    mAeroAttackSite = AccessTools.DeclaredMethod(tWorldAerocraft, "AttackSite");
                    mAeroFireIntoSite = AccessTools.DeclaredMethod(tWorldAerocraft, "FireIntoSite");
                    mAeroOrderStrafe = AccessTools.DeclaredMethod(tWorldAerocraft, "OrderStrafe");
                    mAeroLeaveSite = AccessTools.DeclaredMethod(tWorldAerocraft, "LeaveSite");
                    mAeroRetarget = AccessTools.DeclaredMethod(tWorldAerocraft, "Retarget");
                    mAeroReturnHome = AccessTools.DeclaredMethod(tWorldAerocraft, "ReturnHome");
                    mAeroLoiterHere = AccessTools.DeclaredMethod(tWorldAerocraft, "LoiterHere");
                    mAeroFireStore = AccessTools.DeclaredMethod(tWorldAerocraft, "FireStore");
                    mAeroFireAirToAir = AccessTools.DeclaredMethod(tWorldAerocraft, "FireAirToAir");
                    fAeroFreeAttack = AccessTools.Field(tWorldAerocraft, "freeAttack");
                    fAeroNextFreeAttackTick = AccessTools.Field(tWorldAerocraft, "nextFreeAttackTick");
                    mAeroGetHeld = AccessTools.DeclaredMethod(tWorldAerocraft, "GetDirectlyHeldThings");

                    if (mAeroAttackSite != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroAttackSite)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAeroAttackSite, me, prefix: nameof(PreAeroAttackSite), label: "FFF WorldObject_Aerocraft.AttackSite");
                        patched++;
                    }
                    if (mAeroFireIntoSite != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroFireIntoSite)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAeroFireIntoSite, me, prefix: nameof(PreAeroFireIntoSite), label: "FFF WorldObject_Aerocraft.FireIntoSite");
                        patched++;
                    }
                    if (mAeroOrderStrafe != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroOrderStrafe));
                        Track2SMF.Patch(mAeroOrderStrafe, me, prefix: nameof(PreAeroOrderStrafe), label: "FFF WorldObject_Aerocraft.OrderStrafe");
                        patched++;
                    }
                    if (mAeroLeaveSite != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroLeaveSite)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAeroLeaveSite, me, prefix: nameof(PreAeroLeaveSite), label: "FFF WorldObject_Aerocraft.LeaveSite");
                        patched++;
                    }
                    if (mAeroRetarget != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroRetarget)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAeroRetarget, me, prefix: nameof(PreAeroRetarget), label: "FFF WorldObject_Aerocraft.Retarget");
                        patched++;
                    }
                    if (mAeroReturnHome != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroReturnHome)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAeroReturnHome, me, prefix: nameof(PreAeroReturnHome), label: "FFF WorldObject_Aerocraft.ReturnHome");
                        patched++;
                    }
                    if (mAeroLoiterHere != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroLoiterHere)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAeroLoiterHere, me, prefix: nameof(PreAeroLoiterHere), label: "FFF WorldObject_Aerocraft.LoiterHere");
                        patched++;
                    }
                    if (mAeroFireStore != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroFireStore));
                        Track2SMF.Patch(mAeroFireStore, me, prefix: nameof(PreAeroFireStore), label: "FFF WorldObject_Aerocraft.FireStore");
                        patched++;
                    }
                    if (mAeroFireAirToAir != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroFireAirToAir));
                        Track2SMF.Patch(mAeroFireAirToAir, me, prefix: nameof(PreAeroFireAirToAir), label: "FFF WorldObject_Aerocraft.FireAirToAir");
                        patched++;
                    }
                    var mFreeAtk = AccessTools.DeclaredMethod(tWorldAerocraft, "<SiteMapGizmos>b__60_9");
                    if (mFreeAtk != null && fAeroFreeAttack != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAeroToggleFreeAttack)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mFreeAtk, me, prefix: nameof(PreAeroToggleFreeAttack), label: "FFF WorldObject_Aerocraft.<SiteMapGizmos>b__60_9");
                        patched++;
                    }
                }

                tCompWorldFlight = AccessTools.TypeByName("Fortified.CompWorldFlight");
                tWorldFlightGroup = AccessTools.TypeByName("Fortified.WorldFlightGroup");
                if (tCompWorldFlight != null && tWorldFlightGroup != null)
                {
                    pWorldFlightHolder = AccessTools.Property(tCompWorldFlight, "Holder");
                    fWfgMembers = AccessTools.Field(tWorldFlightGroup, "members");
                    mWfgLaunch = AccessTools.DeclaredMethod(tWorldFlightGroup, "Launch");
                    if (pWorldFlightHolder != null && fWfgMembers != null && mWfgLaunch != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncWorldFlightGroupLaunch)).ExposeParameter(4);
                        Track2SMF.Patch(mWfgLaunch, me, prefix: nameof(PreWorldFlightGroupLaunch), label: "FFF WorldFlightGroup.Launch");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Piles/Artillery/Aerocraft block failed: " + ex); }

            // 10. FortifiedCE.CompExplosiveWithCompositeCE + MapComponent_InterceptEffects
            try
            {
                var ceExpT = AccessTools.TypeByName("FortifiedCE.CompExplosiveWithCompositeCE");
                if (ceExpT != null)
                {
                    fCeCountdownTicksLeft = AccessTools.Field(ceExpT, "countdownTicksLeft");
                    var mPostSpawn = AccessTools.DeclaredMethod(ceExpT, "PostSpawnSetup", new[] { typeof(bool) });
                    if (mPostSpawn != null && fCeCountdownTicksLeft != null)
                    {
                        Track2SMF.Patch(mPostSpawn, me, prefix: nameof(PreCeExplosivePostSpawn), finalizer: nameof(FinCeExplosivePostSpawn), label: "FFF CE CompExplosiveWithCompositeCE.PostSpawnSetup");
                        patched++;
                    }
                    var mDevTrig = AccessTools.DeclaredMethod(ceExpT, "<CompGetGizmosExtra>b__36_0");
                    if (mDevTrig != null && fCeCountdownTicksLeft != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCeExplosiveDevTrigger)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDevTrig, me, prefix: nameof(PreCeExplosiveDevTrigger), label: "FFF CE CompExplosiveWithCompositeCE.<CompGetGizmosExtra>b__36_0");
                        patched++;
                    }
                }

                tInterceptEffects = AccessTools.TypeByName("Fortified.MapComponent_InterceptEffects");
                if (tInterceptEffects != null)
                {
                    fIeLastBurstTick = AccessTools.Field(tInterceptEffects, "lastBurstTick");
                    fIeRecentBursts = AccessTools.Field(tInterceptEffects, "recentBursts");
                    fIeLastWeatherFlashTick = AccessTools.Field(tInterceptEffects, "lastWeatherFlashTick");
                    var mMapCompExpose = AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.ExposeData));
                    if (mMapCompExpose != null && fIeLastBurstTick != null && fIeRecentBursts != null && fIeLastWeatherFlashTick != null)
                    {
                        h.Patch(mMapCompExpose, postfix: new HarmonyMethod(me, nameof(PostMapComponentExposeInterceptEffects)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "CE Explosive/InterceptEffects block failed: " + ex); }

            Log.Message($"{Tag}installed {patched} Wave 3A patches.");
        }

        // --- Helpers ---
        private static bool ShouldSpawnMotesAlwaysTrueInMp(Vector3 loc, Map map, bool drawOffscreen)
            => MP.IsInMultiplayer || loc.ShouldSpawnMotesAt(map, drawOffscreen);

        private static IEnumerable<CodeInstruction> TranspileShouldSpawnMotesTrue(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MShouldSpawnMotes3 != null && ci.Calls(MShouldSpawnMotes3))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MShouldSpawnMotesMpTrue;
                }
                yield return ci;
            }
        }

        private static void AddWeatherEventSkipInMp(WeatherEventHandler handler, WeatherEvent newEvent)
        {
            if (MP.IsInMultiplayer) return;
            handler?.AddEvent(newEvent);
        }

        private static IEnumerable<CodeInstruction> TranspileLaunchFxIgnite(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in Wave3aUtil.TranspileNullSafeCameraShake(instructions))
            {
                if (MAddWeatherEvent != null && ci.Calls(MAddWeatherEvent))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MAddWeatherEventSkipInMp;
                }
                yield return ci;
            }
        }

        private static bool PreSkipInMp() => !MP.IsInMultiplayer;

        // --- Ship separation & transfer landing ---
        private static bool PreShipLaunchSync(object console)
        {
            if (!MP.IsInMultiplayer || console == null) return true;
            mShipSeparate.Invoke(null, new[] { console, (object)false });
            return false;
        }

        private static bool PreShipDebugSeparateNow(object console)
        {
            if (!MP.IsInMultiplayer || console == null) return true;
            if (Wave3aUtil.InMpUi())
            {
                var parent = (console as ThingComp)?.parent;
                if (parent != null) SyncShipDebugSeparateNow(parent);
                return false;
            }
            mShipSeparate.Invoke(null, new[] { console, (object)true });
            return false;
        }

        private static void SyncShipDebugSeparateNow(ThingWithComps consoleParent)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null) mShipSeparate?.Invoke(null, new[] { comp, (object)true });
        }

        private static bool PreShipSeparateCutsceneSkip(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var shipMap = fSep18ShipMap?.GetValue(__instance) as Map;
            var origin = fSep18Origin?.GetValue(__instance) as Map;
            var report = fSep18Report?.GetValue(__instance);
            var ship = fSep18Ship?.GetValue(__instance) as WorldObject;
            var consoleThing = fSep18ConsoleThing?.GetValue(__instance) as Thing;

            bool focusLocal = Find.CameraDriver != null && (MP.IsExecutingSyncCommandIssuedBySelf || ship?.Faction == MP.RealPlayerFaction);
            if (focusLocal && shipMap != null && Current.Game != null)
                Current.Game.CurrentMap = shipMap;

            if (origin != null && report != null)
                mShipHandleOrigin.Invoke(null, new[] { origin, report });
            if (ship != null && report != null)
                mShipSendLetter.Invoke(null, new[] { ship, report });
            if (focusLocal && consoleThing != null && consoleThing.Spawned)
                CameraJumper.TryJump(consoleThing);

            return false;
        }

        private static bool PreTransferBeginLanding(WorldObject ship)
        {
            if (!Wave3aUtil.InMpUi() || ship == null) return true;
            SyncTransferBeginLanding(ship);
            return false;
        }

        private static void SyncTransferBeginLanding(WorldObject ship)
        {
            if (ship != null && !ship.Destroyed)
                mTransferBeginLanding?.Invoke(null, new object[] { ship });
        }

        private static bool PreStartTargetingIssuerOnly()
            => !MP.IsInMultiplayer || MP.IsExecutingSyncCommandIssuedBySelf;

        private static bool PreTransferLandAuto(WorldObject ship)
        {
            if (!Wave3aUtil.InMpUi() || ship == null) return true;
            SyncTransferLandAuto(ship);
            return false;
        }

        private static void SyncTransferLandAuto(WorldObject ship)
        {
            if (ship != null && !ship.Destroyed)
                mTransferLandAuto?.Invoke(null, new object[] { ship });
        }

        private static void PreTransferLandSkipCutscene(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || fSkipLandingCutscene == null) return;
            __state = (bool)fSkipLandingCutscene.GetValue(null);
            fSkipLandingCutscene.SetValue(null, true);
        }

        private static Exception FinTransferLandSkipCutscene(Exception __exception, bool __state)
        {
            if (MP.IsInMultiplayer && fSkipLandingCutscene != null)
                fSkipLandingCutscene.SetValue(null, __state);
            return __exception;
        }

        private static bool PreDesignateLandTransferShip(object __instance, IntVec3 c)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var rotBlock = fDesigLandRotBlock?.GetValue(__instance) as string;
            if (rotBlock != null)
            {
                Messages.Message(rotBlock, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            var ship = fDesigLandShip.GetValue(__instance) as WorldObject;
            var map = fDesigLandMap.GetValue(__instance) as Map;
            if (ship == null || map == null) return true;
            var cells = fDesigLandCells?.GetValue(__instance);
            var offset = (IntVec3)mDesigLandOffsetFor.Invoke(__instance, new object[] { c });
            bool moved = false;
            if (cells != null && mTransferCanLandAt != null && mTransferTryFindOffset != null)
            {
                var rep = (AcceptanceReport)mTransferCanLandAt.Invoke(null, new object[] { map, cells, offset, null, null });
                if (!rep.Accepted)
                {
                    var tryArgs = new object[] { map, cells, offset, default(IntVec3) };
                    if (!(bool)mTransferTryFindOffset.Invoke(null, tryArgs))
                    {
                        string key = mTransferTextKey?.Invoke(null, new object[] { "FFF.Transfer.Land.NoRoom", map }) as string ?? "FFF.Transfer.Land.NoRoom";
                        Messages.Message(key.Translate(map.Parent?.Label ?? string.Empty), MessageTypeDefOf.RejectInput, historical: false);
                        return false;
                    }
                    offset = (IntVec3)tryArgs[3];
                    moved = true;
                }
            }
            int turns = fDesigLandTurns != null ? (int)fDesigLandTurns.GetValue(__instance) : 0;
            Find.DesignatorManager?.Deselect();
            SyncDesignateLandTransferShip(ship, map, offset, moved, turns);
            return false;
        }

        private static void SyncDesignateLandTransferShip(WorldObject ship, Map map, IntVec3 offset, bool moved, int turns)
        {
            if (ship == null || ship.Destroyed || map == null || !Find.Maps.Contains(map)) return;
            mTransferLand?.Invoke(null, new object[] { ship, map, offset, moved, turns });
        }

        private static bool PreTransferShipCancelLanding(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncTransferShipCancelLanding(__instance);
            return false;
        }

        private static void SyncTransferShipCancelLanding(WorldObject ship)
        {
            if (ship != null && !ship.Destroyed)
                fTransferLandingTarget?.SetValue(ship, PlanetTile.Invalid);
        }

        private static bool PreTransferShipAbandon(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncTransferShipAbandon(__instance);
            return false;
        }

        private static void SyncTransferShipAbandon(WorldObject ship)
        {
            var map = (ship as MapParent)?.Map;
            if (map != null && Find.Maps.Contains(map))
                GravshipUtility.AbandonMap(map);
        }

        private static bool PreTransferShipDebugNextPhase(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncTransferShipDebugNextPhase(__instance);
            return false;
        }

        private static void SyncTransferShipDebugNextPhase(WorldObject ship)
        {
            if (ship != null && !ship.Destroyed)
                mTransferDebugNextPhase?.Invoke(ship, null);
        }

        private static bool PreTransferShipImpact(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncTransferShipImpact(__instance);
            return false;
        }

        private static void SyncTransferShipImpact(WorldObject ship)
        {
            if (ship != null && !ship.Destroyed)
                mTransferImpact?.Invoke(ship, null);
        }

        private static bool PreTransferShipArrive(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncTransferShipArrive(__instance);
            return false;
        }

        private static void SyncTransferShipArrive(WorldObject ship)
        {
            if (ship != null && !ship.Destroyed)
                mTransferArrive?.Invoke(ship, null);
        }

        // --- EWControl & WarRoom ---
        private static MapComponent FindEwControl(Map map)
        {
            if (map == null || tEwControl == null) return null;
            return map.GetComponent(tEwControl);
        }

        private static bool PreEwSilence(MapComponent __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            SyncEwSilence(__instance.map);
            return false;
        }

        private static void SyncEwSilence(Map map)
        {
            var c = FindEwControl(map);
            if (c != null) mEwSilence?.Invoke(c, null);
        }

        private static bool PreEwRestore(MapComponent __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            SyncEwRestore(__instance.map);
            return false;
        }

        private static void SyncEwRestore(Map map)
        {
            var c = FindEwControl(map);
            if (c != null) mEwRestore?.Invoke(c, null);
        }

        private static bool PreEwSetPower(MapComponent __instance, object __0, bool __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __0 == null) return true;
            SyncEwSetPower(__instance.map, Convert.ToInt32(__0), __1);
            return false;
        }

        private static void SyncEwSetPower(Map map, int groupInt, bool on)
        {
            var c = FindEwControl(map);
            if (c != null && tEwDeviceGroup != null)
                mEwSetPower?.Invoke(c, new[] { Enum.ToObject(tEwDeviceGroup, groupInt), (object)on });
        }

        private static bool PreEwSetThrottle(MapComponent __instance, object __0, int __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __0 == null) return true;
            SyncEwSetThrottle(__instance.map, Convert.ToInt32(__0), __1);
            return false;
        }

        private static void SyncEwSetThrottle(Map map, int groupInt, int step)
        {
            var c = FindEwControl(map);
            if (c != null && tEwDeviceGroup != null)
                mEwSetThrottle?.Invoke(c, new[] { Enum.ToObject(tEwDeviceGroup, groupInt), (object)step });
        }

        private struct RoeSnapshot
        {
            public bool Active;
            public MapComponent Control;
            public bool AutoEngage;
            public int Policy;
            public int Priority;
            public bool Neutral;
            public int Cap;
            public List<Def> HoldFire;
        }

        private static void PreDrawRoe(object __3, out RoeSnapshot __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || !(__3 is MapComponent ctrl) || ctrl.map == null) return;
            var hf = new List<Def>();
            if (fEwHoldFireClasses.GetValue(ctrl) is IList list)
            {
                for (int i = 0; i < list.Count; i++)
                    if (list[i] is Def d) hf.Add(d);
            }
            __state = new RoeSnapshot
            {
                Active = true,
                Control = ctrl,
                AutoEngage = (bool)fEwAutoEngage.GetValue(ctrl),
                Policy = Convert.ToInt32(fEwEngagePolicy.GetValue(ctrl)),
                Priority = Convert.ToInt32(fEwPriority.GetValue(ctrl)),
                Neutral = (bool)fEwEngageNeutral.GetValue(ctrl),
                Cap = (int)fEwChannelCap.GetValue(ctrl),
                HoldFire = hf,
            };
        }

        private static Exception FinDrawRoe(Exception __exception, RoeSnapshot __state)
        {
            if (!__state.Active || __state.Control == null) return __exception;
            var ctrl = __state.Control;
            bool autoEngage = (bool)fEwAutoEngage.GetValue(ctrl);
            int policy = Convert.ToInt32(fEwEngagePolicy.GetValue(ctrl));
            int prio = Convert.ToInt32(fEwPriority.GetValue(ctrl));
            bool neutral = (bool)fEwEngageNeutral.GetValue(ctrl);
            int cap = (int)fEwChannelCap.GetValue(ctrl);
            var curHf = new List<Def>();
            if (fEwHoldFireClasses.GetValue(ctrl) is IList list)
            {
                for (int i = 0; i < list.Count; i++)
                    if (list[i] is Def d) curHf.Add(d);
            }

            bool changed = autoEngage != __state.AutoEngage || policy != __state.Policy || prio != __state.Priority
                || neutral != __state.Neutral || cap != __state.Cap || curHf.Count != __state.HoldFire.Count;
            if (!changed)
            {
                for (int i = 0; i < curHf.Count; i++)
                    if (curHf[i] != __state.HoldFire[i]) { changed = true; break; }
            }

            if (changed)
            {
                // Restore local before dispatching sync
                ApplyRoe(ctrl, __state.AutoEngage, __state.Policy, __state.Priority, __state.Neutral, __state.Cap, __state.HoldFire);
                SyncEwRoe(ctrl.map, autoEngage, policy, prio, neutral, cap, curHf);
            }
            return __exception;
        }

        private static void ApplyRoe(MapComponent ctrl, bool autoEngage, int policy, int prio, bool neutral, int cap, List<Def> holdFire)
        {
            fEwAutoEngage.SetValue(ctrl, autoEngage);
            if (tEngagePolicy != null) fEwEngagePolicy.SetValue(ctrl, Enum.ToObject(tEngagePolicy, policy));
            if (tEngagePriority != null) fEwPriority.SetValue(ctrl, Enum.ToObject(tEngagePriority, prio));
            fEwEngageNeutral.SetValue(ctrl, neutral);
            fEwChannelCap.SetValue(ctrl, cap);
            if (fEwHoldFireClasses.GetValue(ctrl) is IList list)
            {
                list.Clear();
                if (holdFire != null && tHoldFireClassDef != null)
                {
                    for (int i = 0; i < holdFire.Count; i++)
                        if (holdFire[i] != null && tHoldFireClassDef.IsInstanceOfType(holdFire[i]))
                            list.Add(holdFire[i]);
                }
            }
        }

        private static void SyncEwRoe(Map map, bool autoEngage, int policy, int prio, bool neutral, int cap, List<Def> holdFire)
        {
            var ctrl = FindEwControl(map);
            if (ctrl != null)
                ApplyRoe(ctrl, autoEngage, policy, prio, neutral, cap, holdFire);
        }

        // --- Missile launcher world targeting ---
        private static bool PreMissileLauncherTryLaunchRound(ThingComp __instance, GlobalTargetInfo target, Thing round, bool salvoContinuation, ref string failReason, ref object __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            Find.WorldTargeter?.StopTargeting();
            SyncMissileLauncherTryLaunchRound(__instance.parent, target.Tile, target.Map, target.Cell, target.Thing, target.WorldObject, round != null ? round.thingIDNumber : -1, salvoContinuation);
            failReason = null;
            __result = null;
            return false;
        }

        private static void SyncMissileLauncherTryLaunchRound(ThingWithComps launcher, PlanetTile tile, Map map, IntVec3 cell, Thing targetThing, WorldObject targetWo, int roundThingId, bool salvoContinuation)
        {
            var comp = Wave3aUtil.FindCompOfType(launcher, tMissileLauncherWorld);
            if (comp == null || mTryLaunchRound == null) return;
            GlobalTargetInfo target;
            if (targetThing != null) target = new GlobalTargetInfo(targetThing);
            else if (targetWo != null) target = new GlobalTargetInfo(targetWo);
            else if (map != null && cell.IsValid) target = new GlobalTargetInfo(cell, map);
            else target = new GlobalTargetInfo(tile);

            Thing round = null;
            if (roundThingId >= 0)
            {
                var holder = launcher as IThingHolder;
                var held = holder?.GetDirectlyHeldThings();
                if (held != null)
                {
                    for (int i = 0; i < held.Count; i++)
                        if (held[i]?.thingIDNumber == roundThingId) { round = held[i]; break; }
                }
                if (round == null)
                {
                    var pStrikeRounds = AccessTools.Property(tMissileLauncherWorld, "StrikeRounds");
                    if (pStrikeRounds?.GetValue(comp) is IEnumerable rounds)
                    {
                        foreach (var r in rounds)
                            if (r is Thing t && t.thingIDNumber == roundThingId) { round = t; break; }
                    }
                }
            }
            var args = new object[] { target, round, salvoContinuation, null };
            mTryLaunchRound.Invoke(comp, args);
            string fail = args[3] as string;
            if (!fail.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(fail, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static Faction LauncherFactionOrPlayer(ThingComp comp)
            => comp?.parent?.Faction ?? Faction.OfPlayer;

        private static IEnumerable<CodeInstruction> TranspileLauncherCoreFaction(IEnumerable<CodeInstruction> instructions)
        {
            var mOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var mHelper = AccessTools.Method(typeof(FieldV2Wave3aFortified), nameof(LauncherFactionOrPlayer));
            foreach (var ci in instructions)
            {
                if (mOfPlayer != null && ci.Calls(mOfPlayer))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci);
                    yield return new CodeInstruction(OpCodes.Call, mHelper);
                    continue;
                }
                yield return ci;
            }
        }

        // --- StrikeConsole & Dialog_StrikePlan ---
        private static bool PreStrikeCommit(ThingComp __instance, object draft, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || !(draft is IExposable exp)) return true;
            SyncStrikeCommit(__instance.parent, new Wave3aExposableBox(exp));
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncStrikeCommit(ThingWithComps consoleParent, Wave3aExposableBox draftBox)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tStrikeConsole);
            if (comp == null || draftBox?.item == null || mStrikeCommit == null) return;
            var args = new object[] { draftBox.item, null };
            bool ok = (bool)mStrikeCommit.Invoke(comp, args);
            if (!ok && args[1] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreStrikeApplyAdjustment(ThingComp __instance, object waves, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || !(waves is IList list)) return true;
            var box = new Wave3aExposableListBox();
            for (int i = 0; i < list.Count; i++)
                if (list[i] is IExposable e) box.items.Add(e);
            SyncStrikeApplyAdjustment(__instance.parent, box);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncStrikeApplyAdjustment(ThingWithComps consoleParent, Wave3aExposableListBox box)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tStrikeConsole);
            if (comp == null || box == null || tStrikeWave == null || mStrikeApplyAdj == null) return;
            var typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tStrikeWave));
            for (int i = 0; i < box.items.Count; i++)
                if (box.items[i] != null && tStrikeWave.IsInstanceOfType(box.items[i]))
                    typedList.Add(box.items[i]);
            var args = new object[] { typedList, null };
            bool ok = (bool)mStrikeApplyAdj.Invoke(comp, args);
            if (!ok && args[1] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreStrikeTryFire(ThingComp __instance, int index, bool partial)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncStrikeTryFire(__instance.parent, index, partial);
            return false;
        }

        private static void SyncStrikeTryFire(ThingWithComps consoleParent, int index, bool partial)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tStrikeConsole);
            if (comp != null) mStrikeTryFire?.Invoke(comp, new object[] { index, partial });
        }

        private static bool PreStrikeCancel(ThingComp __instance, string messageKey)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncStrikeCancel(__instance.parent, messageKey);
            return false;
        }

        private static void SyncStrikeCancel(ThingWithComps consoleParent, string messageKey)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tStrikeConsole);
            if (comp != null) mStrikeCancel?.Invoke(comp, new object[] { messageKey });
        }

        private static bool PreStrikeFinishComputation(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncStrikeFinishComputation(__instance.parent);
            return false;
        }

        private static void SyncStrikeFinishComputation(ThingWithComps consoleParent)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tStrikeConsole);
            if (comp != null) mStrikeFinishComp?.Invoke(comp, null);
        }

        private static bool PreStrikeOrderSortie(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var sortie = AccessTools.Field(__instance.GetType(), "sortie")?.GetValue(__instance);
            if (sortie == null || Find.Maps == null) return true;
            for (int m = 0; m < Find.Maps.Count; m++)
            {
                var buildings = Find.Maps[m]?.listerBuildings?.allBuildingsColonist;
                if (buildings == null) continue;
                for (int b = 0; b < buildings.Count; b++)
                {
                    var comp = Wave3aUtil.FindCompOfType(buildings[b], tStrikeConsole);
                    if (comp == null) continue;
                    var mission = fStrikeMission.GetValue(comp);
                    var sorties = mission == null ? null : fMissionSorties.GetValue(mission) as IList;
                    if (sorties == null) continue;
                    int idx = sorties.IndexOf(sortie);
                    if (idx >= 0)
                    {
                        SyncStrikeOrderSortie(buildings[b], idx);
                        return false;
                    }
                }
            }
            return true;
        }

        private static void SyncStrikeOrderSortie(ThingWithComps consoleParent, int sortieIndex)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tStrikeConsole);
            var mission = comp == null ? null : fStrikeMission?.GetValue(comp);
            var sorties = mission == null ? null : fMissionSorties?.GetValue(mission) as IList;
            if (sorties == null || sortieIndex < 0 || sortieIndex >= sorties.Count) return;
            var sortie = sorties[sortieIndex];
            if (sortie != null) fSortieLaunchOrdered?.SetValue(sortie, true);
        }

        private struct WaveAutoFireState
        {
            public bool Active;
            public ThingWithComps ConsoleParent;
            public object Wave;
            public int Index;
            public bool Before;
        }

        private static void PreStrikeDrawExecWave(object __instance, int index, out WaveAutoFireState __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null) return;
            var console = fDlgStrikeConsole.GetValue(__instance) as ThingComp;
            var mission = fDlgStrikeMission.GetValue(__instance);
            var waves = mission == null ? null : fMissionWaves.GetValue(mission) as IList;
            if (console?.parent == null || waves == null || index < 0 || index >= waves.Count) return;
            var wave = waves[index];
            if (wave == null) return;
            __state = new WaveAutoFireState
            {
                Active = true,
                ConsoleParent = console.parent,
                Wave = wave,
                Index = index,
                Before = (bool)fWaveAutoFire.GetValue(wave),
            };
        }

        private static Exception FinStrikeDrawExecWave(Exception __exception, WaveAutoFireState __state)
        {
            if (!__state.Active || __state.Wave == null) return __exception;
            bool after = (bool)fWaveAutoFire.GetValue(__state.Wave);
            if (after != __state.Before)
            {
                fWaveAutoFire.SetValue(__state.Wave, __state.Before);
                SyncStrikeSetWaveAutoFire(__state.ConsoleParent, __state.Index, after);
            }
            return __exception;
        }

        private static void SyncStrikeSetWaveAutoFire(ThingWithComps consoleParent, int waveIndex, bool autoFire)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tStrikeConsole);
            var mission = comp == null ? null : fStrikeMission?.GetValue(comp);
            var waves = mission == null ? null : fMissionWaves?.GetValue(mission) as IList;
            if (waves == null || waveIndex < 0 || waveIndex >= waves.Count || waves[waveIndex] == null) return;
            fWaveAutoFire?.SetValue(waves[waveIndex], autoFire);
        }

        // --- MissileAssemblyBench & ITab_MissileInventory ---
        private static bool PreBenchSetDraft(ThingComp __instance, object cfg, string name, bool locked, string rule)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncBenchSetDraft(__instance.parent, new Wave3aExposableBox(cfg as IExposable), name, locked, rule);
            return false;
        }

        private static void SyncBenchSetDraft(ThingWithComps bench, Wave3aExposableBox cfgBox, string name, bool locked, string rule)
        {
            var comp = Wave3aUtil.FindCompOfType(bench, tAssemblyBench);
            if (comp != null) mBenchSetDraft?.Invoke(comp, new object[] { cfgBox?.item, name, locked, rule });
        }

        private static bool PreBenchPlaceOrder(ThingComp __instance, object cfg, string name, bool locked, string rule, int count, object mode)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || mode == null) return true;
            SyncBenchPlaceOrder(__instance.parent, new Wave3aExposableBox(cfg as IExposable), name, locked, rule, count, Convert.ToInt32(mode));
            return false;
        }

        private static void SyncBenchPlaceOrder(ThingWithComps bench, Wave3aExposableBox cfgBox, string name, bool locked, string rule, int count, int modeInt)
        {
            var comp = Wave3aUtil.FindCompOfType(bench, tAssemblyBench);
            if (comp != null && tBenchOutputMode != null)
                mBenchPlaceOrder?.Invoke(comp, new object[] { cfgBox?.item, name, locked, rule, count, Enum.ToObject(tBenchOutputMode, modeInt) });
        }

        private static bool PreBenchSetRemaining(ThingComp __instance, int count)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncBenchSetRemaining(__instance.parent, count);
            return false;
        }

        private static void SyncBenchSetRemaining(ThingWithComps bench, int count)
        {
            var comp = Wave3aUtil.FindCompOfType(bench, tAssemblyBench);
            if (comp != null) mBenchSetRemaining?.Invoke(comp, new object[] { count });
        }

        private static bool PreBenchSetOutputMode(ThingComp __instance, object mode)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || mode == null) return true;
            SyncBenchSetOutputMode(__instance.parent, Convert.ToInt32(mode));
            return false;
        }

        private static void SyncBenchSetOutputMode(ThingWithComps bench, int modeInt)
        {
            var comp = Wave3aUtil.FindCompOfType(bench, tAssemblyBench);
            if (comp != null && tBenchOutputMode != null)
                mBenchSetOutputMode?.Invoke(comp, new[] { Enum.ToObject(tBenchOutputMode, modeInt) });
        }

        private static bool PreBenchCancelOrder(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncBenchCancelOrder(__instance.parent);
            return false;
        }

        private static void SyncBenchCancelOrder(ThingWithComps bench)
        {
            var comp = Wave3aUtil.FindCompOfType(bench, tAssemblyBench);
            if (comp != null) mBenchCancelOrder?.Invoke(comp, null);
        }

        private static bool PreEjectMissile(object rack, Thing missile, int count)
        {
            if (!Wave3aUtil.InMpUi() || rack == null || missile == null) return true;
            var rackThing = (rack as Thing) ?? (rack as ThingComp)?.parent;
            if (rackThing == null) return true;
            SyncEjectMissile(rackThing, missile.thingIDNumber, count);
            return false;
        }

        private static void SyncEjectMissile(Thing rackThing, int missileId, int count)
        {
            if (rackThing == null || rackThing.Destroyed || mEjectMissile == null) return;
            object rack = null;
            var iRackT = mEjectMissile.GetParameters()[0].ParameterType;
            if (iRackT.IsInstanceOfType(rackThing)) rack = rackThing;
            else if (rackThing is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                    if (iRackT.IsInstanceOfType(twc.AllComps[i])) { rack = twc.AllComps[i]; break; }
            }
            if (rack == null) return;
            Thing missile = null;
            if (rack is IThingHolder holder)
            {
                var held = holder.GetDirectlyHeldThings();
                if (held != null)
                    for (int i = 0; i < held.Count; i++)
                        if (held[i]?.thingIDNumber == missileId) { missile = held[i]; break; }
            }
            if (missile == null && rackThing is IThingHolder thingHolder)
            {
                var held = thingHolder.GetDirectlyHeldThings();
                if (held != null)
                    for (int i = 0; i < held.Count; i++)
                        if (held[i]?.thingIDNumber == missileId) { missile = held[i]; break; }
            }
            if (missile != null)
                mEjectMissile.Invoke(null, new object[] { rack, missile, count });
        }

        // --- CompTransferConsole ---
        private static bool PreTcSetPlan(ThingComp __instance, object newPlan)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncTcSetPlan(__instance.parent, new Wave3aExposableBox(newPlan as IExposable));
            return false;
        }

        private static void SyncTcSetPlan(ThingWithComps consoleParent, Wave3aExposableBox planBox)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null) mTcSetPlan?.Invoke(comp, new object[] { planBox?.item });
        }

        private static bool PreTcAbortPlan(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncTcAbortPlan(__instance.parent);
            return false;
        }

        private static void SyncTcAbortPlan(ThingWithComps consoleParent)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null) mTcAbortPlan?.Invoke(comp, null);
        }

        private static bool PreTcBeginLaunch(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncTcBeginLaunch(__instance.parent);
            return false;
        }

        private static void SyncTcBeginLaunch(ThingWithComps consoleParent)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null) mTcBeginLaunch?.Invoke(comp, null);
        }

        private static bool PreTcSetShipName(ThingComp __instance, string name)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncTcSetShipName(__instance.parent, name);
            return false;
        }

        private static void SyncTcSetShipName(ThingWithComps consoleParent, string name)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null) mTcSetShipName?.Invoke(comp, new object[] { name });
        }

        private static bool PreTcDebugFillFuel(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncTcDebugFillFuel(__instance.parent);
            return false;
        }

        private static void SyncTcDebugFillFuel(ThingWithComps consoleParent)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null) mTcDebugFillFuel?.Invoke(comp, null);
        }

        private static bool PreTcBeginCountdown(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncTcBeginCountdown(__instance.parent);
            return false;
        }

        private static void SyncTcBeginCountdown(ThingWithComps consoleParent)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null) mTcBeginCountdown?.Invoke(comp, null);
        }

        private static bool PreTcSkipCountdown(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncTcSkipCountdown(__instance.parent);
            return false;
        }

        private static void SyncTcSkipCountdown(ThingWithComps consoleParent)
        {
            var comp = Wave3aUtil.FindCompOfType(consoleParent, tTransferConsole);
            if (comp != null && Find.TickManager != null)
                fTcCountdownEndTick?.SetValue(comp, Find.TickManager.TicksGame);
        }

        // --- Piles ---
        private static bool PrePileOrderLink(ThingComp a, ThingComp b, ref object __result)
        {
            if (!Wave3aUtil.InMpUi() || a?.parent == null || b?.parent == null) return true;
            SyncPileOrderLink(a.parent, b.parent);
            __result = null;
            return false;
        }

        private static void SyncPileOrderLink(ThingWithComps aParent, ThingWithComps bParent)
        {
            var ca = Wave3aUtil.FindCompOfType(aParent, tStructuralPile);
            var cb = Wave3aUtil.FindCompOfType(bParent, tStructuralPile);
            if (ca != null && cb != null) mPileOrderLink?.Invoke(null, new object[] { ca, cb });
        }

        private static bool PrePileOrderDismantle(ThingComp a, ThingComp b, ref object __result)
        {
            if (!Wave3aUtil.InMpUi() || a?.parent == null || b?.parent == null) return true;
            SyncPileOrderDismantle(a.parent, b.parent);
            __result = null;
            return false;
        }

        private static void SyncPileOrderDismantle(ThingWithComps aParent, ThingWithComps bParent)
        {
            var ca = Wave3aUtil.FindCompOfType(aParent, tStructuralPile);
            var cb = Wave3aUtil.FindCompOfType(bParent, tStructuralPile);
            if (ca != null && cb != null) mPileOrderDismantle?.Invoke(null, new object[] { ca, cb });
        }

        private static bool PrePileCancelOrder(ThingComp __instance, object order)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || order == null) return true;
            var orders = fPileOrders.GetValue(__instance) as IList;
            int idx = orders == null ? -1 : orders.IndexOf(order);
            if (idx < 0) return true;
            SyncPileCancelOrder(__instance.parent, idx);
            return false;
        }

        private static void SyncPileCancelOrder(ThingWithComps pileParent, int orderIndex)
        {
            var comp = Wave3aUtil.FindCompOfType(pileParent, tStructuralPile);
            var orders = comp == null ? null : fPileOrders?.GetValue(comp) as IList;
            if (orders == null || orderIndex < 0 || orderIndex >= orders.Count) return;
            mPileCancelOrder?.Invoke(comp, new[] { orders[orderIndex] });
        }

        private static bool PrePileDevCompleteOrder(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pile = fPileDisp48This.GetValue(__instance) as ThingComp;
            if (pile?.parent == null) return true;
            SyncPileDevCompleteOrder(pile.parent);
            return false;
        }

        private static void SyncPileDevCompleteOrder(ThingWithComps pileParent)
        {
            var comp = Wave3aUtil.FindCompOfType(pileParent, tStructuralPile);
            var cur = comp == null ? null : pPileCurrentOrder?.GetValue(comp);
            if (cur != null) mPileCompleteOrder?.Invoke(comp, new object[] { cur, null });
        }

        // --- ArtilleryStrike ---
        private static bool PreArtStartSustained(ThingComp __instance, PlanetTile tile)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncArtStartSustained(__instance.parent, tile);
            return false;
        }

        private static void SyncArtStartSustained(ThingWithComps parent, PlanetTile tile)
        {
            var comp = Wave3aUtil.FindCompOfType(parent, tArtilleryStrike);
            if (comp != null) mArtStartSustained?.Invoke(comp, new object[] { tile });
        }

        private static bool PreArtStopSustained(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncArtStopSustained(__instance.parent);
            return false;
        }

        private static void SyncArtStopSustained(ThingWithComps parent)
        {
            var comp = Wave3aUtil.FindCompOfType(parent, tArtilleryStrike);
            if (comp != null) mArtStopSustained?.Invoke(comp, null);
        }

        private static bool PreArtSetFireForEffect(ThingComp __instance, bool value)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncArtSetFireForEffect(__instance.parent, value);
            return false;
        }

        private static void SyncArtSetFireForEffect(ThingWithComps parent, bool value)
        {
            var comp = Wave3aUtil.FindCompOfType(parent, tArtilleryStrike);
            if (comp != null) mArtSetFireForEffect?.Invoke(comp, new object[] { value });
        }

        // --- Aerocraft & WorldFlight ---
        private static bool PreAerocraftSortieLaunch(object mount, Thing airframe, PlanetTile target, ref string reason, ref object __result)
        {
            if (!Wave3aUtil.InMpUi() || mount == null || airframe == null) return true;
            var mountThing = (pIMountParent?.GetValue(mount) as Thing) ?? (mount as Thing) ?? (mount as ThingComp)?.parent;
            if (mountThing == null) return true;
            Find.WorldTargeter?.StopTargeting();
            SyncAerocraftSortieLaunch(mountThing, airframe.thingIDNumber, target);
            reason = null;
            __result = null;
            return false;
        }

        private static void SyncAerocraftSortieLaunch(Thing mountThing, int airframeId, PlanetTile target)
        {
            if (mountThing == null || mountThing.Destroyed || mAerocraftSortieLaunch == null) return;
            object mount = null;
            var iMountT = tIAerocraftLaunchMount ?? mAerocraftSortieLaunch.GetParameters()[0].ParameterType;
            if (iMountT.IsInstanceOfType(mountThing)) mount = mountThing;
            else if (mountThing is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                    if (iMountT.IsInstanceOfType(twc.AllComps[i])) { mount = twc.AllComps[i]; break; }
            }

            Thing airframe = null;
            if (mount != null)
            {
                var held = (pIMountHeld ?? AccessTools.Property(mount.GetType(), "HeldContainer"))?.GetValue(mount) as ThingOwner;
                if (held != null)
                {
                    for (int i = 0; i < held.Count; i++)
                        if (held[i]?.thingIDNumber == airframeId) { airframe = held[i]; break; }
                }
            }
            if (airframe == null && mountThing.Map != null)
            {
                var all = mountThing.Map.listerThings?.AllThings;
                if (all != null)
                    for (int i = 0; i < all.Count; i++)
                        if (all[i]?.thingIDNumber == airframeId) { airframe = all[i]; break; }
            }
            if (airframe == null) return;

            if (mount == null && tAerocraftVtolMount != null && mountThing is Building spot && tBuildingAerocraft != null && tBuildingAerocraft.IsInstanceOfType(airframe))
                mount = Activator.CreateInstance(tAerocraftVtolMount, new object[] { spot, airframe });
            if (mount == null) return;

            var args = new object[] { mount, airframe, target, null };
            mAerocraftSortieLaunch.Invoke(null, args);
            if (args[3] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreLauncherSetArming(Thing __instance, bool enabled, string groupKey, string groupLabel)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncLauncherSetArming(__instance, enabled, groupKey, groupLabel);
            return false;
        }

        private static void SyncLauncherSetArming(Thing launcher, bool enabled, string groupKey, string groupLabel)
        {
            if (launcher != null && !launcher.Destroyed)
                mLauncherSetArming?.Invoke(launcher, new object[] { enabled, groupKey, groupLabel });
        }

        private static bool PreLauncherDropAll(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var launcher = AccessTools.Field(__instance.GetType(), "<>4__this")?.GetValue(__instance) as Thing;
            if (launcher == null) return true;
            SyncLauncherDropAll(launcher);
            return false;
        }

        private static void SyncLauncherDropAll(Thing launcher)
        {
            if (launcher == null || launcher.Destroyed || !launcher.Spawned) return;
            mLauncherSetArming?.Invoke(launcher, new object[] { false, "", "" });
            var ac = AccessTools.Property(tAerocraftLauncher, "AirframeComp")?.GetValue(launcher);
            if (ac != null && mHardpointsDropAll != null)
                mHardpointsDropAll.Invoke(null, new object[] { ac, launcher.InteractionCell, launcher.Map });
        }

        private static bool PreRunwayToggleNoRoof(Thing __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncRunwayToggleNoRoof(__instance);
            return false;
        }

        private static void SyncRunwayToggleNoRoof(Thing runway)
        {
            if (runway == null || runway.Destroyed) return;
            bool next = !(bool)fRunwayNoRoof.GetValue(runway);
            fRunwayNoRoof.SetValue(runway, next);
            mRunwayApplyNoRoof?.Invoke(runway, new object[] { next });
        }

        private static Thing FindAeroStore(WorldObject aero, int storeThingId)
        {
            if (aero == null || storeThingId < 0) return null;
            var held = mAeroGetHeld?.Invoke(aero, null) as ThingOwner;
            if (held != null)
            {
                for (int i = 0; i < held.Count; i++)
                {
                    if (held[i]?.thingIDNumber == storeThingId) return held[i];
                    if (held[i] is ThingWithComps twc && twc.AllComps != null)
                    {
                        for (int c = 0; c < twc.AllComps.Count; c++)
                        {
                            if (twc.AllComps[c] is IThingHolder sub)
                            {
                                var subHeld = sub.GetDirectlyHeldThings();
                                if (subHeld != null)
                                    for (int j = 0; j < subHeld.Count; j++)
                                        if (subHeld[j]?.thingIDNumber == storeThingId) return subHeld[j];
                            }
                        }
                    }
                }
            }
            return null;
        }

        private static bool PreAeroAttackSite(WorldObject __instance, PlanetTile tile, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            Find.WorldTargeter?.StopTargeting();
            SyncAeroAttackSite(__instance, tile);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAeroAttackSite(WorldObject aero, PlanetTile tile)
        {
            if (aero == null || aero.Destroyed || mAeroAttackSite == null) return;
            var args = new object[] { tile, null };
            mAeroAttackSite.Invoke(aero, args);
            if (args[1] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAeroFireIntoSite(WorldObject __instance, Thing store, IntVec3 aim, ref string reason, ref Thing __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || store == null) return true;
            SyncAeroFireIntoSite(__instance, store.thingIDNumber, aim);
            reason = null;
            __result = null;
            return false;
        }

        private static void SyncAeroFireIntoSite(WorldObject aero, int storeThingId, IntVec3 aim)
        {
            if (aero == null || aero.Destroyed || mAeroFireIntoSite == null) return;
            var store = FindAeroStore(aero, storeThingId);
            if (store == null) return;
            var args = new object[] { store, aim, null };
            mAeroFireIntoSite.Invoke(aero, args);
            if (args[2] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAeroOrderStrafe(WorldObject __instance, LocalTargetInfo target, ref string reason, Def podDef, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncAeroOrderStrafe(__instance, target, podDef);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAeroOrderStrafe(WorldObject aero, LocalTargetInfo target, Def podDef)
        {
            if (aero == null || aero.Destroyed || mAeroOrderStrafe == null) return;
            var args = new object[] { target, null, podDef };
            mAeroOrderStrafe.Invoke(aero, args);
            if (args[1] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAeroLeaveSite(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncAeroLeaveSite(__instance);
            return false;
        }

        private static void SyncAeroLeaveSite(WorldObject aero)
        {
            if (aero != null && !aero.Destroyed) mAeroLeaveSite?.Invoke(aero, null);
        }

        private static bool PreAeroRetarget(WorldObject __instance, PlanetTile target, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            Find.WorldTargeter?.StopTargeting();
            SyncAeroRetarget(__instance, target);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAeroRetarget(WorldObject aero, PlanetTile target)
        {
            if (aero == null || aero.Destroyed || mAeroRetarget == null) return;
            var args = new object[] { target, null };
            mAeroRetarget.Invoke(aero, args);
            if (args[1] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAeroReturnHome(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncAeroReturnHome(__instance);
            return false;
        }

        private static void SyncAeroReturnHome(WorldObject aero)
        {
            if (aero != null && !aero.Destroyed) mAeroReturnHome?.Invoke(aero, null);
        }

        private static bool PreAeroLoiterHere(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncAeroLoiterHere(__instance);
            return false;
        }

        private static void SyncAeroLoiterHere(WorldObject aero)
        {
            if (aero != null && !aero.Destroyed) mAeroLoiterHere?.Invoke(aero, null);
        }

        private static bool PreAeroFireStore(WorldObject __instance, Thing store, GlobalTargetInfo target, ref string reason, bool ownReport, ref object __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || store == null) return true;
            Find.WorldTargeter?.StopTargeting();
            SyncAeroFireStore(__instance, store.thingIDNumber, target.Tile, target.Map, target.Cell, target.Thing, target.WorldObject, ownReport);
            reason = null;
            __result = null;
            return false;
        }

        private static void SyncAeroFireStore(WorldObject aero, int storeThingId, PlanetTile tile, Map map, IntVec3 cell, Thing targetThing, WorldObject targetWo, bool ownReport)
        {
            if (aero == null || aero.Destroyed || mAeroFireStore == null) return;
            var store = FindAeroStore(aero, storeThingId);
            if (store == null) return;
            GlobalTargetInfo target;
            if (targetThing != null) target = new GlobalTargetInfo(targetThing);
            else if (targetWo != null) target = new GlobalTargetInfo(targetWo);
            else if (map != null && cell.IsValid) target = new GlobalTargetInfo(cell, map);
            else target = new GlobalTargetInfo(tile);
            var args = new object[] { store, target, null, ownReport };
            mAeroFireStore.Invoke(aero, args);
            if (args[2] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAeroFireAirToAir(WorldObject __instance, Thing store, object track, ref string reason, ref object __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || store == null || track == null) return true;
            var trackWo = (pIAirTrackSelf?.GetValue(track) as WorldObject) ?? (AccessTools.Property(track.GetType(), "Self")?.GetValue(track) as WorldObject) ?? (track as WorldObject);
            if (trackWo == null) return true;
            Find.WorldTargeter?.StopTargeting();
            SyncAeroFireAirToAir(__instance, store.thingIDNumber, trackWo);
            reason = null;
            __result = null;
            return false;
        }

        private static void SyncAeroFireAirToAir(WorldObject aero, int storeThingId, WorldObject trackWo)
        {
            if (aero == null || aero.Destroyed || trackWo == null || trackWo.Destroyed || mAeroFireAirToAir == null) return;
            var store = FindAeroStore(aero, storeThingId);
            if (store == null) return;

            object resolvedTrack = null;
            var adn = pAdnCurrent?.GetValue(null);
            if (adn != null && pAdnTracks != null && pIAirTrackSelf != null && pAdnTracks.GetValue(adn) is IEnumerable tracks)
            {
                foreach (var t in tracks)
                {
                    if (t != null && ReferenceEquals(pIAirTrackSelf.GetValue(t), trackWo))
                    {
                        resolvedTrack = t;
                        break;
                    }
                }
            }
            if (resolvedTrack == null && tIAirDefenseTrack != null && tIAirDefenseTrack.IsInstanceOfType(trackWo))
                resolvedTrack = trackWo;
            if (resolvedTrack == null) return;

            var args = new object[] { store, resolvedTrack, null };
            mAeroFireAirToAir.Invoke(aero, args);
            if (args[2] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAeroToggleFreeAttack(WorldObject __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncAeroToggleFreeAttack(__instance);
            return false;
        }

        private static void SyncAeroToggleFreeAttack(WorldObject aero)
        {
            if (aero == null || aero.Destroyed) return;
            bool next = !(bool)fAeroFreeAttack.GetValue(aero);
            fAeroFreeAttack.SetValue(aero, next);
            if (next && Find.TickManager != null)
                fAeroNextFreeAttackTick?.SetValue(aero, Find.TickManager.TicksGame);
        }

        private static bool PreWorldFlightGroupLaunch(object __instance, PlanetTile destinationTile, TransportersArrivalAction arrivalAction)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fWfgMembers == null) return true;
            var members = fWfgMembers.GetValue(__instance) as IList;
            if (members == null || members.Count == 0) return true;

            WorldObject caravanOrNull = null;
            var holderIds = new List<int>(members.Count);
            var compParentIds = new List<int>(members.Count);
            for (int i = 0; i < members.Count; i++)
            {
                if (!(members[i] is ThingComp comp) || comp.parent == null) continue;
                var holder = pWorldFlightHolder?.GetValue(comp) as Pawn;
                if (holder == null) continue;
                if (caravanOrNull == null && !holder.Spawned)
                    caravanOrNull = holder.GetCaravan();
                holderIds.Add(holder.thingIDNumber);
                compParentIds.Add(comp.parent.thingIDNumber);
            }
            if (holderIds.Count == 0) return true;

            Find.WorldTargeter?.StopTargeting();
            SyncWorldFlightGroupLaunch(caravanOrNull, holderIds, compParentIds, destinationTile, arrivalAction);
            return false;
        }

        private static ThingComp FindWorldFlightCompOnPawn(Pawn holder, int compParentId)
        {
            if (holder == null || tCompWorldFlight == null) return null;
            var worn = holder.apparel?.WornApparel;
            if (worn != null)
            {
                for (int i = 0; i < worn.Count; i++)
                    if (worn[i]?.thingIDNumber == compParentId)
                        return Wave3aUtil.FindCompOfType(worn[i], tCompWorldFlight);
            }
            var eq = holder.equipment?.AllEquipmentListForReading;
            if (eq != null)
            {
                for (int i = 0; i < eq.Count; i++)
                    if (eq[i]?.thingIDNumber == compParentId)
                        return Wave3aUtil.FindCompOfType(eq[i], tCompWorldFlight);
            }
            if (holder.thingIDNumber == compParentId)
                return Wave3aUtil.FindCompOfType(holder, tCompWorldFlight);
            var inv = holder.inventory?.innerContainer;
            if (inv != null)
            {
                for (int i = 0; i < inv.Count; i++)
                    if (inv[i] is ThingWithComps twc && twc.thingIDNumber == compParentId)
                        return Wave3aUtil.FindCompOfType(twc, tCompWorldFlight);
            }
            return null;
        }

        private static void SyncWorldFlightGroupLaunch(WorldObject caravanOrNull, List<int> memberHolderPawnIds, List<int> compParentThingIds, PlanetTile destinationTile, TransportersArrivalAction arrivalAction)
        {
            if (memberHolderPawnIds == null || compParentThingIds == null || memberHolderPawnIds.Count == 0 || memberHolderPawnIds.Count != compParentThingIds.Count)
                return;
            if (tCompWorldFlight == null || tWorldFlightGroup == null || mWfgLaunch == null) return;

            var caravan = caravanOrNull as Caravan;
            var typedMembers = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tCompWorldFlight));
            for (int i = 0; i < memberHolderPawnIds.Count; i++)
            {
                int pid = memberHolderPawnIds[i];
                Pawn holder = null;
                if (caravan != null && !caravan.Destroyed)
                {
                    var cp = caravan.PawnsListForReading;
                    for (int k = 0; k < cp.Count; k++)
                        if (cp[k]?.thingIDNumber == pid) { holder = cp[k]; break; }
                }
                if (holder == null) holder = Wave3aUtil.FindPawnByThingId(pid);
                if (holder == null || holder.Destroyed) continue;

                var comp = FindWorldFlightCompOnPawn(holder, compParentThingIds[i]);
                if (comp != null && !typedMembers.Contains(comp))
                    typedMembers.Add(comp);
            }
            if (typedMembers.Count == 0) return;

            var prevMap = Current.Game?.CurrentMap;
            var group = Activator.CreateInstance(tWorldFlightGroup, new object[] { typedMembers });
            try
            {
                mWfgLaunch.Invoke(group, new object[] { destinationTile, arrivalAction });
            }
            finally
            {
                if (!MP.IsExecutingSyncCommandIssuedBySelf && prevMap != null && Current.Game != null && Find.Maps != null && Find.Maps.Contains(prevMap))
                    Current.Game.CurrentMap = prevMap;
            }
        }

        // --- M5: StrikeMission / StrikeSlot / StrikeSortie Saving ref snapshot/restore ---
        private static void PreStrikeMissionExpose(object __instance, out object __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fMissionTargetParent == null) return;
            __state = fMissionTargetParent.GetValue(__instance);
        }

        private static Exception FinStrikeMissionExpose(Exception __exception, object __instance, object __state)
        {
            if (__state != null && __instance != null && fMissionTargetParent != null)
                fMissionTargetParent.SetValue(__instance, __state);
            return __exception;
        }

        private struct StrikeSlotSaveSnapshot
        {
            public bool Active;
            public object Launcher, Round, Track;
        }

        private static void PreStrikeSlotExpose(object __instance, out StrikeSlotSaveSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null) return;
            __state = new StrikeSlotSaveSnapshot
            {
                Active = true,
                Launcher = fSlotLauncher.GetValue(__instance),
                Round = fSlotRound.GetValue(__instance),
                Track = fSlotTrack.GetValue(__instance),
            };
        }

        private static Exception FinStrikeSlotExpose(Exception __exception, object __instance, StrikeSlotSaveSnapshot __state)
        {
            if (__state.Active && __instance != null)
            {
                fSlotLauncher.SetValue(__instance, __state.Launcher);
                fSlotRound.SetValue(__instance, __state.Round);
                fSlotTrack.SetValue(__instance, __state.Track);
            }
            return __exception;
        }

        private struct StrikeSortieSaveSnapshot
        {
            public bool Active;
            public object Craft, Gate;
        }

        private static void PreStrikeSortieExpose(object __instance, out StrikeSortieSaveSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null) return;
            __state = new StrikeSortieSaveSnapshot
            {
                Active = true,
                Craft = fSortieCraft.GetValue(__instance),
                Gate = fSortieGate.GetValue(__instance),
            };
        }

        private static Exception FinStrikeSortieExpose(Exception __exception, object __instance, StrikeSortieSaveSnapshot __state)
        {
            if (__state.Active && __instance != null)
            {
                fSortieCraft.SetValue(__instance, __state.Craft);
                fSortieGate.SetValue(__instance, __state.Gate);
            }
            return __exception;
        }

        // --- FortifiedCE.CompExplosiveWithCompositeCE + MapComponent_InterceptEffects ---
        private struct CeExplosiveState
        {
            public bool Restoring;
            public int SavedCountdown;
        }

        private static void PreCeExplosivePostSpawn(object __instance, bool respawningAfterLoad, out CeExplosiveState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null) return;
            __state = new CeExplosiveState
            {
                Restoring = true,
                SavedCountdown = (int)fCeCountdownTicksLeft.GetValue(__instance),
            };
            Rand.PushState(unchecked((int)0x517CC1B7));
        }

        private static Exception FinCeExplosivePostSpawn(Exception __exception, object __instance, CeExplosiveState __state)
        {
            if (__state.Restoring)
            {
                Rand.PopState();
                if (__instance != null)
                    fCeCountdownTicksLeft.SetValue(__instance, __state.SavedCountdown);
            }
            return __exception;
        }

        private static bool PreCeExplosiveDevTrigger(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncCeExplosiveDevTrigger(__instance.parent);
            return false;
        }

        private static void SyncCeExplosiveDevTrigger(ThingWithComps parent)
        {
            var t = AccessTools.TypeByName("FortifiedCE.CompExplosiveWithCompositeCE");
            var comp = Wave3aUtil.FindCompOfType(parent, t);
            if (comp != null) fCeCountdownTicksLeft?.SetValue(comp, 1);
        }

        private static void PostMapComponentExposeInterceptEffects(MapComponent __instance)
        {
            if (__instance == null || !tInterceptEffects.IsInstanceOfType(__instance)) return;
            int lastBurst = (int)fIeLastBurstTick.GetValue(__instance);
            int recent = (int)fIeRecentBursts.GetValue(__instance);
            int lastFlash = (int)fIeLastWeatherFlashTick.GetValue(__instance);
            Scribe_Values.Look(ref lastBurst, "mpCompat_lastBurstTick", -10000, forceSave: true);
            Scribe_Values.Look(ref recent, "mpCompat_recentBursts", 0, forceSave: true);
            Scribe_Values.Look(ref lastFlash, "mpCompat_lastWeatherFlashTick", -10000, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fIeLastBurstTick.SetValue(__instance, lastBurst);
                fIeRecentBursts.SetValue(__instance, recent);
                fIeLastWeatherFlashTick.SetValue(__instance, lastFlash);
            }
        }
    }

    // =========================================================================
    // 2. emitbreaker.mim.wh40k.core (MIM40kFactions1.6)
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    public class FieldV2Wave3aMimCore
    {
        private const string Tag = "[MPCompat - Wave3A MIMCore] ";

        // CompVehicleDock UI-read guard + sync
        [ThreadStatic] private static int dockUiDepth;
        private static Type tVehicleDock;
        private static FieldInfo fDockUnit, fDockAutoReturn, fDockOrders;
        private static MethodInfo mDockBindingBrokenBy, mDockTryBind, mDockUnbind, mDockPlaceOrder;

        // CompWalkerTurretGun read-only get_Spares
        private static PropertyInfo pWalkerUsesAutoMag, pWalkerSpareCap;
        private static FieldInfo fWalkerSpareMags, fWalkerTurretOption;

        // HediffComp_AuraLink
        private static FieldInfo fAuraNextReachCheck;

        // Core rewrite UI syncs
        private static FieldInfo fReqCatalogEntries;
        private static MethodInfo mReqRequest;
        private static FieldInfo fChoosePathPawn;
        private static MethodInfo mChoosePathTransition;
        private static Type tIssueOrder;
        private static MethodInfo mIssueOrderTrySelect;
        private static Type tDarkPactPolicy, tHediffCompDarkPact;
        private static PropertyInfo pDarkPactPolicy;
        private static MethodInfo mAdvTryEnroll;
        private static Type tMcDoctrines;
        private static MethodInfo mDoctrinesTrySet;
        private static Type tCompOutputLevels;
        private static MethodInfo mOutputSetLevel;
        private static Type tCompInPlaceUpgrade;
        private static MethodInfo mUpgradeDesignate, mUpgradeCancel;
        private static Type tCompRearingPen;
        private static MethodInfo mRearingSetBreed;
        private static Type tGcUnitPresets, tUnitKit, tKitPiece;
        private static MethodInfo mPresetsOrderKit, mPresetsOrderPaint, mPresetsCancel;
        private static FieldInfo fUnitKitPieces, fUnitPresetLabel, fPresetsOrders;
        private static MethodInfo mFragdrillTransferCargo;
        private static MethodInfo mPocketMapSend;

        // VehiclePawn UI syncs
        private static Type tCompVehicleOccupants, tCompVehicleTowing, tCompVehicleEnergy;
        private static FieldInfo fOccupantsInner, fOccupantsGunnery;
        private static MethodInfo mWorldTransferRelease, mCaravanFuelRefuel, mAircraftCaravanLaunch;
        private static Type tVehicleSeatRole, tVehicleArrivalAction, tVehicleSortieMode;
        private static MethodInfo mBoardingTryUnboard, mBoardingTryOrderBoard;
        private static MethodInfo mGunnerOrderAttack, mGunnerClearForced, mGunnerSetFireAtWill;
        private static PropertyInfo pOccupantsGunners, pGunnerRosterPosts, pGunnerPostPortId;
        private static MethodInfo mTowingUncouple, mArrivalTryOrder, mWorkTripEnd, mMapCargoOrder;
        private static MethodInfo mAircraftTryLaunchToWorld, mAircraftTryHop, mSortieTryStart, mSortieAircraftOf, mRamTryStart;
        private static FieldInfo fDesigSpotBill, fDesigSpotRot;
        private static MethodInfo mBillAssembleSetSpot;
        private static MethodInfo mEnergySetEnergy, mEnergyUpdateDepleted, mEnergyDrain;
        private static PropertyInfo pEnergyCapacity, pEnergyValue;
        private static FieldInfo fSortieOrderFlightMode;

        // CohesionUtility static caches
        private static Type tCohesionUtility;

        public FieldV2Wave3aMimCore(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aMimCore);

            // 1. Stop UI-inspect mutations: CompVehicleDock & CompWalkerTurretGun
            try
            {
                tVehicleDock = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.CompVehicleDock");
                if (tVehicleDock != null)
                {
                    fDockUnit = AccessTools.Field(tVehicleDock, "unit");
                    fDockAutoReturn = AccessTools.Field(tVehicleDock, "autoReturn");
                    fDockOrders = AccessTools.Field(tVehicleDock, "orders");
                    mDockBindingBrokenBy = AccessTools.DeclaredMethod(tVehicleDock, "BindingBrokenBy");
                    mDockTryBind = AccessTools.DeclaredMethod(tVehicleDock, "TryBind");
                    mDockUnbind = AccessTools.DeclaredMethod(tVehicleDock, "Unbind");
                    mDockPlaceOrder = AccessTools.DeclaredMethod(tVehicleDock, "PlaceOrder");

                    foreach (var uiName in new[] { "CompInspectStringExtra", "PostDrawExtraSelectionOverlays" })
                    {
                        var m = AccessTools.DeclaredMethod(tVehicleDock, uiName);
                        if (m != null && Track2SMF.Patch(m, me, prefix: nameof(PreEnterDockUi), finalizer: nameof(FinExitDockUi), label: "MIM CompVehicleDock." + uiName))
                            patched++;
                    }
                    var d82 = tVehicleDock.GetNestedType("<CompGetGizmosExtra>d__82", BindingFlags.NonPublic | BindingFlags.Public);
                    var mMove82 = d82 == null ? null : AccessTools.DeclaredMethod(d82, "MoveNext");
                    if (mMove82 != null && Track2SMF.Patch(mMove82, me, prefix: nameof(PreEnterDockUi), finalizer: nameof(FinExitDockUi), label: "MIM CompVehicleDock.<CompGetGizmosExtra>MoveNext"))
                        patched++;

                    var mPrune = AccessTools.DeclaredMethod(tVehicleDock, "PruneOrders");
                    if (mPrune != null && Track2SMF.Patch(mPrune, me, prefix: nameof(PreDockPruneOrdersSkipUi), label: "MIM CompVehicleDock.PruneOrders"))
                        patched++;

                    var mGetUnit = AccessTools.DeclaredPropertyGetter(tVehicleDock, "Unit");
                    if (mGetUnit != null && fDockUnit != null && mDockBindingBrokenBy != null && Track2SMF.Patch(mGetUnit, me, prefix: nameof(PreDockGetUnitReadOnlyUi), label: "MIM CompVehicleDock.get_Unit"))
                        patched++;

                    var mDockExpose = AccessTools.DeclaredMethod(tVehicleDock, "PostExposeData");
                    if (mDockExpose != null && FieldV2SavePruneUtil.PatchSkipSavingPrune(mDockExpose, "MIM CompVehicleDock.PostExposeData"))
                        patched++;
                }

                var tWalkerTurret = AccessTools.TypeByName("MIM40kFactions.Interment.CompWalkerTurretGun");
                if (tWalkerTurret != null)
                {
                    pWalkerUsesAutoMag = AccessTools.Property(tWalkerTurret, "UsesAutomaticMagazine");
                    pWalkerSpareCap = AccessTools.Property(tWalkerTurret, "SpareCapacity");
                    fWalkerSpareMags = AccessTools.Field(tWalkerTurret, "spareMagazines");
                    fWalkerTurretOption = AccessTools.Field(tWalkerTurret, "turretOption");
                    var mGetSpares = AccessTools.DeclaredPropertyGetter(tWalkerTurret, "Spares");
                    if (mGetSpares != null && pWalkerUsesAutoMag != null && pWalkerSpareCap != null && fWalkerSpareMags != null && fWalkerTurretOption != null)
                    {
                        Track2SMF.Patch(mGetSpares, me, prefix: nameof(PreWalkerGetSparesReadOnlyUi), label: "MIM CompWalkerTurretGun.get_Spares");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "UI-inspect guard block failed: " + ex); }

            // 2. HediffComp_AuraLink
            try
            {
                var tAura = AccessTools.TypeByName("MIM40kFactions.HediffComp_AuraLink");
                if (tAura != null)
                {
                    fAuraNextReachCheck = AccessTools.Field(tAura, "nextReachCheck");
                    var mExpose = AccessTools.DeclaredMethod(tAura, "CompExposeData");
                    if (mExpose != null)
                    {
                        FieldV2SavePruneUtil.PatchSkipSavingPrune(mExpose, "MIM HediffComp_AuraLink.CompExposeData prune");
                        if (fAuraNextReachCheck != null)
                            Track2SMF.Patch(mExpose, me, postfix: nameof(PostAuraExposeData), label: "MIM HediffComp_AuraLink.CompExposeData scribe");
                        patched++;
                    }
                    var mLineInView = AccessTools.DeclaredMethod(tAura, "LineInView");
                    if (mLineInView != null && Track2SMF.Patch(mLineInView, me, prefix: nameof(PreLineInViewNullCamera), label: "MIM HediffComp_AuraLink.LineInView"))
                        patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "AuraLink block failed: " + ex); }

            // 3. Core Rewrite UI Syncs
            try
            {
                var tReqCat = AccessTools.TypeByName("MIM40kFactions.Logistics.RequisitionCatalogDef");
                fReqCatalogEntries = tReqCat == null ? null : AccessTools.Field(tReqCat, "entries");
                mReqRequest = AccessTools.DeclaredMethod("MIM40kFactions.Logistics.RequisitionUtility:Request");
                if (mReqRequest != null && fReqCatalogEntries != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncRequisitionRequest)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mReqRequest, me, prefix: nameof(PreRequisitionRequest), label: "MIM RequisitionUtility.Request");
                    patched++;
                }

                var tChoosePath = AccessTools.TypeByName("MIM40kFactions.Aeldari.Dialog_ChoosePath");
                if (tChoosePath != null)
                {
                    fChoosePathPawn = AccessTools.Field(tChoosePath, "pawn");
                    mChoosePathTransition = AccessTools.DeclaredMethod(tChoosePath, "TryPerformPathTransition");
                    if (fChoosePathPawn != null && mChoosePathTransition != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncChoosePathTransition)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mChoosePathTransition, me, prefix: nameof(PreChoosePathTransition), label: "MIM Dialog_ChoosePath.TryPerformPathTransition");
                        patched++;
                    }
                }

                tIssueOrder = AccessTools.TypeByName("MIM40kFactions.Orders.CompAbilityEffect_IssueOrder");
                if (tIssueOrder != null)
                {
                    mIssueOrderTrySelect = AccessTools.DeclaredMethod(tIssueOrder, "TrySelect");
                    if (mIssueOrderTrySelect != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncIssueOrderSelect));
                        Track2SMF.Patch(mIssueOrderTrySelect, me, prefix: nameof(PreIssueOrderSelect), label: "MIM CompAbilityEffect_IssueOrder.TrySelect");
                        patched++;
                    }
                }

                var tCmdDarkPact = AccessTools.TypeByName("MIM40kFactions.Command_DarkPactPolicy");
                tDarkPactPolicy = AccessTools.TypeByName("MIM40kFactions.DarkPactPolicy");
                tHediffCompDarkPact = AccessTools.TypeByName("MIM40kFactions.HediffComp_DarkPact");
                pDarkPactPolicy = tHediffCompDarkPact == null ? null : AccessTools.Property(tHediffCompDarkPact, "Policy");
                if (tCmdDarkPact != null && tDarkPactPolicy != null && pDarkPactPolicy != null)
                {
                    var dc16_1 = tCmdDarkPact.GetNestedType("<>c__DisplayClass16_1", BindingFlags.NonPublic | BindingFlags.Public);
                    var mDarkPactB0 = dc16_1 == null ? null : AccessTools.DeclaredMethod(dc16_1, "<ProcessInput>b__0");
                    if (mDarkPactB0 != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDarkPactPolicy));
                        Track2SMF.Patch(mDarkPactB0, me, prefix: nameof(PreDarkPactPolicy), label: "MIM Command_DarkPactPolicy.<ProcessInput>b__0");
                        patched++;
                    }
                }

                mAdvTryEnroll = AccessTools.DeclaredMethod("MIM40kFactions.Advancement.AdvancementUtility:TryEnrollByChoice");
                if (mAdvTryEnroll != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncAdvancementEnroll)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mAdvTryEnroll, me, prefix: nameof(PreAdvancementEnroll), label: "MIM AdvancementUtility.TryEnrollByChoice");
                    patched++;
                }

                tMcDoctrines = AccessTools.TypeByName("MIM40kFactions.Doctrines.MapComponent_Doctrines");
                if (tMcDoctrines != null)
                {
                    mDoctrinesTrySet = AccessTools.DeclaredMethod(tMcDoctrines, "TrySet");
                    if (mDoctrinesTrySet != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDoctrinesTrySet));
                        Track2SMF.Patch(mDoctrinesTrySet, me, prefix: nameof(PreDoctrinesTrySet), label: "MIM MapComponent_Doctrines.TrySet");
                        patched++;
                    }
                }

                tCompOutputLevels = AccessTools.TypeByName("MIM40kFactions.CompOutputLevels");
                if (tCompOutputLevels != null)
                {
                    mOutputSetLevel = AccessTools.DeclaredMethod(tCompOutputLevels, "SetLevel");
                    if (mOutputSetLevel != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncOutputSetLevel)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mOutputSetLevel, me, prefix: nameof(PreOutputSetLevel), label: "MIM CompOutputLevels.SetLevel");
                        patched++;
                    }
                }

                tCompInPlaceUpgrade = AccessTools.TypeByName("MIM40kFactions.Buildings.CompInPlaceUpgrade");
                if (tCompInPlaceUpgrade != null)
                {
                    mUpgradeDesignate = AccessTools.DeclaredMethod(tCompInPlaceUpgrade, "Designate");
                    mUpgradeCancel = AccessTools.DeclaredMethod(tCompInPlaceUpgrade, "Cancel");
                    if (mUpgradeDesignate != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncUpgradeDesignate)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mUpgradeDesignate, me, prefix: nameof(PreUpgradeDesignate), label: "MIM CompInPlaceUpgrade.Designate");
                        patched++;
                    }
                    if (mUpgradeCancel != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncUpgradeCancel)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mUpgradeCancel, me, prefix: nameof(PreUpgradeCancel), label: "MIM CompInPlaceUpgrade.Cancel");
                        patched++;
                    }
                }

                tCompRearingPen = AccessTools.TypeByName("MIM40kFactions.AnimalRearing.CompRearingPen");
                if (tCompRearingPen != null)
                {
                    mRearingSetBreed = AccessTools.DeclaredMethod(tCompRearingPen, "SetBreed");
                    if (mRearingSetBreed != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRearingSetBreed));
                        Track2SMF.Patch(mRearingSetBreed, me, prefix: nameof(PreRearingSetBreed), label: "MIM CompRearingPen.SetBreed");
                        patched++;
                    }
                }

                tGcUnitPresets = AccessTools.TypeByName("MIM40kFactions.UnitPresets.GameComponent_UnitPresets");
                tUnitKit = AccessTools.TypeByName("MIM40kFactions.UnitPresets.UnitKit");
                tKitPiece = AccessTools.TypeByName("MIM40kFactions.UnitPresets.KitPiece");
                if (tGcUnitPresets != null)
                {
                    mPresetsOrderKit = AccessTools.DeclaredMethod(tGcUnitPresets, "OrderKit");
                    mPresetsOrderPaint = AccessTools.DeclaredMethod(tGcUnitPresets, "OrderPaint");
                    mPresetsCancel = AccessTools.DeclaredMethod(tGcUnitPresets, "Cancel", new[] { typeof(Pawn) });
                    fPresetsOrders = AccessTools.Field(tGcUnitPresets, "orders");
                    fUnitKitPieces = tUnitKit == null ? null : AccessTools.Field(tUnitKit, "Pieces");
                    var tUnitPreset = AccessTools.TypeByName("MIM40kFactions.UnitPresets.UnitPreset");
                    fUnitPresetLabel = tUnitPreset == null ? null : AccessTools.Field(tUnitPreset, "Label");
                    if (mPresetsOrderKit != null && tUnitKit != null && tKitPiece != null && fUnitKitPieces != null && fUnitPresetLabel != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPresetsOrderKit)).ExposeParameter(2);
                        Track2SMF.Patch(mPresetsOrderKit, me, prefix: nameof(PrePresetsOrderKit), label: "MIM GameComponent_UnitPresets.OrderKit");
                        patched++;
                    }
                    if (mPresetsOrderPaint != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPresetsOrderPaint)).ExposeParameter(1);
                        Track2SMF.Patch(mPresetsOrderPaint, me, prefix: nameof(PrePresetsOrderPaint), label: "MIM GameComponent_UnitPresets.OrderPaint");
                        patched++;
                    }
                    if (mPresetsCancel != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPresetsCancel)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mPresetsCancel, me, prefix: nameof(PrePresetsCancel), label: "MIM GameComponent_UnitPresets.Cancel");
                        patched++;
                    }
                    var mPresetsExpose = AccessTools.DeclaredMethod(tGcUnitPresets, "ExposeData");
                    if (mPresetsExpose != null && fPresetsOrders != null)
                    {
                        Track2SMF.Patch(mPresetsExpose, me, prefix: nameof(PreUnitPresetsExpose), finalizer: nameof(FinUnitPresetsExpose), label: "MIM GameComponent_UnitPresets.ExposeData");
                        patched++;
                    }
                }

                mFragdrillTransferCargo = AccessTools.DeclaredMethod("MIM40kFactions.GenestealerCult.WorldObject_FragdrillRefuge:TransferCargo");
                if (mFragdrillTransferCargo != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncFragdrillTransferCargo)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mFragdrillTransferCargo, me, prefix: nameof(PreFragdrillTransferCargo), label: "MIM WorldObject_FragdrillRefuge.TransferCargo");
                    patched++;
                }

                mPocketMapSend = AccessTools.DeclaredMethod("MIM40kFactions.PocketMaps.PocketMapTravel:Send");
                if (mPocketMapSend != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncPocketMapSend));
                    Track2SMF.Patch(mPocketMapSend, me, prefix: nameof(PrePocketMapSend), label: "MIM PocketMapTravel.Send");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Core UI sync block failed: " + ex); }

            // 4. VehiclePawn Subsystem UI Syncs
            try
            {
                tCompVehicleOccupants = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.CompVehicleOccupants");
                tCompVehicleTowing = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.CompVehicleTowing");
                tCompVehicleEnergy = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.CompVehicleEnergy");
                fOccupantsInner = tCompVehicleOccupants == null ? null : AccessTools.Field(tCompVehicleOccupants, "innerContainer");
                fOccupantsGunnery = tCompVehicleOccupants == null ? null : AccessTools.Field(tCompVehicleOccupants, "gunnery");
                pOccupantsGunners = tCompVehicleOccupants == null ? null : AccessTools.Property(tCompVehicleOccupants, "Gunners");

                // CompVehicleDock UI actions
                if (tVehicleDock != null)
                {
                    if (mDockTryBind != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDockTryBind)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDockTryBind, me, prefix: nameof(PreDockTryBind), label: "MIM CompVehicleDock.TryBind");
                        patched++;
                    }
                    if (mDockUnbind != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDockUnbind)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDockUnbind, me, prefix: nameof(PreDockUnbind), label: "MIM CompVehicleDock.Unbind");
                        patched++;
                    }
                    if (mDockPlaceOrder != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDockPlaceOrder)).ExposeParameter(1);
                        Track2SMF.Patch(mDockPlaceOrder, me, prefix: nameof(PreDockPlaceOrder), label: "MIM CompVehicleDock.PlaceOrder");
                        patched++;
                    }
                    var mAutoRet = AccessTools.DeclaredMethod(tVehicleDock, "<CompGetGizmosExtra>b__82_3");
                    if (mAutoRet != null && fDockAutoReturn != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDockToggleAutoReturn)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mAutoRet, me, prefix: nameof(PreDockToggleAutoReturn), label: "MIM CompVehicleDock.<CompGetGizmosExtra>b__82_3");
                        patched++;
                    }
                    var mClearOrd = AccessTools.DeclaredMethod(tVehicleDock, "<CompGetGizmosExtra>b__82_0");
                    if (mClearOrd != null && fDockOrders != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDockClearOrders)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mClearOrd, me, prefix: nameof(PreDockClearOrders), label: "MIM CompVehicleDock.<CompGetGizmosExtra>b__82_0");
                        patched++;
                    }
                }

                mWorldTransferRelease = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleWorldTransfer:ReleaseIntoCaravan");
                if (mWorldTransferRelease != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleWorldRelease)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mWorldTransferRelease, me, prefix: nameof(PreVehicleWorldRelease), label: "MIM VehicleWorldTransfer.ReleaseIntoCaravan");
                    patched++;
                }

                mCaravanFuelRefuel = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleCaravanFuel:Refuel");
                if (mCaravanFuelRefuel != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleCaravanRefuel)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mCaravanFuelRefuel, me, prefix: nameof(PreVehicleCaravanRefuel), label: "MIM VehicleCaravanFuel.Refuel");
                    patched++;
                }

                mAircraftCaravanLaunch = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.AircraftCaravanUtility:Launch");
                if (mAircraftCaravanLaunch != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncAircraftCaravanLaunch)).ExposeParameter(2);
                    Track2SMF.Patch(mAircraftCaravanLaunch, me, prefix: nameof(PreAircraftCaravanLaunch), label: "MIM AircraftCaravanUtility.Launch");
                    patched++;
                }

                tVehicleSeatRole = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleSeatRole");
                mBoardingTryUnboard = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleBoardingUtility:TryUnboard");
                mBoardingTryOrderBoard = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleBoardingUtility:TryOrderBoard");
                if (mBoardingTryUnboard != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleUnboard)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mBoardingTryUnboard, me, prefix: nameof(PreVehicleUnboard), label: "MIM VehicleBoardingUtility.TryUnboard");
                    patched++;
                }
                if (mBoardingTryOrderBoard != null && tVehicleSeatRole != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleOrderBoard)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mBoardingTryOrderBoard, me, prefix: nameof(PreVehicleOrderBoard), label: "MIM VehicleBoardingUtility.TryOrderBoard");
                    patched++;
                }

                var tGunnerCtrl = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleGunnerController");
                if (tGunnerCtrl != null)
                {
                    mGunnerOrderAttack = AccessTools.DeclaredMethod(tGunnerCtrl, "OrderAttack");
                    mGunnerClearForced = AccessTools.DeclaredMethod(tGunnerCtrl, "ClearForcedTargets");
                    mGunnerSetFireAtWill = AccessTools.DeclaredMethod(tGunnerCtrl, "SetFireAtWill");
                    var tRoster = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleGunnerRoster");
                    var tPost = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleGunnerPost");
                    pGunnerRosterPosts = tRoster == null ? null : AccessTools.Property(tRoster, "Posts");
                    pGunnerPostPortId = tPost == null ? null : AccessTools.Property(tPost, "PortId");

                    if (mGunnerOrderAttack != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncGunnerOrderAttack)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mGunnerOrderAttack, me, prefix: nameof(PreGunnerOrderAttack), label: "MIM VehicleGunnerController.OrderAttack");
                        patched++;
                    }
                    var mGunnerGizmos = AccessTools.DeclaredMethod(tGunnerCtrl, "Gizmos");
                    if (mGunnerGizmos != null && mGunnerClearForced != null && mGunnerSetFireAtWill != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncGunnerClearForced)).CancelIfAnyArgNull();
                        MP.RegisterSyncMethod(me, nameof(SyncGunnerSetAllFireAtWill)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mGunnerGizmos, me, postfix: nameof(PostGunnerGizmos), label: "MIM VehicleGunnerController.Gizmos");
                        patched++;
                    }
                }

                mTowingUncouple = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleTowing:Uncouple");
                if (mTowingUncouple != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncTowingUncouple)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mTowingUncouple, me, prefix: nameof(PreTowingUncouple), label: "MIM VehicleTowing.Uncouple");
                    patched++;
                }

                tVehicleArrivalAction = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleArrivalAction");
                mArrivalTryOrder = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleArrivalUtility:TryOrder");
                if (mArrivalTryOrder != null && tVehicleArrivalAction != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleArrivalOrder)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mArrivalTryOrder, me, prefix: nameof(PreVehicleArrivalOrder), label: "MIM VehicleArrivalUtility.TryOrder");
                    patched++;
                }

                mWorkTripEnd = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleWorkTripUtility:End");
                if (mWorkTripEnd != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleWorkTripEnd)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mWorkTripEnd, me, prefix: nameof(PreVehicleWorkTripEnd), label: "MIM VehicleWorkTripUtility.End");
                    patched++;
                }

                mMapCargoOrder = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleMapCargo:Order");
                if (mMapCargoOrder != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleMapCargoOrder));
                    Track2SMF.Patch(mMapCargoOrder, me, prefix: nameof(PreVehicleMapCargoOrder), label: "MIM VehicleMapCargo.Order");
                    patched++;
                }

                // C11: Patch AircraftLaunchUtility.TryLaunchToWorld & TryHop instead of CompAircraftLaunch.Launch so confirmation dialogs stay local
                var tAircraftLaunchUtil = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.AircraftLaunchUtility");
                if (tAircraftLaunchUtil != null)
                {
                    mAircraftTryLaunchToWorld = AccessTools.DeclaredMethod(tAircraftLaunchUtil, "TryLaunchToWorld");
                    mAircraftTryHop = AccessTools.DeclaredMethod(tAircraftLaunchUtil, "TryHop");
                    if (mAircraftTryLaunchToWorld != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAircraftTryLaunchToWorld)).ExposeParameter(2);
                        Track2SMF.Patch(mAircraftTryLaunchToWorld, me, prefix: nameof(PreAircraftTryLaunchToWorld), label: "MIM AircraftLaunchUtility.TryLaunchToWorld");
                        patched++;
                    }
                    if (mAircraftTryHop != null && tVehicleArrivalAction != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAircraftTryHop));
                        Track2SMF.Patch(mAircraftTryHop, me, prefix: nameof(PreAircraftTryHop), label: "MIM AircraftLaunchUtility.TryHop");
                        patched++;
                    }
                }

                tVehicleSortieMode = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleSortieMode");
                mSortieTryStart = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.AircraftSortieUtility:TryStartSortie");
                if (mSortieTryStart != null && tVehicleSortieMode != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncAircraftSortieStart)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mSortieTryStart, me, prefix: nameof(PreAircraftSortieStart), label: "MIM AircraftSortieUtility.TryStartSortie");
                    patched++;
                }

                var tSortieCmds = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.AircraftSortieCommands");
                mSortieAircraftOf = tSortieCmds == null ? null : AccessTools.DeclaredMethod(tSortieCmds, "AircraftOf");
                var dcSortie4 = tSortieCmds?.GetNestedType("<>c__DisplayClass4_0", BindingFlags.NonPublic | BindingFlags.Public);
                var mSortieFlightB0 = dcSortie4 == null ? null : AccessTools.DeclaredMethod(dcSortie4, "<OrderFlight>b__0");
                if (mSortieFlightB0 != null && tVehicleSortieMode != null)
                {
                    fSortieOrderFlightMode = AccessTools.Field(dcSortie4, "mode");
                    MP.RegisterSyncMethod(me, nameof(SyncSortieOrderFlight));
                    Track2SMF.Patch(mSortieFlightB0, me, prefix: nameof(PreSortieOrderFlight), label: "MIM AircraftSortieCommands.<OrderFlight>b__0");
                    patched++;
                }

                mRamTryStart = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.AircraftRamUtility:TryStartRam");
                if (mRamTryStart != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncAircraftRamStart)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mRamTryStart, me, prefix: nameof(PreAircraftRamStart), label: "MIM AircraftRamUtility.TryStartRam");
                    patched++;
                }

                var tRamCmds = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.AircraftRamCommands");
                var dcRam3 = tRamCmds?.GetNestedType("<>c__DisplayClass3_0", BindingFlags.NonPublic | BindingFlags.Public);
                var mRamFlightB0 = dcRam3 == null ? null : AccessTools.DeclaredMethod(dcRam3, "<OrderFlight>b__0");
                if (mRamFlightB0 != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncRamOrderFlight));
                    Track2SMF.Patch(mRamFlightB0, me, prefix: nameof(PreRamOrderFlight), label: "MIM AircraftRamCommands.<OrderFlight>b__0");
                    patched++;
                }

                var tDesigSpot = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.Designator_VehicleDeliverySpot");
                var tBillAssemble = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.Bill_AssembleVehicle");
                if (tDesigSpot != null && tBillAssemble != null)
                {
                    fDesigSpotBill = AccessTools.Field(tDesigSpot, "bill");
                    fDesigSpotRot = AccessTools.Field(tDesigSpot, "rot");
                    mBillAssembleSetSpot = AccessTools.DeclaredMethod(tBillAssemble, "SetSpot");
                    var mSpotSingle = AccessTools.DeclaredMethod(tDesigSpot, "DesignateSingleCell", new[] { typeof(IntVec3) });
                    if (mSpotSingle != null && fDesigSpotBill != null && fDesigSpotRot != null && mBillAssembleSetSpot != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncVehicleDeliverySpot)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mSpotSingle, me, prefix: nameof(PreVehicleDeliverySpot), prefixPriority: Priority.First + 2, label: "MIM Designator_VehicleDeliverySpot.DesignateSingleCell");
                        patched++;
                    }
                }

                var mAddBillPost = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleDeliverySpotPatches:AddBillPostfix");
                if (mAddBillPost != null && Track2SMF.Patch(mAddBillPost, me, prefix: nameof(PreAddBillPostfixIssuerOnly), label: "MIM VehicleDeliverySpotPatches.AddBillPostfix"))
                    patched++;

                var mGateDraft = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.VehicleControlPatches:GateDraft");
                if (mGateDraft != null && Track2SMF.Patch(mGateDraft, me, prefix: nameof(PreSkipUnsyncedUiGateDraft), prefixPriority: Priority.First, label: "MIM VehicleControlPatches.GateDraft"))
                    patched++;

                if (tCompVehicleEnergy != null)
                {
                    pEnergyCapacity = AccessTools.Property(tCompVehicleEnergy, "Capacity");
                    pEnergyValue = AccessTools.Property(tCompVehicleEnergy, "Energy");
                    mEnergySetEnergy = AccessTools.DeclaredMethod(tCompVehicleEnergy, "SetEnergy");
                    mEnergyUpdateDepleted = AccessTools.DeclaredMethod(tCompVehicleEnergy, "UpdateDepleted");
                    mEnergyDrain = AccessTools.DeclaredMethod(tCompVehicleEnergy, "Drain");
                    var mDevFull = AccessTools.DeclaredMethod(tCompVehicleEnergy, "<CompGetGizmosExtra>b__56_0");
                    var mDevDrain = AccessTools.DeclaredMethod(tCompVehicleEnergy, "<CompGetGizmosExtra>b__56_1");
                    if (mDevFull != null && mEnergySetEnergy != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncVehicleEnergyDevFull)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDevFull, me, prefix: nameof(PreVehicleEnergyDevFull), label: "MIM CompVehicleEnergy.<CompGetGizmosExtra>b__56_0");
                        patched++;
                    }
                    if (mDevDrain != null && mEnergyDrain != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncVehicleEnergyDevDrain)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mDevDrain, me, prefix: nameof(PreVehicleEnergyDevDrain), label: "MIM CompVehicleEnergy.<CompGetGizmosExtra>b__56_1");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "VehiclePawn block failed: " + ex); }

            // 5. CohesionUtility static cache reset
            try
            {
                tCohesionUtility = AccessTools.TypeByName("MIM40kFactions.Cohesion.CohesionUtility");
                if (tCohesionUtility != null)
                {
                    Track2SMF.RegisterReset(ResetCohesionStatics);
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Cohesion reset block failed: " + ex); }

            Log.Message($"{Tag}installed {patched} Wave 3A patches.");
        }

        // --- UI-inspect guards ---
        private static void PreEnterDockUi() => dockUiDepth++;
        private static Exception FinExitDockUi(Exception __exception)
        {
            if (dockUiDepth > 0) dockUiDepth--;
            return __exception;
        }

        private static bool PreDockPruneOrdersSkipUi()
            => !(MP.IsInMultiplayer && (dockUiDepth > 0 || Wave3aUtil.InMpUi()));

        private static bool PreDockGetUnitReadOnlyUi(object __instance, ref Pawn __result)
        {
            if (!(MP.IsInMultiplayer && (dockUiDepth > 0 || Wave3aUtil.InMpUi()))) return true;
            var u = fDockUnit.GetValue(__instance) as Pawn;
            if (u != null && (bool)mDockBindingBrokenBy.Invoke(__instance, new object[] { u }))
                __result = null;
            else
                __result = u;
            return false;
        }

        private static bool PreWalkerGetSparesReadOnlyUi(ThingComp __instance, ref int __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            if (!(bool)pWalkerUsesAutoMag.GetValue(__instance))
            {
                __result = 0;
                return false;
            }
            int cap = (int)pWalkerSpareCap.GetValue(__instance);
            var dict = fWalkerSpareMags.GetValue(__instance) as Dictionary<int, int>;
            int opt = (int)fWalkerTurretOption.GetValue(__instance);
            int val;
            if (dict == null || !dict.TryGetValue(opt, out val))
                val = (__instance.parent?.Faction == Faction.OfPlayer) ? Mathf.Min(1, cap) : cap;
            __result = Mathf.Min(val, cap);
            return false;
        }

        // --- HediffComp_AuraLink ---
        private static void PostAuraExposeData(object __instance)
        {
            if (__instance == null) return;
            int next = (int)fAuraNextReachCheck.GetValue(__instance);
            Scribe_Values.Look(ref next, "mpCompat_nextReachCheck", 0, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fAuraNextReachCheck.SetValue(__instance, next);
        }

        private static bool PreLineInViewNullCamera(ref bool __result)
        {
            if (Find.CameraDriver != null) return true;
            __result = false;
            return false;
        }

        // --- Core UI syncs ---
        private static bool PreRequisitionRequest(Pawn pawn, Def catalog, object entry)
        {
            if (!Wave3aUtil.InMpUi() || pawn == null || catalog == null || entry == null) return true;
            var entries = fReqCatalogEntries.GetValue(catalog) as IList;
            int idx = entries == null ? -1 : entries.IndexOf(entry);
            if (idx < 0) return true;
            SyncRequisitionRequest(pawn, catalog, idx);
            return false;
        }

        private static void SyncRequisitionRequest(Pawn pawn, Def catalog, int entryIndex)
        {
            if (pawn == null || catalog == null) return;
            var entries = fReqCatalogEntries?.GetValue(catalog) as IList;
            if (entries == null || entryIndex < 0 || entryIndex >= entries.Count) return;
            mReqRequest?.Invoke(null, new object[] { pawn, catalog, entries[entryIndex] });
        }

        private static bool PreChoosePathTransition(object __instance, Def toDef)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || toDef == null) return true;
            var pawn = fChoosePathPawn.GetValue(__instance) as Pawn;
            if (pawn == null) return true;
            SyncChoosePathTransition(pawn, toDef);
            return false;
        }

        private static void SyncChoosePathTransition(Pawn pawn, Def toDef)
        {
            if (pawn?.health?.hediffSet == null || toDef == null) return;
            var tHediffPath = AccessTools.TypeByName("MIM40kFactions.Aeldari.Hediff_AsuryaniPath");
            if (tHediffPath == null) return;
            Hediff hediffPath = null;
            var hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
                if (tHediffPath.IsInstanceOfType(hediffs[i])) { hediffPath = hediffs[i]; break; }
            if (hediffPath == null) return;
            var dlgT = mChoosePathTransition.DeclaringType;
            var dummy = RuntimeHelpers.GetUninitializedObject(dlgT);
            fChoosePathPawn.SetValue(dummy, pawn);
            AccessTools.Field(dlgT, "hediffPath")?.SetValue(dummy, hediffPath);
            mChoosePathTransition.Invoke(dummy, new object[] { toDef });
        }

        private static bool PreIssueOrderSelect(AbilityComp __instance, HediffDef order, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent?.pawn == null || __instance.parent.def == null) return true;
            SyncIssueOrderSelect(__instance.parent.pawn, __instance.parent.def, order);
            __result = true;
            return false;
        }

        private static void SyncIssueOrderSelect(Pawn pawn, AbilityDef abilityDef, HediffDef order)
        {
            var ab = pawn?.abilities?.GetAbility(abilityDef);
            if (ab?.comps == null || tIssueOrder == null) return;
            for (int i = 0; i < ab.comps.Count; i++)
            {
                if (tIssueOrder.IsInstanceOfType(ab.comps[i]))
                {
                    mIssueOrderTrySelect?.Invoke(ab.comps[i], new object[] { order });
                    return;
                }
            }
        }

        private static bool PreDarkPactPolicy(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var chosen = AccessTools.Field(__instance.GetType(), "chosen")?.GetValue(__instance);
            var locals1 = AccessTools.Field(__instance.GetType(), "CS$<>8__locals1")?.GetValue(__instance);
            var targets = locals1 == null ? null : AccessTools.Field(locals1.GetType(), "targets")?.GetValue(locals1) as IList;
            if (chosen == null || targets == null) return true;
            var pawns = new List<Pawn>();
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i] is HediffComp hc && hc.Pawn != null)
                    pawns.Add(hc.Pawn);
            }
            if (pawns.Count == 0) return true;
            SyncDarkPactPolicy(pawns, Convert.ToInt32(chosen));
            return false;
        }

        private static void SyncDarkPactPolicy(List<Pawn> pawns, int policyInt)
        {
            if (pawns == null || tDarkPactPolicy == null || tHediffCompDarkPact == null || pDarkPactPolicy == null) return;
            var val = Enum.ToObject(tDarkPactPolicy, policyInt);
            for (int i = 0; i < pawns.Count; i++)
            {
                var hediffs = pawns[i]?.health?.hediffSet?.hediffs;
                if (hediffs == null) continue;
                for (int h = 0; h < hediffs.Count; h++)
                {
                    if (hediffs[h] is HediffWithComps hwc && hwc.comps != null)
                    {
                        for (int c = 0; c < hwc.comps.Count; c++)
                            if (tHediffCompDarkPact.IsInstanceOfType(hwc.comps[c]))
                                pDarkPactPolicy.SetValue(hwc.comps[c], val);
                    }
                }
            }
        }

        private static bool PreAdvancementEnroll(Pawn pawn, Def track, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || pawn == null || track == null) return true;
            SyncAdvancementEnroll(pawn, track);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAdvancementEnroll(Pawn pawn, Def track)
        {
            if (pawn == null || track == null || mAdvTryEnroll == null) return;
            var args = new object[] { pawn, track, null };
            bool ok = (bool)mAdvTryEnroll.Invoke(null, args);
            if (!ok && args[2] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreDoctrinesTrySet(MapComponent __instance, Def set, Faction faction, HediffDef doctrine, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || set == null) return true;
            SyncDoctrinesTrySet(__instance.map, set, faction, doctrine);
            __result = true;
            return false;
        }

        private static void SyncDoctrinesTrySet(Map map, Def set, Faction faction, HediffDef doctrine)
        {
            var mc = map?.GetComponent(tMcDoctrines);
            if (mc != null) mDoctrinesTrySet?.Invoke(mc, new object[] { set, faction, doctrine });
        }

        private static bool PreOutputSetLevel(ThingComp __instance, int index)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncOutputSetLevel(__instance.parent, index);
            return false;
        }

        private static void SyncOutputSetLevel(ThingWithComps parent, int index)
        {
            var comp = Wave3aUtil.FindCompOfType(parent, tCompOutputLevels);
            if (comp != null) mOutputSetLevel?.Invoke(comp, new object[] { index });
        }

        private static bool PreUpgradeDesignate(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncUpgradeDesignate(__instance.parent);
            return false;
        }

        private static void SyncUpgradeDesignate(ThingWithComps parent)
        {
            var comp = Wave3aUtil.FindCompOfType(parent, tCompInPlaceUpgrade);
            if (comp != null) mUpgradeDesignate?.Invoke(comp, null);
        }

        private static bool PreUpgradeCancel(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncUpgradeCancel(__instance.parent);
            return false;
        }

        private static void SyncUpgradeCancel(ThingWithComps parent)
        {
            var comp = Wave3aUtil.FindCompOfType(parent, tCompInPlaceUpgrade);
            if (comp != null) mUpgradeCancel?.Invoke(comp, null);
        }

        private static bool PreRearingSetBreed(ThingComp __instance, Def chosen)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncRearingSetBreed(__instance.parent, chosen);
            return false;
        }

        private static void SyncRearingSetBreed(ThingWithComps parent, Def chosen)
        {
            var comp = Wave3aUtil.FindCompOfType(parent, tCompRearingPen);
            if (comp != null) mRearingSetBreed?.Invoke(comp, new object[] { chosen });
        }

        private static bool PrePresetsOrderKit(Pawn pawn, object kit, bool usePolicy)
        {
            if (!Wave3aUtil.InMpUi() || pawn == null || kit == null) return true;
            var box = new Wave3aExposableListBox();
            if (fUnitKitPieces.GetValue(kit) is IList pieces)
            {
                for (int i = 0; i < pieces.Count; i++)
                    if (pieces[i] is IExposable e) box.items.Add(e);
            }
            string label = fUnitPresetLabel.GetValue(kit) as string ?? string.Empty;
            SyncPresetsOrderKit(pawn, label, box, usePolicy);
            return false;
        }

        private static void SyncPresetsOrderKit(Pawn pawn, string label, Wave3aExposableListBox piecesBox, bool usePolicy)
        {
            var gc = Current.Game?.GetComponent(tGcUnitPresets);
            if (gc == null || pawn == null || piecesBox == null || tUnitKit == null || tKitPiece == null) return;
            var kit = RuntimeHelpers.GetUninitializedObject(tUnitKit);
            fUnitPresetLabel.SetValue(kit, label ?? string.Empty);
            var typedPieces = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tKitPiece));
            for (int i = 0; i < piecesBox.items.Count; i++)
                if (piecesBox.items[i] != null && tKitPiece.IsInstanceOfType(piecesBox.items[i]))
                    typedPieces.Add(piecesBox.items[i]);
            fUnitKitPieces.SetValue(kit, typedPieces);
            mPresetsOrderKit?.Invoke(gc, new object[] { pawn, kit, usePolicy });
        }

        private static bool PrePresetsOrderPaint(Pawn pawn, object choice)
        {
            if (!Wave3aUtil.InMpUi() || pawn == null || !(choice is IExposable exp)) return true;
            SyncPresetsOrderPaint(pawn, new Wave3aExposableBox(exp));
            return false;
        }

        private static void SyncPresetsOrderPaint(Pawn pawn, Wave3aExposableBox choiceBox)
        {
            var gc = Current.Game?.GetComponent(tGcUnitPresets);
            if (gc != null && pawn != null && choiceBox?.item != null)
                mPresetsOrderPaint?.Invoke(gc, new object[] { pawn, choiceBox.item });
        }

        private static bool PrePresetsCancel(Pawn pawn)
        {
            if (!Wave3aUtil.InMpUi() || pawn == null) return true;
            SyncPresetsCancel(pawn);
            return false;
        }

        private static void SyncPresetsCancel(Pawn pawn)
        {
            var gc = Current.Game?.GetComponent(tGcUnitPresets);
            if (gc != null && pawn != null)
                mPresetsCancel?.Invoke(gc, new object[] { pawn });
        }

        private static void PreUnitPresetsExpose(object __instance, out List<object> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fPresetsOrders == null) return;
            if (fPresetsOrders.GetValue(__instance) is IList live)
            {
                __state = new List<object>(live.Count);
                for (int i = 0; i < live.Count; i++) __state.Add(live[i]);
            }
        }

        private static Exception FinUnitPresetsExpose(Exception __exception, object __instance, List<object> __state)
        {
            if (__state != null && __instance != null && fPresetsOrders != null && fPresetsOrders.GetValue(__instance) is IList live)
            {
                live.Clear();
                for (int i = 0; i < __state.Count; i++) live.Add(__state[i]);
            }
            return __exception;
        }

        private static bool PreFragdrillTransferCargo(WorldObject __instance, Caravan caravan)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || caravan == null) return true;
            SyncFragdrillTransferCargo(__instance, caravan);
            return false;
        }

        private static void SyncFragdrillTransferCargo(WorldObject refuge, Caravan caravan)
        {
            if (refuge != null && !refuge.Destroyed && caravan != null && !caravan.Destroyed)
                mFragdrillTransferCargo?.Invoke(refuge, new object[] { caravan });
        }

        private static bool PrePocketMapSend(List<Pawn> travellers, Thing exit, PlanetTile anchor, PlanetTile destination, bool misarrived)
        {
            if (!Wave3aUtil.InMpUi() || travellers == null || exit == null) return true;
            SyncPocketMapSend(travellers, exit, anchor, destination, misarrived);
            return false;
        }

        private static void SyncPocketMapSend(List<Pawn> travellers, Thing exit, PlanetTile anchor, PlanetTile destination, bool misarrived)
        {
            if (travellers == null || exit == null || exit.Destroyed) return;
            mPocketMapSend?.Invoke(null, new object[] { travellers, exit, anchor, destination, misarrived });
        }

        // --- VehiclePawn UI syncs ---
        private static bool PreDockTryBind(ThingComp __instance, Pawn pawn, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || pawn == null) return true;
            SyncDockTryBind(__instance.parent, pawn);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncDockTryBind(ThingWithComps dockParent, Pawn pawn)
        {
            var comp = Wave3aUtil.FindCompOfType(dockParent, tVehicleDock);
            if (comp == null || pawn == null) return;
            var args = new object[] { pawn, null };
            mDockTryBind?.Invoke(comp, args);
        }

        private static bool PreDockUnbind(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncDockUnbind(__instance.parent);
            return false;
        }

        private static void SyncDockUnbind(ThingWithComps dockParent)
        {
            var comp = Wave3aUtil.FindCompOfType(dockParent, tVehicleDock);
            if (comp != null) mDockUnbind?.Invoke(comp, null);
        }

        private static bool PreDockPlaceOrder(ThingComp __instance, object order)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || !(order is IExposable exp)) return true;
            SyncDockPlaceOrder(__instance.parent, new Wave3aExposableBox(exp));
            return false;
        }

        private static void SyncDockPlaceOrder(ThingWithComps dockParent, Wave3aExposableBox orderBox)
        {
            var comp = Wave3aUtil.FindCompOfType(dockParent, tVehicleDock);
            if (comp != null && orderBox?.item != null)
                mDockPlaceOrder?.Invoke(comp, new object[] { orderBox.item });
        }

        private static bool PreDockToggleAutoReturn(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncDockToggleAutoReturn(__instance.parent);
            return false;
        }

        private static void SyncDockToggleAutoReturn(ThingWithComps dockParent)
        {
            var comp = Wave3aUtil.FindCompOfType(dockParent, tVehicleDock);
            if (comp != null) fDockAutoReturn?.SetValue(comp, !(bool)fDockAutoReturn.GetValue(comp));
        }

        private static bool PreDockClearOrders(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncDockClearOrders(__instance.parent);
            return false;
        }

        private static void SyncDockClearOrders(ThingWithComps dockParent)
        {
            var comp = Wave3aUtil.FindCompOfType(dockParent, tVehicleDock);
            var list = comp == null ? null : fDockOrders?.GetValue(comp) as IList;
            list?.Clear();
        }

        private static bool PreVehicleWorldRelease(ThingComp holder, Thing thing, Caravan caravan, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || holder?.parent == null || thing == null || caravan == null) return true;
            SyncVehicleWorldRelease(caravan, holder.parent.thingIDNumber, thing.thingIDNumber);
            __result = true;
            return false;
        }

        private static void SyncVehicleWorldRelease(Caravan caravan, int holderPawnId, int thingId)
        {
            if (caravan == null || caravan.Destroyed) return;
            Pawn vehicle = null;
            var pawns = caravan.PawnsListForReading;
            for (int i = 0; i < pawns.Count; i++)
                if (pawns[i]?.thingIDNumber == holderPawnId) { vehicle = pawns[i]; break; }
            var holder = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleOccupants);
            var inner = holder == null ? null : fOccupantsInner?.GetValue(holder) as ThingOwner;
            if (inner == null) return;
            Thing target = null;
            for (int i = 0; i < inner.Count; i++)
                if (inner[i]?.thingIDNumber == thingId) { target = inner[i]; break; }
            if (target != null)
                mWorldTransferRelease?.Invoke(null, new object[] { holder, target, caravan });
        }

        private static bool PreVehicleCaravanRefuel(Caravan caravan, Pawn vehicle)
        {
            if (!Wave3aUtil.InMpUi() || caravan == null || vehicle == null) return true;
            SyncVehicleCaravanRefuel(caravan, vehicle.thingIDNumber);
            return false;
        }

        private static void SyncVehicleCaravanRefuel(Caravan caravan, int vehicleId)
        {
            if (caravan == null || caravan.Destroyed) return;
            Pawn vehicle = null;
            var pawns = caravan.PawnsListForReading;
            for (int i = 0; i < pawns.Count; i++)
                if (pawns[i]?.thingIDNumber == vehicleId) { vehicle = pawns[i]; break; }
            if (vehicle != null)
                mCaravanFuelRefuel?.Invoke(null, new object[] { caravan, vehicle });
        }

        private static bool PreAircraftCaravanLaunch(Caravan caravan, PlanetTile destination, TransportersArrivalAction arrivalAction, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || caravan == null) return true;
            SyncAircraftCaravanLaunch(caravan, destination, arrivalAction);
            __result = true;
            return false;
        }

        private static void SyncAircraftCaravanLaunch(Caravan caravan, PlanetTile destination, TransportersArrivalAction arrivalAction)
        {
            if (caravan != null && !caravan.Destroyed)
                mAircraftCaravanLaunch?.Invoke(null, new object[] { caravan, destination, arrivalAction });
        }

        private static bool PreVehicleUnboard(ThingComp holder, Pawn occupant, ref AcceptanceReport __result)
        {
            if (!Wave3aUtil.InMpUi() || holder?.parent == null || occupant == null) return true;
            SyncVehicleUnboard(holder.parent, occupant.thingIDNumber);
            __result = AcceptanceReport.WasAccepted;
            return false;
        }

        private static bool PreSkipUnsyncedUiGateDraft(ref bool __result)
        {
            if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
            {
                __result = true;
                return false;
            }
            return true;
        }

        private static void SyncVehicleUnboard(ThingWithComps vehicle, int occupantId)
        {
            var holder = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleOccupants);
            var inner = holder == null ? null : fOccupantsInner?.GetValue(holder) as ThingOwner;
            if (inner == null) return;
            Pawn occupant = null;
            for (int i = 0; i < inner.Count; i++)
                if (inner[i] is Pawn p && p.thingIDNumber == occupantId) { occupant = p; break; }
            if (occupant != null)
                mBoardingTryUnboard?.Invoke(null, new object[] { holder, occupant });
        }

        private static bool PreVehicleOrderBoard(Pawn boarder, Pawn vehicle, object role, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || boarder == null || vehicle == null || role == null) return true;
            SyncVehicleOrderBoard(boarder, vehicle, Convert.ToInt32(role));
            __result = true;
            return false;
        }

        private static void SyncVehicleOrderBoard(Pawn boarder, Pawn vehicle, int roleInt)
        {
            if (boarder != null && vehicle != null && tVehicleSeatRole != null)
                mBoardingTryOrderBoard?.Invoke(null, new object[] { boarder, vehicle, Enum.ToObject(tVehicleSeatRole, roleInt) });
        }

        private static bool PreGunnerOrderAttack(ThingComp holder, LocalTargetInfo target, bool reportNone, ref int __result)
        {
            if (!Wave3aUtil.InMpUi() || holder?.parent == null) return true;
            SyncGunnerOrderAttack(holder.parent, target, reportNone);
            __result = 0;
            return false;
        }

        private static void SyncGunnerOrderAttack(ThingWithComps vehicle, LocalTargetInfo target, bool reportNone)
        {
            var holder = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleOccupants);
            var gunnery = holder == null ? null : fOccupantsGunnery?.GetValue(holder);
            if (gunnery != null)
                mGunnerOrderAttack?.Invoke(gunnery, new object[] { holder, target, reportNone });
        }

        private static IEnumerable<Gizmo> PostGunnerGizmos(IEnumerable<Gizmo> __result, ThingComp holder)
        {
            if (__result == null) yield break;
            string clearLabel = null;
            string atWillLabel = null;
            bool inMp = MP.IsInMultiplayer && holder?.parent != null;
            if (inMp)
            {
                clearLabel = "MIM_VehicleFire_ClearLabel".Translate();
                atWillLabel = "MIM_VehicleFire_AtWillLabel".Translate();
            }
            foreach (var g in __result)
            {
                if (inMp && g is Command_Action ca && ca.defaultLabel == clearLabel)
                {
                    var veh = holder.parent;
                    ca.action = () => SyncGunnerClearForced(veh);
                }
                else if (inMp && g is Command_Toggle ct && ct.defaultLabel == atWillLabel)
                {
                    var veh = holder.parent;
                    var isActive = ct.isActive;
                    ct.toggleAction = () => SyncGunnerSetAllFireAtWill(veh, isActive != null && !isActive());
                }
                yield return g;
            }
        }

        private static void SyncGunnerClearForced(ThingWithComps vehicle)
        {
            var holder = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleOccupants);
            var gunnery = holder == null ? null : fOccupantsGunnery?.GetValue(holder);
            if (gunnery != null) mGunnerClearForced?.Invoke(gunnery, null);
        }

        private static void SyncGunnerSetAllFireAtWill(ThingWithComps vehicle, bool value)
        {
            var holder = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleOccupants);
            var gunnery = holder == null ? null : fOccupantsGunnery?.GetValue(holder);
            var roster = holder == null ? null : pOccupantsGunners?.GetValue(holder);
            var posts = roster == null ? null : pGunnerRosterPosts?.GetValue(roster) as IList;
            if (gunnery == null || posts == null || pGunnerPostPortId == null) return;
            for (int i = 0; i < posts.Count; i++)
            {
                var portId = pGunnerPostPortId.GetValue(posts[i]) as string;
                if (portId != null) mGunnerSetFireAtWill?.Invoke(gunnery, new object[] { portId, value });
            }
        }

        private static bool PreTowingUncouple(ThingComp towing, int index, ref int __result)
        {
            if (!Wave3aUtil.InMpUi() || towing?.parent == null) return true;
            SyncTowingUncouple(towing.parent, index);
            __result = 0;
            return false;
        }

        private static void SyncTowingUncouple(ThingWithComps vehicle, int index)
        {
            var comp = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleTowing);
            if (comp != null) mTowingUncouple?.Invoke(null, new object[] { comp, index });
        }

        private static bool PreVehicleArrivalOrder(Pawn vehicle, IntVec3 cell, object action, IntVec3 workSite, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || vehicle == null || action == null) return true;
            SyncVehicleArrivalOrder(vehicle, cell, Convert.ToInt32(action), workSite);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncVehicleArrivalOrder(Pawn vehicle, IntVec3 cell, int actionInt, IntVec3 workSite)
        {
            if (vehicle == null || tVehicleArrivalAction == null || mArrivalTryOrder == null) return;
            var args = new object[] { vehicle, cell, Enum.ToObject(tVehicleArrivalAction, actionInt), workSite, null };
            bool ok = (bool)mArrivalTryOrder.Invoke(null, args);
            if (!ok && args[4] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreVehicleWorkTripEnd(ThingComp holder, bool letOut)
        {
            if (!Wave3aUtil.InMpUi() || holder?.parent == null) return true;
            SyncVehicleWorkTripEnd(holder.parent, letOut);
            return false;
        }

        private static void SyncVehicleWorkTripEnd(ThingWithComps vehicle, bool letOut)
        {
            var holder = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleOccupants);
            if (holder != null) mWorkTripEnd?.Invoke(null, new object[] { holder, letOut });
        }

        private static bool PreVehicleMapCargoOrder(Pawn worker, Pawn vehicle, Thing item, int count, bool unload)
        {
            if (!Wave3aUtil.InMpUi() || worker == null || vehicle == null || item == null) return true;
            SyncVehicleMapCargoOrder(worker, vehicle, item.Spawned ? item : null, item.thingIDNumber, count, unload);
            return false;
        }

        private static void SyncVehicleMapCargoOrder(Pawn worker, Pawn vehicle, Thing spawnedItem, int itemId, int count, bool unload)
        {
            if (worker == null || vehicle == null) return;
            Thing item = spawnedItem;
            if (item == null && itemId >= 0)
            {
                var holder = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleOccupants);
                var inner = holder == null ? null : fOccupantsInner?.GetValue(holder) as ThingOwner;
                if (inner != null)
                    for (int i = 0; i < inner.Count; i++)
                        if (inner[i]?.thingIDNumber == itemId) { item = inner[i]; break; }
                if (item == null && vehicle.inventory?.innerContainer != null)
                {
                    var inv = vehicle.inventory.innerContainer;
                    for (int i = 0; i < inv.Count; i++)
                        if (inv[i]?.thingIDNumber == itemId) { item = inv[i]; break; }
                }
            }
            if (item != null) mMapCargoOrder?.Invoke(null, new object[] { worker, vehicle, item, count, unload });
        }

        private static bool PreAircraftTryLaunchToWorld(Pawn vehicle, PlanetTile destination, TransportersArrivalAction arrivalAction, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || vehicle == null) return true;
            Find.WorldTargeter?.StopTargeting();
            SyncAircraftTryLaunchToWorld(vehicle, destination, arrivalAction);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAircraftTryLaunchToWorld(Pawn vehicle, PlanetTile destination, TransportersArrivalAction arrivalAction)
        {
            if (vehicle == null || vehicle.Destroyed || !vehicle.Spawned || mAircraftTryLaunchToWorld == null) return;
            var args = new object[] { vehicle, destination, arrivalAction, null };
            bool ok = (bool)mAircraftTryLaunchToWorld.Invoke(null, args);
            if (!ok && args[3] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, vehicle, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAircraftTryHop(Pawn vehicle, IntVec3 destination, ref string reason, object arrival, IntVec3 workSite, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || vehicle == null || arrival == null) return true;
            SyncAircraftTryHop(vehicle, destination, Convert.ToInt32(arrival), workSite);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAircraftTryHop(Pawn vehicle, IntVec3 destination, int arrivalInt, IntVec3 workSite)
        {
            if (vehicle == null || vehicle.Destroyed || !vehicle.Spawned || mAircraftTryHop == null || tVehicleArrivalAction == null) return;
            var args = new object[] { vehicle, destination, null, Enum.ToObject(tVehicleArrivalAction, arrivalInt), workSite };
            bool ok = (bool)mAircraftTryHop.Invoke(null, args);
            if (!ok && args[2] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, vehicle, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreAircraftSortieStart(Pawn aircraft, IntVec3 start, IntVec3 end, object mode, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || aircraft == null || mode == null) return true;
            SyncAircraftSortieStart(aircraft, start, end, Convert.ToInt32(mode));
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAircraftSortieStart(Pawn aircraft, IntVec3 start, IntVec3 end, int modeInt)
        {
            if (aircraft == null || tVehicleSortieMode == null || mSortieTryStart == null) return;
            var args = new object[] { aircraft, start, end, Enum.ToObject(tVehicleSortieMode, modeInt), null };
            bool ok = (bool)mSortieTryStart.Invoke(null, args);
            if (!ok && args[4] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreSortieOrderFlight(object __instance, IntVec3 start, IntVec3 end)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var t = __instance.GetType();
            var flight = AccessTools.Field(t, "flight")?.GetValue(__instance) as WorldObject;
            var target = AccessTools.Field(t, "target")?.GetValue(__instance) as WorldObject;
            var map = AccessTools.Field(t, "map")?.GetValue(__instance) as Map;
            var mode = fSortieOrderFlightMode?.GetValue(__instance);
            if (flight == null || target == null || map == null || mode == null) return true;
            SyncSortieOrderFlight(flight, target, map, Convert.ToInt32(mode), start, end);
            return false;
        }

        private static void SyncSortieOrderFlight(WorldObject flight, WorldObject target, Map map, int modeInt, IntVec3 start, IntVec3 end)
        {
            if (flight == null || flight.Destroyed || target == null || map == null || tVehicleSortieMode == null) return;
            var dc = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.AircraftSortieCommands+<>c__DisplayClass4_0");
            if (dc == null) return;
            var closure = RuntimeHelpers.GetUninitializedObject(dc);
            AccessTools.Field(dc, "flight")?.SetValue(closure, flight);
            AccessTools.Field(dc, "target")?.SetValue(closure, target);
            AccessTools.Field(dc, "map")?.SetValue(closure, map);
            fSortieOrderFlightMode?.SetValue(closure, Enum.ToObject(tVehicleSortieMode, modeInt));
            AccessTools.DeclaredMethod(dc, "<OrderFlight>b__0")?.Invoke(closure, new object[] { start, end });
        }

        private static bool PreAircraftRamStart(Pawn aircraft, IntVec3 center, ref string reason, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || aircraft == null) return true;
            SyncAircraftRamStart(aircraft, center);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncAircraftRamStart(Pawn aircraft, IntVec3 center)
        {
            if (aircraft == null || mRamTryStart == null) return;
            var args = new object[] { aircraft, center, null };
            bool ok = (bool)mRamTryStart.Invoke(null, args);
            if (!ok && args[2] is string msg && !msg.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static bool PreRamOrderFlight(object __instance, IntVec3 center)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var t = __instance.GetType();
            var flight = AccessTools.Field(t, "flight")?.GetValue(__instance) as WorldObject;
            var target = AccessTools.Field(t, "target")?.GetValue(__instance) as WorldObject;
            var aircraft = AccessTools.Field(t, "aircraft")?.GetValue(__instance) as Pawn;
            var map = AccessTools.Field(t, "map")?.GetValue(__instance) as Map;
            if (flight == null || target == null || aircraft == null || map == null) return true;
            SyncRamOrderFlight(flight, target, map, aircraft.thingIDNumber, center);
            return false;
        }

        private static void SyncRamOrderFlight(WorldObject flight, WorldObject target, Map map, int aircraftId, IntVec3 center)
        {
            if (flight == null || flight.Destroyed || target == null || map == null) return;
            Pawn aircraft = null;
            if (mSortieAircraftOf != null)
            {
                var args = new object[] { flight, false };
                if (mSortieAircraftOf.Invoke(null, args) is List<Pawn> list)
                {
                    for (int i = 0; i < list.Count; i++)
                        if (list[i]?.thingIDNumber == aircraftId) { aircraft = list[i]; break; }
                    if (aircraft == null && list.Count == 1) aircraft = list[0];
                }
            }
            if (aircraft == null) aircraft = Wave3aUtil.FindPawnByThingId(aircraftId);
            if (aircraft == null) return;
            var dc = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.AircraftRamCommands+<>c__DisplayClass3_0");
            if (dc == null) return;
            var closure = RuntimeHelpers.GetUninitializedObject(dc);
            AccessTools.Field(dc, "flight")?.SetValue(closure, flight);
            AccessTools.Field(dc, "target")?.SetValue(closure, target);
            AccessTools.Field(dc, "aircraft")?.SetValue(closure, aircraft);
            AccessTools.Field(dc, "map")?.SetValue(closure, map);
            AccessTools.DeclaredMethod(dc, "<OrderFlight>b__0")?.Invoke(closure, new object[] { center });
        }

        private static bool PreVehicleDeliverySpot(object __instance, IntVec3 c)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var bill = fDesigSpotBill.GetValue(__instance) as Bill;
            var bench = bill?.billStack?.billGiver as Thing;
            if (bench == null) return true;
            int idx = bill.billStack.IndexOf(bill);
            if (idx < 0) return true;
            var rot = (Rot4)fDesigSpotRot.GetValue(__instance);
            SyncVehicleDeliverySpot(bench, idx, c, rot);
            Find.DesignatorManager?.Deselect();
            return false;
        }

        private static void SyncVehicleDeliverySpot(Thing bench, int billIndex, IntVec3 cell, Rot4 rot)
        {
            var bs = (bench as IBillGiver)?.BillStack;
            if (bs == null || billIndex < 0 || billIndex >= bs.Count) return;
            var bill = bs[billIndex];
            if (bill != null && mBillAssembleSetSpot.DeclaringType.IsInstanceOfType(bill))
                mBillAssembleSetSpot.Invoke(bill, new object[] { cell, rot });
        }

        private static bool PreAddBillPostfixIssuerOnly()
            => !MP.IsInMultiplayer || MP.IsExecutingSyncCommandIssuedBySelf;

        private static bool PreVehicleEnergyDevFull(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncVehicleEnergyDevFull(__instance.parent);
            return false;
        }

        private static void SyncVehicleEnergyDevFull(ThingWithComps vehicle)
        {
            var comp = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleEnergy);
            if (comp == null) return;
            float cap = (float)pEnergyCapacity.GetValue(comp);
            mEnergySetEnergy.Invoke(comp, new object[] { cap });
            mEnergyUpdateDepleted?.Invoke(comp, null);
        }

        private static bool PreVehicleEnergyDevDrain(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncVehicleEnergyDevDrain(__instance.parent);
            return false;
        }

        private static void SyncVehicleEnergyDevDrain(ThingWithComps vehicle)
        {
            var comp = Wave3aUtil.FindCompOfType(vehicle, tCompVehicleEnergy);
            if (comp == null) return;
            float cur = (float)pEnergyValue.GetValue(comp);
            mEnergyDrain.Invoke(comp, new object[] { cur });
        }

        // --- CohesionUtility static reset ---
        private static void ResetCohesionStatics()
        {
            if (tCohesionUtility == null) return;
            foreach (var name in new[] { "judgements", "readyLeaders", "rosters", "ranges", "kinMasks" })
            {
                var f = AccessTools.Field(tCohesionUtility, name);
                if (f?.GetValue(null) is IDictionary d) d.Clear();
            }
            AccessTools.Field(tCohesionUtility, "judgedTick")?.SetValue(null, -1);
            AccessTools.Field(tCohesionUtility, "cachedTick")?.SetValue(null, -1);
        }
    }

    // =========================================================================
    // 3. toxicbuckle565.imperialknightsoftherim (LocalImperialKnights)
    //    (Note: Building_LandingPad.get_Away & KnightDropFaller.DrawAt already
    //     patched in FieldV2GoreClockFixes.cs — NOT double-patched here!)
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    public class FieldV2Wave3aLik
    {
        private const string Tag = "[MPCompat - Wave3A LIK] ";

        // SpiritUtil & PilotTraining read-only UI guards
        private static Type tCompKnightHead;
        private static FieldInfo fHeadSpirit, fSpiritLastRiteTick, fSpiritTemper;
        private static MethodInfo mSpiritNeglectDays, mTollIntegrity, mPilotingLevel, mHangarGeoAllDefs;
        private static PropertyInfo pSpiritNoHangarYet;
        private static HediffDef hdThroneBonded;

        // ShouldSpawnMotesAt deterministic transpiler for combat sim methods
        private static readonly MethodInfo MShouldSpawnMotesVec3 = AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(Vector3), typeof(Map), typeof(bool) });
        private static readonly MethodInfo MShouldSpawnMotesInt3 = AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(IntVec3), typeof(Map), typeof(bool) });
        private static readonly MethodInfo MShouldSpawnMotesVec2 = AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(Vector3), typeof(Map) });
        private static readonly MethodInfo MShouldSpawnMotesInt2 = AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(IntVec3), typeof(Map) });
        private static readonly MethodInfo MLikMotesVec3 = AccessTools.Method(typeof(FieldV2Wave3aLik), nameof(LikShouldSpawnMotesVec3));
        private static readonly MethodInfo MLikMotesInt3 = AccessTools.Method(typeof(FieldV2Wave3aLik), nameof(LikShouldSpawnMotesInt3));
        private static readonly MethodInfo MLikMotesVec2 = AccessTools.Method(typeof(FieldV2Wave3aLik), nameof(LikShouldSpawnMotesVec2));
        private static readonly MethodInfo MLikMotesInt2 = AccessTools.Method(typeof(FieldV2Wave3aLik), nameof(LikShouldSpawnMotesInt2));

        // Gravity.ImpactFx helpers
        private static MethodInfo mGravF, mGlowFlash, mShotFxShake;

        // KnightLight local ID override
        private static FieldInfo fUseLocalIdsOverride;

        // 2x-rewrite UI syncs
        private static MethodInfo mPadCraftGet, mPadOrder, mPadCancelOrder, mPadFinish;
        private static FieldInfo fPadNeedsRearm;
        private static MethodInfo mThunderhawkOrderOf, mSupportBegin;
        private static Type tMcKnightRecovery;
        private static FieldInfo fKnightRecoveryOrders;
        private static Type tAttackKind, tThunderhawkSupport;
        private static MethodInfo mSupportCall, mSupportReturnHome;
        private static MethodInfo mKnightDeployStart, mThunderhawkStart;
        private static Type tVehiclePawn, tPaintChoice, tKnightSticker;
        private static FieldInfo fPcOne, fPcTwo, fPcThree, fPcStickers;
        private static MethodInfo mCraftSetPaint;
        private static MethodInfo mManufCancelForging, mManufFinishInstantly;
        private static FieldInfo fDlgManufM, fDlgManufPick, fDlgManufMode, fDlgManufAmount;
        private static FieldInfo fDlgManufQueueThis, fDlgManufQueueBill;
        private static MethodInfo mInstantForge, mInstantService, mHangarComplete;
        private static Type tChoiceLetterAcastus;
        private static FieldInfo fAcastusFaction, fAcastusRequester, fAcastusMap, fAcastusPoints;
        private static FieldInfo fAcastusPending, fAcastusBosses;
        private static MethodInfo mAcastusBegin;
        private static PropertyInfo pAcastusComp;
        private static MethodInfo mSpiritInstallRelic, mStowedClimbOut, mPilotDevBond;

        // Static reset targets
        private static readonly List<(FieldInfo field, object resetVal)> LikStaticResets = new List<(FieldInfo, object)>();

        public FieldV2Wave3aLik(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aLik);

            // 1. UI-Inspect / UI-Menu read-only guards (SpiritUtil & PilotTraining)
            try
            {
                tCompKnightHead = AccessTools.TypeByName("LIK.CompKnightHead");
                var tSpiritUtil = AccessTools.TypeByName("LIK.SpiritUtil");
                var tSpirit = AccessTools.TypeByName("LIK.MachineSpirit");
                if (tCompKnightHead != null && tSpiritUtil != null && tSpirit != null)
                {
                    fHeadSpirit = AccessTools.Field(tCompKnightHead, "spirit");
                    fSpiritLastRiteTick = AccessTools.Field(tSpirit, "lastRiteTick");
                    fSpiritTemper = AccessTools.Field(tSpirit, "temper");
                    mSpiritNeglectDays = AccessTools.DeclaredMethod(tSpiritUtil, "NeglectDays");
                    pSpiritNoHangarYet = AccessTools.Property(tSpiritUtil, "NoHangarYet");
                    mTollIntegrity = AccessTools.DeclaredMethod("LIK.TollUtil:Integrity");

                    var mOf = AccessTools.DeclaredMethod(tSpiritUtil, "Of");
                    if (mOf != null && fHeadSpirit != null)
                    {
                        Track2SMF.Patch(mOf, me, prefix: nameof(PreSpiritOfReadOnlyUi), label: "LIK SpiritUtil.Of");
                        patched++;
                    }
                    var mSullen = AccessTools.DeclaredMethod(tSpiritUtil, "Sullen");
                    if (mSullen != null && fSpiritLastRiteTick != null && fSpiritTemper != null && mSpiritNeglectDays != null && pSpiritNoHangarYet != null && mTollIntegrity != null)
                    {
                        Track2SMF.Patch(mSullen, me, prefix: nameof(PreSpiritSullenReadOnlyUi), label: "LIK SpiritUtil.Sullen");
                        patched++;
                    }
                    mHangarGeoAllDefs = AccessTools.DeclaredPropertyGetter("LIK.HangarGeo:AllDefs");
                    var mNoHangarGetter = pSpiritNoHangarYet?.GetGetMethod(true);
                    if (mNoHangarGetter != null && mHangarGeoAllDefs != null)
                    {
                        Track2SMF.Patch(mNoHangarGetter, me, prefix: nameof(PreSpiritNoHangarYetReadOnlyUi), label: "LIK SpiritUtil.get_NoHangarYet");
                        patched++;
                    }
                }

                var mBonded = AccessTools.DeclaredMethod("LIK.PilotTraining:Bonded");
                mPilotingLevel = AccessTools.DeclaredMethod("LIK.PilotingUtil:Level");
                if (mBonded != null && mPilotingLevel != null)
                {
                    Track2SMF.Patch(mBonded, me, prefix: nameof(PrePilotBondedReadOnlyUi), label: "LIK PilotTraining.Bonded");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Spirit/Pilot UI-inspect guard failed: " + ex); }

            // 2. Rand isolation (purely visual helpers) + ShouldSpawnMotesAt determinism (combat sim methods) + Gravity.ImpactFx + CameraDriver null-guards
            try
            {
                var randTargets = new[]
                {
                    "LIK.KnightThunderhawk:Dust",
                    "LIK.MapComponent_ShotFx:MapComponentTick",
                    "LIK.ShotFx:ChargeInner",
                    "LIK.ShotFx:TrailInner",
                    "LIK.ShotFx:MuzzleInner",
                    "LIK.ShotFx:Blast",
                    "LIK.ShotFx:Hit",
                    "LIK.ShotFx:Melt",
                    "LIK.ShotFx:BoltPublic",
                    "LIK.KnightEffects:Slash",
                    "LIK.KnightEffects:ArcSlash",
                    "LIK.KnightEffects:HitBurst",
                    "LIK.KnightEffects:TickBurns",
                    "LIK.KnightEffects:TickGrinds",
                    "LIK.KnightEffects:ElectricFlash",
                    "LIK.GlowFx:Flash",
                    "LIK.GlowFx:Fire",
                    "LIK.GlowFx:Lightning",
                    "LIK.TurretMotion:Tick",
                    "LIK.TurretMotion:ThrustTick",
                    "LIK.ConversionBeam:Fizzle",
                    "LIK.IonShield:BlockFx",
                    "LIK.MapComponent_HarpoonTether:MapComponentTick",
                    "LIK.Gravity:Pulse",
                    "LIK.Gravity:Affected",
                };
                for (int i = 0; i < randTargets.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(randTargets[i]);
                    if (m != null && Track2SMF.PatchPushPopRandMp(m, "LIK " + randTargets[i]))
                        patched++;
                }

                // F6: Combat sim methods keep authentic main-sim RNG; make ShouldSpawnMotesAt deterministic (true) in MP so flecks never diverge RNG across viewports
                var combatMoteTargets = new[]
                {
                    "LIK.KnightRam:Ram",
                    "LIK.QuestorisWeapons:Hurl",
                    "LIK.QuestorisWeapons:GravPin",
                    "LIK.DominusWeapons:Thundershock",
                    "LIK.DominusWeapons:HazardCheck",
                    "LIK.ArmigerWeapons:Deflagrate",
                    "LIK.ArmigerWeapons:Fizzle",
                    "LIK.Projectile_KnightMelee:ArcStrike",
                    "LIK.KnightEffects:MassReactive",
                    "LIK.KnightEffects:Exoshock",
                    "LIK.ConversionBeam:Flash",
                };
                for (int i = 0; i < combatMoteTargets.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(combatMoteTargets[i]);
                    if (m != null && Track2SMF.Patch(m, me, transpiler: nameof(TranspileLikShouldSpawnMotesTrue), label: "LIK motes " + combatMoteTargets[i]))
                        patched++;
                }

                var mGravImpactFx = AccessTools.DeclaredMethod("LIK.Gravity:ImpactFx");
                mGravF = AccessTools.DeclaredMethod("LIK.Gravity:F");
                mGlowFlash = AccessTools.DeclaredMethod("LIK.GlowFx:Flash");
                mShotFxShake = AccessTools.DeclaredMethod("LIK.ShotFx:Shake");
                if (mGravImpactFx != null)
                {
                    Track2SMF.Patch(mGravImpactFx, me, prefix: nameof(PreGravityImpactFx), label: "LIK Gravity.ImpactFx");
                    patched++;
                }

                // Null-guard Find.CameraDriver.shaker.DoShake
                var shakeTargets = new[]
                {
                    "LIK.KnightDropFaller:Impact",
                    "LIK.ShotFx:Shake",
                    "LIK.ThunderhawkSupport:GunRun",
                    "LIK.ThunderhawkSupport:Broadside",
                    "LIK.ThunderhawkSupport:Fan",
                    "LIK.ThunderhawkSupport:Blast",
                };
                for (int i = 0; i < shakeTargets.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(shakeTargets[i]);
                    if (m != null && Wave3aUtil.PatchNullSafeCameraShake(m, "LIK shake " + shakeTargets[i]))
                        patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Rand/Gravity/Shake block failed: " + ex); }

            // 3. MapComponent_KnightLight.Get local ThingID + Rand isolation
            try
            {
                fUseLocalIdsOverride = AccessTools.Field("Multiplayer.Client.Patches.UniqueIdsPatch:useLocalIdsOverride");
                var mKnightLightGet = AccessTools.DeclaredMethod("LIK.MapComponent_KnightLight:Get");
                if (mKnightLightGet != null && fUseLocalIdsOverride != null)
                {
                    Track2SMF.Patch(mKnightLightGet, me, prefix: nameof(PreKnightLightGet), finalizer: nameof(FinKnightLightGet), label: "LIK MapComponent_KnightLight.Get");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "KnightLight block failed: " + ex); }

            // 4. 2x-Rewrite UI Syncs & DebugSettings.fastCrafting ignore
            try
            {
                tVehiclePawn = AccessTools.TypeByName("Vehicles.VehiclePawn");

                // Building_LandingPad
                var tPad = AccessTools.TypeByName("LIK.Building_LandingPad");
                mPadCraftGet = AccessTools.DeclaredMethod("LIK.PadCraft:Get");
                if (tPad != null)
                {
                    mPadOrder = AccessTools.DeclaredMethod(tPad, "Order");
                    mPadCancelOrder = AccessTools.DeclaredMethod(tPad, "CancelOrder");
                    mPadFinish = AccessTools.DeclaredMethod(tPad, "Finish");
                    fPadNeedsRearm = AccessTools.Field(tPad, "needsRearm");
                    mThunderhawkOrderOf = AccessTools.DeclaredMethod("LIK.ThunderhawkUtil:OrderOf", new[] { tPad });
                    tMcKnightRecovery = AccessTools.TypeByName("LIK.MapComponent_KnightRecovery");
                    fKnightRecoveryOrders = tMcKnightRecovery == null ? null : AccessTools.Field(tMcKnightRecovery, "orders");
                    if (tMcKnightRecovery == null || fKnightRecoveryOrders == null)
                        Log.Warning(Tag + "Missing LIK.MapComponent_KnightRecovery.orders symbol; SyncPadCancelFlight will be a no-op.");

                    if (mPadOrder != null && mPadCraftGet != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPadOrder));
                        Track2SMF.Patch(mPadOrder, me, prefix: nameof(PrePadOrder), label: "LIK Building_LandingPad.Order");
                        patched++;
                    }
                    if (mPadCancelOrder != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPadCancelOrder)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mPadCancelOrder, me, prefix: nameof(PrePadCancelOrder), label: "LIK Building_LandingPad.CancelOrder");
                        patched++;
                    }
                    if (mPadFinish != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPadFinish)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mPadFinish, me, prefix: nameof(PrePadFinish), label: "LIK Building_LandingPad.Finish");
                        patched++;
                    }
                    var dc54 = tPad.GetNestedType("<>c__DisplayClass54_0", BindingFlags.NonPublic | BindingFlags.Public);
                    if (dc54 != null)
                    {
                        var mCancelFlight = AccessTools.DeclaredMethod(dc54, "<CraftGizmos>b__1");
                        if (mCancelFlight != null && mThunderhawkOrderOf != null)
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncPadCancelFlight)).CancelIfAnyArgNull();
                            Track2SMF.Patch(mCancelFlight, me, prefix: nameof(PrePadCancelFlight), label: "LIK Building_LandingPad.<CraftGizmos>b__1");
                            patched++;
                        }
                        var mInstantRearm = AccessTools.DeclaredMethod(dc54, "<CraftGizmos>b__0");
                        if (mInstantRearm != null && fPadNeedsRearm != null)
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncPadInstantRearm)).CancelIfAnyArgNull();
                            Track2SMF.Patch(mInstantRearm, me, prefix: nameof(PrePadInstantRearm), label: "LIK Building_LandingPad.<CraftGizmos>b__0");
                            patched++;
                        }
                    }
                }

                // SupportUtil & ThunderhawkSupport
                mSupportBegin = AccessTools.DeclaredMethod("LIK.SupportUtil:Begin");
                if (mSupportBegin != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSupportBegin));
                    Track2SMF.Patch(mSupportBegin, me, prefix: nameof(PreSupportBegin), label: "LIK SupportUtil.Begin");
                    patched++;
                }

                tThunderhawkSupport = AccessTools.TypeByName("LIK.ThunderhawkSupport");
                tAttackKind = AccessTools.TypeByName("LIK.AttackKind");
                if (tThunderhawkSupport != null)
                {
                    mSupportCall = AccessTools.DeclaredMethod(tThunderhawkSupport, "Call");
                    mSupportReturnHome = AccessTools.DeclaredMethod(tThunderhawkSupport, "ReturnHome");
                    if (mSupportCall != null && tAttackKind != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSupportCall)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mSupportCall, me, prefix: nameof(PreSupportCall), label: "LIK ThunderhawkSupport.Call");
                        patched++;
                    }
                    if (mSupportReturnHome != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSupportReturnHome));
                        Track2SMF.Patch(mSupportReturnHome, me, prefix: nameof(PreSupportReturnHome), label: "LIK ThunderhawkSupport.ReturnHome");
                        patched++;
                    }
                }

                // KnightDeploy & ThunderhawkUtil
                mKnightDeployStart = AccessTools.DeclaredMethod("LIK.KnightDeploy:Start");
                if (mKnightDeployStart != null && tVehiclePawn != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncKnightDeployStart));
                    Track2SMF.Patch(mKnightDeployStart, me, prefix: nameof(PreKnightDeployStart), label: "LIK KnightDeploy.Start");
                    patched++;
                }
                mThunderhawkStart = AccessTools.DeclaredMethod("LIK.ThunderhawkUtil:Start");
                if (mThunderhawkStart != null && tVehiclePawn != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncThunderhawkStart));
                    Track2SMF.Patch(mThunderhawkStart, me, prefix: nameof(PreThunderhawkStart), label: "LIK ThunderhawkUtil.Start");
                    patched++;
                }

                // Building_ThunderhawkCraft.SetPaint
                tPaintChoice = AccessTools.TypeByName("LIK.PaintChoice");
                tKnightSticker = AccessTools.TypeByName("LIK.KnightSticker");
                mCraftSetPaint = AccessTools.DeclaredMethod("LIK.Building_ThunderhawkCraft:SetPaint");
                if (mCraftSetPaint != null && tPaintChoice != null)
                {
                    fPcOne = AccessTools.Field(tPaintChoice, "one");
                    fPcTwo = AccessTools.Field(tPaintChoice, "two");
                    fPcThree = AccessTools.Field(tPaintChoice, "three");
                    fPcStickers = AccessTools.Field(tPaintChoice, "stickers");
                    if (fPcOne != null && fPcTwo != null && fPcThree != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCraftSetPaint)).ExposeParameter(4);
                        Track2SMF.Patch(mCraftSetPaint, me, prefix: nameof(PreCraftSetPaint), label: "LIK Building_ThunderhawkCraft.SetPaint");
                        patched++;
                    }
                }

                // Building_Manufactorum & Dialog_Manufactorum & InstantBuild
                var tManuf = AccessTools.TypeByName("LIK.Building_Manufactorum");
                if (tManuf != null)
                {
                    mManufCancelForging = AccessTools.DeclaredMethod(tManuf, "CancelForging");
                    mManufFinishInstantly = AccessTools.DeclaredMethod(tManuf, "FinishInstantly");
                    var mForgeTick = AccessTools.DeclaredMethod(tManuf, "ForgeTick");
                    if (mManufCancelForging != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncManufCancelForging)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mManufCancelForging, me, prefix: nameof(PreManufCancelForging), label: "LIK Building_Manufactorum.CancelForging");
                        patched++;
                    }
                    if (mManufFinishInstantly != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncManufFinishInstantly)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mManufFinishInstantly, me, prefix: nameof(PreManufFinishInstantly), label: "LIK Building_Manufactorum.FinishInstantly");
                        patched++;
                    }
                    if (mForgeTick != null)
                    {
                        Track2SMF.Patch(mForgeTick, me, transpiler: nameof(TranspileIgnoreFastCraftingInMp), label: "LIK Building_Manufactorum.ForgeTick");
                        patched++;
                    }
                }

                var tDlgManuf = AccessTools.TypeByName("LIK.Dialog_Manufactorum");
                if (tDlgManuf != null)
                {
                    fDlgManufM = AccessTools.Field(tDlgManuf, "m");
                    fDlgManufPick = AccessTools.Field(tDlgManuf, "pick");
                    fDlgManufMode = AccessTools.Field(tDlgManuf, "mode");
                    fDlgManufAmount = AccessTools.Field(tDlgManuf, "amount");
                    var mAddToQueue = AccessTools.DeclaredMethod(tDlgManuf, "AddToQueue");
                    if (mAddToQueue != null && fDlgManufM != null && fDlgManufPick != null && fDlgManufMode != null && fDlgManufAmount != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncManufAddToQueue));
                        Track2SMF.Patch(mAddToQueue, me, prefix: nameof(PreManufAddToQueue), label: "LIK Dialog_Manufactorum.AddToQueue");
                        patched++;
                    }

                    var dc48 = tDlgManuf.GetNestedType("<>c__DisplayClass48_0", BindingFlags.NonPublic | BindingFlags.Public);
                    if (dc48 != null && fDlgManufM != null)
                    {
                        fDlgManufQueueThis = AccessTools.Field(dc48, "<>4__this");
                        fDlgManufQueueBill = AccessTools.Field(dc48, "b");
                        if (fDlgManufQueueThis != null && fDlgManufQueueBill != null)
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncManufQueueOp)).CancelIfAnyArgNull();
                            var mUp = AccessTools.DeclaredMethod(dc48, "<QueueRow>b__1");
                            var mDown = AccessTools.DeclaredMethod(dc48, "<QueueRow>b__2");
                            var mSusp = AccessTools.DeclaredMethod(dc48, "<QueueRow>b__3");
                            var mDel = AccessTools.DeclaredMethod(dc48, "<QueueRow>b__4");
                            if (mUp != null) { Track2SMF.Patch(mUp, me, prefix: nameof(PreManufQueueUp), label: "LIK Dialog_Manufactorum.<QueueRow>b__1"); patched++; }
                            if (mDown != null) { Track2SMF.Patch(mDown, me, prefix: nameof(PreManufQueueDown), label: "LIK Dialog_Manufactorum.<QueueRow>b__2"); patched++; }
                            if (mSusp != null) { Track2SMF.Patch(mSusp, me, prefix: nameof(PreManufQueueSuspend), label: "LIK Dialog_Manufactorum.<QueueRow>b__3"); patched++; }
                            if (mDel != null) { Track2SMF.Patch(mDel, me, prefix: nameof(PreManufQueueDelete), label: "LIK Dialog_Manufactorum.<QueueRow>b__4"); patched++; }
                        }
                    }
                }

                mInstantForge = AccessTools.DeclaredMethod("LIK.InstantBuild:Forge");
                if (mInstantForge != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncInstantForge)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mInstantForge, me, prefix: nameof(PreInstantForge), label: "LIK InstantBuild.Forge");
                    patched++;
                }
                mInstantService = AccessTools.DeclaredMethod("LIK.InstantBuild:Service");
                if (mInstantService != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncInstantService)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mInstantService, me, prefix: nameof(PreInstantService), label: "LIK InstantBuild.Service");
                    patched++;
                }

                mHangarComplete = AccessTools.DeclaredMethod("LIK.Building_KnightHangar:Complete");
                if (mHangarComplete != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncHangarComplete));
                    Track2SMF.Patch(mHangarComplete, me, prefix: nameof(PreHangarComplete), label: "LIK Building_KnightHangar.Complete");
                    patched++;
                }

                // ChoiceLetter_AcastusChallenge -> AcastusBoss.Begin (no null-letter early return!)
                tChoiceLetterAcastus = AccessTools.TypeByName("LIK.ChoiceLetter_AcastusChallenge");
                var tAcastusBoss = AccessTools.TypeByName("LIK.AcastusBoss");
                if (tChoiceLetterAcastus != null && tAcastusBoss != null)
                {
                    fAcastusFaction = AccessTools.Field(tChoiceLetterAcastus, "faction");
                    fAcastusRequester = AccessTools.Field(tChoiceLetterAcastus, "requester");
                    fAcastusMap = AccessTools.Field(tChoiceLetterAcastus, "map");
                    fAcastusPoints = AccessTools.Field(tChoiceLetterAcastus, "points");
                    mAcastusBegin = AccessTools.DeclaredMethod(tAcastusBoss, "Begin");
                    pAcastusComp = AccessTools.Property(tAcastusBoss, "Comp");
                    var tGcAcastus = AccessTools.TypeByName("LIK.GameComponent_AcastusBoss");
                    fAcastusPending = tGcAcastus == null ? null : AccessTools.Field(tGcAcastus, "pending");
                    fAcastusBosses = tGcAcastus == null ? null : AccessTools.Field(tGcAcastus, "bosses");
                    var mAcc = AccessTools.DeclaredMethod(tChoiceLetterAcastus, "<get_Choices>b__5_0");
                    var mDec = AccessTools.DeclaredMethod(tChoiceLetterAcastus, "<get_Choices>b__5_1");
                    if (mAcc != null && mDec != null && mAcastusBegin != null && fAcastusFaction != null && fAcastusMap != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAcastusChoice));
                        Track2SMF.Patch(mAcc, me, prefix: nameof(PreAcastusAccept), label: "LIK ChoiceLetter_AcastusChallenge.<get_Choices>b__5_0");
                        Track2SMF.Patch(mDec, me, prefix: nameof(PreAcastusDecline), label: "LIK ChoiceLetter_AcastusChallenge.<get_Choices>b__5_1");
                        patched += 2;
                    }
                }

                // SpiritUtil.InstallRelic, StowedPilot.ClimbOut, PilotTraining.DevBond
                mSpiritInstallRelic = AccessTools.DeclaredMethod("LIK.SpiritUtil:InstallRelic");
                if (mSpiritInstallRelic != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSpiritInstallRelic)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mSpiritInstallRelic, me, prefix: nameof(PreSpiritInstallRelic), label: "LIK SpiritUtil.InstallRelic");
                    patched++;
                }
                mStowedClimbOut = AccessTools.DeclaredMethod("LIK.StowedPilot:ClimbOut");
                if (mStowedClimbOut != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncStowedClimbOut)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mStowedClimbOut, me, prefix: nameof(PreStowedClimbOut), label: "LIK StowedPilot.ClimbOut");
                    patched++;
                }
                mPilotDevBond = AccessTools.DeclaredMethod("LIK.PilotTraining:DevBond");
                if (mPilotDevBond != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncPilotDevBond)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mPilotDevBond, me, prefix: nameof(PrePilotDevBond), label: "LIK PilotTraining.DevBond");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "UI sync block failed: " + ex); }

            // 5. Reset all 13 new static collections/fields on game load
            try
            {
                var resetSpecs = new (string type, string field, object resetVal)[]
                {
                    ("LIK.Gravity", "fields", null),
                    ("LIK.FirePools", "pools", null),
                    ("LIK.KnightEffects", "grinds", null),
                    ("LIK.KnightEffects", "burns", null),
                    ("LIK.TurretMotion", "active", null),
                    ("LIK.GameComponent_LIKDeferred", "queue", null),
                    ("LIK.GameComponent_LIKTimer", "due", null),
                    ("LIK.GameComponent_KnightRaidFollow", "Firing", false),
                    ("LIK.GameComponent_KnightRaidFollow", "FiringWalkers", null),
                    ("LIK.SpiritUtil", "noHangarTick", -99999),
                    ("LIK.SpiritUtil", "noHangarCache", false),
                    ("LIK.SpiritUtil", "lastResistMsg", null),
                    ("LIK.SpiritTick", "lastDest", null),
                    ("LIK.IonShield", "saidAt", null),
                    ("LIK.Meltdown", "devNextSaved", false),
                    ("LIK.MapComponent_ShotFx", "lastRoofMessage", -999f),
                };
                for (int i = 0; i < resetSpecs.Length; i++)
                {
                    var f = AccessTools.Field(resetSpecs[i].type + ":" + resetSpecs[i].field);
                    if (f != null) LikStaticResets.Add((f, resetSpecs[i].resetVal));
                }
                if (LikStaticResets.Count > 0)
                {
                    Track2SMF.RegisterReset(ResetLikStatics);
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Static reset block failed: " + ex); }

            Log.Message($"{Tag}installed {patched} Wave 3A patches ({LikStaticResets.Count} static resets).");
        }

        // --- UI-inspect read-only guards ---
        private static bool PreSpiritOfReadOnlyUi(ThingWithComps v, ref object __result)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            var comp = Wave3aUtil.FindCompOfType(v, tCompKnightHead);
            __result = comp == null ? null : fHeadSpirit.GetValue(comp);
            return false;
        }

        private static bool PreSpiritSullenReadOnlyUi(object sp, object v, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || sp == null || Find.TickManager == null) return true;
            int lastRite = (int)fSpiritLastRiteTick.GetValue(sp);
            if (lastRite >= 0) return true; // no mutation will occur
            int now = Find.TickManager.TicksGame;
            float neglect = (float)mSpiritNeglectDays.Invoke(null, new[] { fSpiritTemper.GetValue(sp) });
            bool noHangar = (bool)pSpiritNoHangarYet.GetValue(null);
            float days = (float)(now - now) / 60000f;
            __result = days > neglect * (noHangar ? 2f : 1f) || (float)mTollIntegrity.Invoke(null, new[] { v }) < 0.4f;
            return false;
        }

        private static bool PreSpiritNoHangarYetReadOnlyUi(ref bool __result)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            bool hasHangar = false;
            var maps = Find.Maps;
            var defs = mHangarGeoAllDefs?.Invoke(null, null) as IList;
            var pf = Faction.OfPlayerSilentFail;
            if (maps != null && defs != null && pf != null)
            {
                for (int m = 0; m < maps.Count && !hasHangar; m++)
                {
                    var lister = maps[m]?.listerThings;
                    if (lister == null) continue;
                    for (int d = 0; d < defs.Count && !hasHangar; d++)
                    {
                        if (!(defs[d] is ThingDef td)) continue;
                        var list = lister.ThingsOfDef(td);
                        for (int t = 0; t < list.Count; t++)
                        {
                            if (list[t]?.Faction == pf) { hasHangar = true; break; }
                        }
                    }
                }
            }
            __result = !hasHangar;
            return false;
        }

        private static bool LikShouldSpawnMotesVec3(Vector3 loc, Map map, bool drawOffscreen)
            => MP.IsInMultiplayer || loc.ShouldSpawnMotesAt(map, drawOffscreen);

        private static bool LikShouldSpawnMotesInt3(IntVec3 loc, Map map, bool drawOffscreen)
            => MP.IsInMultiplayer || loc.ShouldSpawnMotesAt(map, drawOffscreen);

        private static bool LikShouldSpawnMotesVec2(Vector3 loc, Map map)
            => MP.IsInMultiplayer || loc.ShouldSpawnMotesAt(map);

        private static bool LikShouldSpawnMotesInt2(IntVec3 loc, Map map)
            => MP.IsInMultiplayer || loc.ShouldSpawnMotesAt(map);

        private static IEnumerable<CodeInstruction> TranspileLikShouldSpawnMotesTrue(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MShouldSpawnMotesVec3 != null && ci.Calls(MShouldSpawnMotesVec3))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MLikMotesVec3;
                }
                else if (MShouldSpawnMotesInt3 != null && ci.Calls(MShouldSpawnMotesInt3))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MLikMotesInt3;
                }
                else if (MShouldSpawnMotesVec2 != null && ci.Calls(MShouldSpawnMotesVec2))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MLikMotesVec2;
                }
                else if (MShouldSpawnMotesInt2 != null && ci.Calls(MShouldSpawnMotesInt2))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MLikMotesInt2;
                }
                yield return ci;
            }
        }

        private static bool PrePilotBondedReadOnlyUi(Pawn p, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            if (p?.health?.hediffSet == null) { __result = false; return false; }
            if (hdThroneBonded == null) hdThroneBonded = DefDatabase<HediffDef>.GetNamedSilentFail("LIK_ThroneBonded");
            if (hdThroneBonded != null && p.health.hediffSet.HasHediff(hdThroneBonded)) { __result = true; return false; }
            __result = (int)mPilotingLevel.Invoke(null, new object[] { p }) > 7;
            return false;
        }

        // --- Gravity.ImpactFx: unconditional sim filth + isolated flecks ---
        private static bool PreGravityImpactFx(Map map, Vector3 pos, float r)
        {
            if (!MP.IsInMultiplayer || map == null) return true;

            // 1. Unconditional deterministic sim filth spawn using main RNG
            var rubbleDef = DefDatabase<ThingDef>.GetNamedSilentFail("Filth_RubbleRock");
            if (rubbleDef != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    IntVec3 c = (pos + Gen.RandomHorizontalVector(r * 0.7f)).ToIntVec3();
                    if (c.InBounds(map) && c.Walkable(map))
                        FilthMaker.TryMakeFilth(c, map, rubbleDef);
                }
            }

            // 2. View-gated purely visual flecks isolated from main RNG
            if (pos.ShouldSpawnMotesAt(map))
            {
                Rand.PushState(Gen.HashCombineInt(Find.TickManager?.TicksGame ?? 0, pos.ToIntVec3().GetHashCode()));
                try
                {
                    mGlowFlash?.Invoke(null, new object[] { pos, map, 10f + r * 4f });
                    var fGlow = mGravF?.Invoke(null, new object[] { "LIK_ChargeGlow" }) as FleckDef;
                    if (fGlow != null)
                    {
                        var d = FleckMaker.GetDataStatic(pos, map, fGlow, 4f + r * 1.5f);
                        d.instanceColor = new Color(0.75f, 0.5f, 1f, 0.9f);
                        map.flecks.CreateFleck(d);
                    }
                    var fShock = mGravF?.Invoke(null, new object[] { "LIK_Shockwave_L" }) as FleckDef;
                    if (fShock != null) FleckMaker.Static(pos, map, fShock);
                    var fCrack = mGravF?.Invoke(null, new object[] { "GroundCrack" }) as FleckDef;
                    for (int i = 0; fCrack != null && i < 4; i++)
                    {
                        var d = FleckMaker.GetDataStatic(pos + Gen.RandomHorizontalVector(r * 0.5f), map, fCrack, 1.8f + r * 0.5f);
                        d.rotation = Rand.Range(0f, 360f);
                        map.flecks.CreateFleck(d);
                    }
                    var fDust = mGravF?.Invoke(null, new object[] { "DustPuff" }) as FleckDef;
                    for (int i = 0; fDust != null && i < 16; i++)
                    {
                        float ang = 22.5f * i + Rand.Range(-8f, 8f);
                        Vector3 p = pos + Vector3.forward.RotatedBy(ang) * Rand.Range(0.4f, r * 0.6f);
                        if (p.InBounds(map))
                        {
                            var d = FleckMaker.GetDataStatic(p, map, fDust, Rand.Range(1.4f, 2.2f));
                            d.velocityAngle = ang;
                            d.velocitySpeed = Rand.Range(2.5f, 4.5f);
                            d.instanceColor = new Color(0.45f, 0.42f, 0.4f, 0.75f);
                            map.flecks.CreateFleck(d);
                        }
                    }
                }
                finally { Rand.PopState(); }
            }

            mShotFxShake?.Invoke(null, new object[] { pos, map, 6f });
            return false;
        }

        // --- KnightLight local ID & Rand isolation ---
        private struct KnightLightState
        {
            public bool Active;
            public bool PrevLocalIds;
        }

        private static void PreKnightLightGet(out KnightLightState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || fUseLocalIdsOverride == null) return;
            __state = new KnightLightState
            {
                Active = true,
                PrevLocalIds = (bool)fUseLocalIdsOverride.GetValue(null),
            };
            fUseLocalIdsOverride.SetValue(null, true);
            Rand.PushState(unchecked((int)0x1F123BB5));
        }

        private static Exception FinKnightLightGet(Exception __exception, KnightLightState __state)
        {
            if (__state.Active)
            {
                Rand.PopState();
                fUseLocalIdsOverride.SetValue(null, __state.PrevLocalIds);
            }
            return __exception;
        }

        // --- LandingPad & Support & Deploy & Thunderhawk UI syncs ---
        private static bool PrePadOrder(Thing __instance, object c)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || c == null) return true;
            var key = AccessTools.Field(c.GetType(), "key")?.GetValue(c) as string;
            if (key.NullOrEmpty()) return true;
            SyncPadOrder(__instance, key);
            return false;
        }

        private static void SyncPadOrder(Thing pad, string craftKey)
        {
            if (pad == null || pad.Destroyed || craftKey.NullOrEmpty()) return;
            var craft = mPadCraftGet?.Invoke(null, new object[] { craftKey });
            if (craft != null) mPadOrder?.Invoke(pad, new[] { craft });
        }

        private static bool PrePadCancelOrder(Thing __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncPadCancelOrder(__instance);
            return false;
        }

        private static void SyncPadCancelOrder(Thing pad)
        {
            if (pad != null && !pad.Destroyed) mPadCancelOrder?.Invoke(pad, null);
        }

        private static bool PrePadFinish(Thing __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncPadFinish(__instance);
            return false;
        }

        private static void SyncPadFinish(Thing pad)
        {
            if (pad != null && !pad.Destroyed) mPadFinish?.Invoke(pad, null);
        }

        private static bool PrePadCancelFlight(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pad = AccessTools.Field(__instance.GetType(), "<>4__this")?.GetValue(__instance) as Thing;
            if (pad == null) return true;
            SyncPadCancelFlight(pad);
            return false;
        }

        private static void SyncPadCancelFlight(Thing pad)
        {
            if (pad == null || pad.Destroyed || mThunderhawkOrderOf == null || tMcKnightRecovery == null || fKnightRecoveryOrders == null) return;
            var r = mThunderhawkOrderOf.Invoke(null, new object[] { pad });
            if (r == null || Find.Maps == null) return;
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                var mc = Find.Maps[i]?.GetComponent(tMcKnightRecovery);
                if (mc != null && fKnightRecoveryOrders.GetValue(mc) is IList list)
                    list.Remove(r);
            }
        }

        private static bool PrePadInstantRearm(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pad = AccessTools.Field(__instance.GetType(), "<>4__this")?.GetValue(__instance) as Thing;
            if (pad == null) return true;
            SyncPadInstantRearm(pad);
            return false;
        }

        private static void SyncPadInstantRearm(Thing pad)
        {
            if (pad != null && !pad.Destroyed)
                fPadNeedsRearm?.SetValue(pad, false);
        }

        private static bool PreSupportBegin(Thing pad, Thing craft, Map map)
        {
            if (!Wave3aUtil.InMpUi() || map == null) return true;
            SyncSupportBegin(pad, craft, map);
            return false;
        }

        private static void SyncSupportBegin(Thing pad, Thing craft, Map map)
        {
            if (map != null && Find.Maps.Contains(map))
                mSupportBegin?.Invoke(null, new object[] { pad, craft, map });
        }

        private static bool PreSupportCall(Thing __instance, object k, IntVec3 target, Rot4 dir)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || k == null) return true;
            SyncSupportCall(__instance, Convert.ToInt32(k), target, dir);
            return false;
        }

        private static void SyncSupportCall(Thing support, int kindInt, IntVec3 target, Rot4 dir)
        {
            if (support != null && !support.Destroyed && tAttackKind != null)
                mSupportCall?.Invoke(support, new object[] { Enum.ToObject(tAttackKind, kindInt), target, dir });
        }

        private static bool PreSupportReturnHome(Thing __instance, string say)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncSupportReturnHome(__instance, say);
            return false;
        }

        private static void SyncSupportReturnHome(Thing support, string say)
        {
            if (support != null && !support.Destroyed)
                mSupportReturnHome?.Invoke(support, new object[] { say });
        }

        private static Pawn FindKnightById(int id, Map hintMap)
        {
            var p = Wave3aUtil.FindPawnByThingId(id);
            if (p != null) return p;
            var hangarT = AccessTools.TypeByName("LIK.Building_KnightHangar");
            var fStowed = hangarT == null ? null : AccessTools.Field(hangarT, "stowed");
            if (hangarT == null || fStowed == null || Find.Maps == null) return null;
            for (int m = 0; m < Find.Maps.Count; m++)
            {
                var map = Find.Maps[m];
                if (hintMap != null && map != hintMap) continue;
                var bldgs = map?.listerBuildings?.allBuildingsColonist;
                if (bldgs == null) continue;
                for (int i = 0; i < bldgs.Count; i++)
                {
                    if (!hangarT.IsInstanceOfType(bldgs[i])) continue;
                    var stowed = fStowed.GetValue(bldgs[i]) as ThingOwner;
                    if (stowed == null) continue;
                    for (int j = 0; j < stowed.Count; j++)
                        if (stowed[j] is Pawn sp && sp.thingIDNumber == id) return sp;
                }
            }
            return null;
        }

        private static bool PreKnightDeployStart(Thing pad, IList ks, List<IntVec3> deck, Map target, List<IntVec3> spots, bool west, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || pad == null || ks == null || target == null) return true;
            var ids = new List<int>(ks.Count);
            for (int i = 0; i < ks.Count; i++)
                if (ks[i] is Pawn p) ids.Add(p.thingIDNumber);
            SyncKnightDeployStart(pad, ids, deck, target, spots, west);
            __result = true;
            return false;
        }

        private static void SyncKnightDeployStart(Thing pad, List<int> knightIds, List<IntVec3> deck, Map target, List<IntVec3> spots, bool west)
        {
            if (pad == null || pad.Destroyed || knightIds == null || target == null || tVehiclePawn == null) return;
            var typed = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tVehiclePawn));
            for (int i = 0; i < knightIds.Count; i++)
            {
                var k = FindKnightById(knightIds[i], pad.Map);
                if (k != null && tVehiclePawn.IsInstanceOfType(k)) typed.Add(k);
            }
            if (typed.Count > 0)
                mKnightDeployStart?.Invoke(null, new object[] { pad, typed, deck, target, spots, west });
        }

        private static bool PreThunderhawkStart(Thing craft, IList ks, IntVec3 c, Map map, List<IntVec3> deck)
        {
            if (!Wave3aUtil.InMpUi() || craft == null || ks == null || map == null) return true;
            var ids = new List<int>(ks.Count);
            for (int i = 0; i < ks.Count; i++)
                if (ks[i] is Pawn p) ids.Add(p.thingIDNumber);
            SyncThunderhawkStart(craft, ids, c, map, deck);
            return false;
        }

        private static void SyncThunderhawkStart(Thing craft, List<int> knightIds, IntVec3 c, Map map, List<IntVec3> deck)
        {
            if (craft == null || craft.Destroyed || knightIds == null || map == null || tVehiclePawn == null) return;
            var typed = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tVehiclePawn));
            for (int i = 0; i < knightIds.Count; i++)
            {
                var k = FindKnightById(knightIds[i], null);
                if (k != null && tVehiclePawn.IsInstanceOfType(k)) typed.Add(k);
            }
            if (typed.Count > 0)
                mThunderhawkStart?.Invoke(null, new object[] { craft, typed, c, map, deck });
        }

        private static bool PreCraftSetPaint(Thing __instance, object p)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            if (p == null)
            {
                SyncCraftSetPaint(__instance, Color.white, Color.white, Color.white, new AuditT2_ImperialKnights.KnightStickerListBox(), true);
                return false;
            }
            var one = (Color)fPcOne.GetValue(p);
            var two = (Color)fPcTwo.GetValue(p);
            var three = (Color)fPcThree.GetValue(p);
            var box = new AuditT2_ImperialKnights.KnightStickerListBox();
            if (fPcStickers?.GetValue(p) is IList st)
            {
                for (int i = 0; i < st.Count; i++)
                    if (st[i] is IExposable e) box.stickers.Add(e);
            }
            SyncCraftSetPaint(__instance, one, two, three, box, false);
            return false;
        }

        private static void SyncCraftSetPaint(Thing craft, Color one, Color two, Color three, AuditT2_ImperialKnights.KnightStickerListBox box, bool clear)
        {
            if (craft == null || craft.Destroyed || tPaintChoice == null) return;
            if (clear)
            {
                mCraftSetPaint?.Invoke(craft, new object[] { null });
                return;
            }
            var pc = Activator.CreateInstance(tPaintChoice);
            fPcOne.SetValue(pc, one);
            fPcTwo.SetValue(pc, two);
            fPcThree.SetValue(pc, three);
            if (fPcStickers != null && tKnightSticker != null)
            {
                var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tKnightSticker));
                if (box?.stickers != null)
                    for (int i = 0; i < box.stickers.Count; i++)
                        if (box.stickers[i] != null && tKnightSticker.IsInstanceOfType(box.stickers[i]))
                            list.Add(box.stickers[i]);
                fPcStickers.SetValue(pc, list);
            }
            mCraftSetPaint?.Invoke(craft, new[] { pc });
        }

        // --- Manufactorum & InstantBuild & Hangar ---
        private static bool PreManufCancelForging(Thing __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncManufCancelForging(__instance);
            return false;
        }

        private static void SyncManufCancelForging(Thing manuf)
        {
            if (manuf != null && !manuf.Destroyed) mManufCancelForging?.Invoke(manuf, null);
        }

        private static bool PreManufFinishInstantly(Thing __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncManufFinishInstantly(__instance);
            return false;
        }

        private static void SyncManufFinishInstantly(Thing manuf)
        {
            if (manuf != null && !manuf.Destroyed) mManufFinishInstantly?.Invoke(manuf, null);
        }

        private static bool FastCraftingSafe() => !MP.IsInMultiplayer && DebugSettings.fastCrafting;

        private static IEnumerable<CodeInstruction> TranspileIgnoreFastCraftingInMp(IEnumerable<CodeInstruction> instructions)
        {
            var fFast = AccessTools.Field(typeof(DebugSettings), nameof(DebugSettings.fastCrafting));
            var mSafe = AccessTools.Method(typeof(FieldV2Wave3aLik), nameof(FastCraftingSafe));
            foreach (var ci in instructions)
            {
                if (fFast != null && ci.opcode == OpCodes.Ldsfld && ReferenceEquals(ci.operand, fFast))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = mSafe;
                }
                yield return ci;
            }
        }

        private static bool PreManufAddToQueue(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var m = fDlgManufM.GetValue(__instance) as Building_WorkTable;
            var pick = fDlgManufPick.GetValue(null) as RecipeDef;
            var mode = fDlgManufMode.GetValue(__instance) as BillRepeatModeDef;
            int amount = (int)fDlgManufAmount.GetValue(__instance);
            if (m == null || pick == null) return true;
            if (m.billStack.Count >= 15) return true; // let UI show full message
            if (!pick.AvailableNow || !pick.AvailableOnNow(m)) return true; // preserve research & STC lock messages
            SyncManufAddToQueue(m, pick, mode, amount);
            fDlgManufAmount.SetValue(__instance, 1);
            return false;
        }

        private static void SyncManufAddToQueue(Building_WorkTable manuf, RecipeDef recipe, BillRepeatModeDef mode, int amount)
        {
            if (manuf == null || manuf.Destroyed || recipe == null || manuf.billStack.Count >= 15) return;
            if (!recipe.AvailableNow || !recipe.AvailableOnNow(manuf)) return;
            var bill = recipe.MakeNewBill();
            if (bill is Bill_Production bp && mode != null)
            {
                bp.repeatMode = mode;
                if (mode == BillRepeatModeDefOf.RepeatCount) bp.repeatCount = amount;
                if (mode == BillRepeatModeDefOf.TargetCount) bp.targetCount = amount;
            }
            manuf.billStack.AddBill(bill);
        }

        private static bool DispatchManufQueueOp(object closure, int op)
        {
            if (!Wave3aUtil.InMpUi() || closure == null) return true;
            var dlg = fDlgManufQueueThis.GetValue(closure);
            var manuf = dlg == null ? null : fDlgManufM.GetValue(dlg) as Building_WorkTable;
            var bill = fDlgManufQueueBill.GetValue(closure) as Bill;
            if (manuf == null || bill == null) return true;
            int idx = manuf.billStack.IndexOf(bill);
            if (idx < 0) return true;
            SyncManufQueueOp(manuf, idx, op);
            return false;
        }

        private static bool PreManufQueueUp(object __instance) => DispatchManufQueueOp(__instance, 0);
        private static bool PreManufQueueDown(object __instance) => DispatchManufQueueOp(__instance, 1);
        private static bool PreManufQueueSuspend(object __instance) => DispatchManufQueueOp(__instance, 2);
        private static bool PreManufQueueDelete(object __instance) => DispatchManufQueueOp(__instance, 3);

        private static void SyncManufQueueOp(Building_WorkTable manuf, int billIndex, int op)
        {
            if (manuf == null || manuf.Destroyed || billIndex < 0 || billIndex >= manuf.billStack.Count) return;
            var bill = manuf.billStack[billIndex];
            if (bill == null) return;
            switch (op)
            {
                case 0: manuf.billStack.Reorder(bill, -1); break;
                case 1: manuf.billStack.Reorder(bill, 1); break;
                case 2: bill.suspended = !bill.suspended; break;
                case 3: manuf.billStack.Delete(bill); break;
            }
        }

        private static bool PreInstantForge(Building_WorkTable m, Bill_Production b)
        {
            if (!Wave3aUtil.InMpUi() || m == null || b == null) return true;
            int idx = m.billStack.IndexOf(b);
            if (idx < 0) return true;
            SyncInstantForge(m, idx);
            return false;
        }

        private static void SyncInstantForge(Building_WorkTable manuf, int billIndex)
        {
            if (manuf == null || manuf.Destroyed || billIndex < 0 || billIndex >= manuf.billStack.Count) return;
            if (manuf.billStack[billIndex] is Bill_Production bp)
                mInstantForge?.Invoke(null, new object[] { manuf, bp });
        }

        private static bool PreInstantService(Thing h)
        {
            if (!Wave3aUtil.InMpUi() || h == null) return true;
            SyncInstantService(h);
            return false;
        }

        private static void SyncInstantService(Thing hangar)
        {
            if (hangar != null && !hangar.Destroyed) mInstantService?.Invoke(null, new object[] { hangar });
        }

        private static bool PreHangarComplete(Thing __instance, Pawn doer, bool free, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncHangarComplete(__instance, doer, free);
            __result = true;
            return false;
        }

        private static void SyncHangarComplete(Thing hangar, Pawn doer, bool free)
        {
            if (hangar != null && !hangar.Destroyed)
                mHangarComplete?.Invoke(hangar, new object[] { doer, free });
        }

        // --- ChoiceLetter_AcastusChallenge (idempotent, no null-letter early return!) ---
        private static bool DispatchAcastusChoice(ChoiceLetter letter, bool accept)
        {
            if (!Wave3aUtil.InMpUi() || letter == null) return true;
            var map = fAcastusMap.GetValue(letter) as Map;
            var enemy = fAcastusFaction.GetValue(letter) as Faction;
            var requester = fAcastusRequester?.GetValue(letter) as Faction;
            float points = fAcastusPoints != null ? (float)fAcastusPoints.GetValue(letter) : 0f;
            SyncAcastusChoice(map, enemy, points, requester, accept);
            return false;
        }

        private static bool PreAcastusAccept(ChoiceLetter __instance) => DispatchAcastusChoice(__instance, true);
        private static bool PreAcastusDecline(ChoiceLetter __instance) => DispatchAcastusChoice(__instance, false);

        private static void SyncAcastusChoice(Map map, Faction enemy, float points, Faction requester, bool accept)
        {
            // Remove matching letter from local LetterStack if present (do NOT return early if missing!)
            if (Find.LetterStack != null && tChoiceLetterAcastus != null)
            {
                var letters = Find.LetterStack.LettersListForReading;
                for (int i = letters.Count - 1; i >= 0; i--)
                {
                    var l = letters[i];
                    if (tChoiceLetterAcastus.IsInstanceOfType(l)
                        && ReferenceEquals(fAcastusMap.GetValue(l), map)
                        && ReferenceEquals(fAcastusFaction.GetValue(l), enemy))
                    {
                        Find.LetterStack.RemoveLetter(l);
                        break;
                    }
                }
            }

            if (!accept || map == null || !Find.Maps.Contains(map) || !map.IsPlayerHome || enemy == null || enemy.defeated) return;

            // Idempotency guard: do not trigger twice if already pending or active bosses exist
            var comp = pAcastusComp?.GetValue(null);
            if (comp == null) return;
            var pending = fAcastusPending?.GetValue(comp) as IList;
            var bosses = fAcastusBosses?.GetValue(comp) as HashSet<int>;
            if ((pending != null && pending.Count > 0) || (bosses != null && bosses.Count > 0)) return;

            int days = (int)mAcastusBegin.Invoke(null, new object[] { map, enemy, points, requester });
            if (days > 0)
            {
                string reqName = requester != null ? requester.Name : "ally";
                Messages.Message($"You answer {reqName}'s plea. {enemy.Name}'s army turns toward you: the first wave arrives in about {days} days.", MessageTypeDefOf.ThreatBig);
            }
        }

        // --- SpiritUtil.InstallRelic, StowedPilot.ClimbOut, PilotTraining.DevBond ---
        private static bool PreSpiritInstallRelic(Thing h, Pawn k, Thing relic)
        {
            if (!Wave3aUtil.InMpUi() || h == null || k == null || relic == null) return true;
            SyncSpiritInstallRelic(h, k, relic);
            return false;
        }

        private static void SyncSpiritInstallRelic(Thing hangar, Pawn knight, Thing relic)
        {
            if (hangar != null && !hangar.Destroyed && knight != null && relic != null && !relic.Destroyed)
                mSpiritInstallRelic?.Invoke(null, new object[] { hangar, knight, relic });
        }

        private static bool PreStowedClimbOut(Thing h)
        {
            if (!Wave3aUtil.InMpUi() || h == null) return true;
            SyncStowedClimbOut(h);
            return false;
        }

        private static void SyncStowedClimbOut(Thing hangar)
        {
            if (hangar != null && !hangar.Destroyed) mStowedClimbOut?.Invoke(null, new object[] { hangar });
        }

        private static bool PrePilotDevBond(Pawn p)
        {
            if (!Wave3aUtil.InMpUi() || p == null) return true;
            SyncPilotDevBond(p);
            return false;
        }

        private static void SyncPilotDevBond(Pawn p)
        {
            if (p != null && !p.Destroyed) mPilotDevBond?.Invoke(null, new object[] { p });
        }

        // --- Reset all 13 new static collections/fields ---
        private static void ResetLikStatics()
        {
            for (int i = 0; i < LikStaticResets.Count; i++)
            {
                var (f, val) = LikStaticResets[i];
                if (val != null)
                {
                    f.SetValue(null, val);
                }
                else
                {
                    var cur = f.GetValue(null);
                    if (cur is IList l) l.Clear();
                    else if (cur is IDictionary d) d.Clear();
                    else if (cur != null) f.SetValue(null, null);
                }
            }
        }
    }

    // =========================================================================
    // 4. evileyeguy.custombaseframework (CustomBaseFramework + Editor)
    // =========================================================================
    [MpCompatFor("evileyeguy.custombaseframework")]
    public class FieldV2Wave3aCbf
    {
        private const string Tag = "[MPCompat - Wave3A CBF] ";

        private static MethodInfo mVerliestreppeVerschliessen;
        private static Type tQuestPartCbfWahl;
        private static MethodInfo mQuestPartWaehlen;
        private static MethodInfo mLootVonHandFuellen;
        private static FieldInfo fAlarmLordsperre;

        public FieldV2Wave3aCbf(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aCbf);

            // 1. Disable async background-thread MapGen prefixes in MP
            try
            {
                var nebenherTargets = new[]
                {
                    "CustomBaseFramework.Patch_AngriffNebenher:Prefix",
                    "CustomBaseFramework.Patch_GravshipNebenher:Prefix",
                    "CustomBaseFramework.Patch_KapselnNebenher:Prefix",
                    "CustomBaseFramework.Patch_KarawaneNebenher:Prefix",
                };
                for (int i = 0; i < nebenherTargets.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(nebenherTargets[i]);
                    if (m != null && Track2SMF.Patch(m, me, prefix: nameof(PreDisableAsyncNebenher), prefixPriority: Priority.First, label: "CBF " + nebenherTargets[i]))
                        patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Async Nebenher block failed: " + ex); }

            // 2. Sync UI actions & block remaining editor entrypoints
            try
            {
                var mSearchSite = AccessTools.DeclaredMethod("CustomBaseFramework.Designator_SearchSite:ProcessInput", new[] { typeof(Event) });
                if (mSearchSite != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSearchSite)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mSearchSite, me, prefix: nameof(PreSearchSiteProcessInput), label: "CBF Designator_SearchSite.ProcessInput");
                    patched++;
                }

                mVerliestreppeVerschliessen = AccessTools.DeclaredMethod("CustomBaseFramework.Verliestreppe:Verschliessen");
                if (mVerliestreppeVerschliessen != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVerliestreppeVerschliessen)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mVerliestreppeVerschliessen, me, prefix: nameof(PreVerliestreppeVerschliessen), label: "CBF Verliestreppe.Verschliessen");
                    patched++;
                }

                tQuestPartCbfWahl = AccessTools.TypeByName("CustomBaseFramework.QuestPart_CBFWahl");
                mQuestPartWaehlen = tQuestPartCbfWahl == null ? null : AccessTools.DeclaredMethod(tQuestPartCbfWahl, "Waehlen");
                if (mQuestPartWaehlen != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncQuestPartCbfWaehlen));
                    Track2SMF.Patch(mQuestPartWaehlen, me, prefix: nameof(PreQuestPartCbfWaehlen), label: "CBF QuestPart_CBFWahl.Waehlen");
                    patched++;
                }

                mLootVonHandFuellen = AccessTools.DeclaredMethod("CustomBaseFramework.Building_LootContainer:VonHandFuellen");
                if (mLootVonHandFuellen != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncLootVonHandFuellen)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mLootVonHandFuellen, me, prefix: nameof(PreLootVonHandFuellen), label: "CBF Building_LootContainer.VonHandFuellen");
                    patched++;
                }

                // Block Materialize.Setzen & Window_Baukasten.Oeffnen in MP
                var mMatSetzen = AccessTools.DeclaredMethod("CustomBaseFramework.Materialize:Setzen");
                if (mMatSetzen != null && Track2SMF.Patch(mMatSetzen, me, prefix: nameof(PreBlockEditorInMp), label: "CBF Materialize.Setzen"))
                    patched++;
                var mBaukasten = AccessTools.DeclaredMethod("CustomBaseFramework.Window_Baukasten:Oeffnen");
                if (mBaukasten != null && Track2SMF.Patch(mBaukasten, me, prefix: nameof(PreBlockEditorInMp), label: "CBF Window_Baukasten.Oeffnen"))
                    patched++;
            }
            catch (Exception ex) { Log.Error(Tag + "UI/Editor block failed: " + ex); }

            // 3. Save-time prune protection (Reserve.Teil & Reserve via PatchSkipSavingPrune; Alarmlage via snapshot/restore!)
            try
            {
                var mReserveTeilExpose = AccessTools.DeclaredMethod("CustomBaseFramework.Reserve+Teil:ExposeData");
                if (mReserveTeilExpose != null && FieldV2SavePruneUtil.PatchSkipSavingPrune(mReserveTeilExpose, "CBF Reserve+Teil.ExposeData"))
                    patched++;

                var mReserveExpose = AccessTools.DeclaredMethod("CustomBaseFramework.Reserve:ExposeData");
                if (mReserveExpose != null && FieldV2SavePruneUtil.PatchSkipSavingPrune(mReserveExpose, "CBF Reserve.ExposeData"))
                    patched++;

                var tAlarm = AccessTools.TypeByName("CustomBaseFramework.Alarmlage");
                var mAlarmExpose = tAlarm == null ? null : AccessTools.DeclaredMethod(tAlarm, "ExposeData");
                fAlarmLordsperre = tAlarm == null ? null : AccessTools.Field(tAlarm, "lordsperre");
                if (mAlarmExpose != null && fAlarmLordsperre != null)
                {
                    Track2SMF.Patch(mAlarmExpose, me, prefix: nameof(PreAlarmlageExpose), finalizer: nameof(FinAlarmlageExpose), label: "CBF Alarmlage.ExposeData");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Save-prune block failed: " + ex); }

            Log.Message($"{Tag}installed {patched} Wave 3A patches.");
        }

        private static bool PreDisableAsyncNebenher(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = true;
            return false;
        }

        private static bool PreBlockEditorInMp()
        {
            if (!MP.IsInMultiplayer) return true;
            Messages.Message("Custom Base Framework editor/materialize tools are disabled in Multiplayer.", MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        private static bool PreSearchSiteProcessInput(Designator __instance)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            if (__instance == null || !__instance.CheckCanInteract()) return false;
            var map = Find.CurrentMap;
            if (map == null || __instance.Disabled) return false;
            SyncSearchSite(map);
            return false;
        }

        private static void SyncSearchSite(Map map)
        {
            if (map == null || !Find.Maps.Contains(map)) return;
            int opened = 0;
            int fogged = 0;
            var all = map.listerThings.AllThings;
            for (int i = 0; i < all.Count; i++)
            {
                var thing = all[i];
                if (thing.Spawned && thing is IOpenable openable && openable.CanOpen)
                {
                    if (thing.Position.Fogged(map))
                        fogged++;
                    else if (map.designationManager.DesignationOn(thing, DesignationDefOf.Open) == null)
                    {
                        map.designationManager.AddDesignation(new Designation(thing, DesignationDefOf.Open));
                        opened++;
                    }
                }
            }
            if (MP.IsExecutingSyncCommandIssuedBySelf)
            {
                string text = opened > 0 ? "CBF_SearchSiteDone".Translate(opened).ToString() : "CBF_SearchSiteNone".Translate().ToString();
                if (fogged > 0) text = text + " " + "CBF_SearchSiteFog".Translate(fogged).ToString();
                Messages.Message(text, opened > 0 ? MessageTypeDefOf.TaskCompletion : MessageTypeDefOf.RejectInput, historical: false);
            }
        }

        private static bool PreVerliestreppeVerschliessen(Thing __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncVerliestreppeVerschliessen(__instance);
            return false;
        }

        private static void SyncVerliestreppeVerschliessen(Thing portal)
        {
            if (portal != null && !portal.Destroyed)
                mVerliestreppeVerschliessen?.Invoke(portal, null);
        }

        private static bool PreQuestPartCbfWaehlen(QuestPart __instance, bool anFraktion)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.quest == null) return true;
            int partIdx = __instance.quest.PartsListForReading.IndexOf(__instance);
            if (partIdx < 0) return true;
            SyncQuestPartCbfWaehlen(__instance.quest.id, partIdx, anFraktion);
            return false;
        }

        private static void SyncQuestPartCbfWaehlen(int questId, int partIndex, bool anFraktion)
        {
            var quests = Find.QuestManager?.QuestsListForReading;
            if (quests == null) return;
            Quest found = null;
            for (int i = 0; i < quests.Count; i++)
                if (quests[i]?.id == questId) { found = quests[i]; break; }
            if (found == null || partIndex < 0 || partIndex >= found.PartsListForReading.Count) return;
            var part = found.PartsListForReading[partIndex];
            if (part != null && tQuestPartCbfWahl.IsInstanceOfType(part))
                mQuestPartWaehlen?.Invoke(part, new object[] { anFraktion });
        }

        private static bool PreLootVonHandFuellen(Thing __instance, Def t)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || t == null) return true;
            SyncLootVonHandFuellen(__instance, t);
            return false;
        }

        private static void SyncLootVonHandFuellen(Thing container, Def lootTable)
        {
            if (container != null && !container.Destroyed && lootTable != null)
                mLootVonHandFuellen?.Invoke(container, new object[] { lootTable });
        }

        // Snapshot/restore Alarmlage.lordsperre around Saving so sWard/sDruck serialization runs intact without live mutation
        private static void PreAlarmlageExpose(object __instance, out Dictionary<int, int> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null) return;
            if (fAlarmLordsperre.GetValue(__instance) is Dictionary<int, int> dict)
                __state = new Dictionary<int, int>(dict);
        }

        private static Exception FinAlarmlageExpose(Exception __exception, object __instance, Dictionary<int, int> __state)
        {
            if (__state != null && __instance != null && fAlarmLordsperre.GetValue(__instance) is Dictionary<int, int> dict)
            {
                dict.Clear();
                foreach (var kv in __state) dict[kv.Key] = kv.Value;
            }
            return __exception;
        }
    }

    // =========================================================================
    // 5. godsfathermixtape.worksitesexpanded (MiningOutpost)
    // =========================================================================
    [MpCompatFor("godsfathermixtape.worksitesexpanded")]
    public class FieldV2Wave3aWorksites
    {
        private const string Tag = "[MPCompat - Wave3A Worksites] ";

        private static MethodInfo mGetOrCreateSiteData, mGetSiteData;
        private static MethodInfo mSetHealRequest;
        private static FieldInfo fHellpodCooldownUntil, fHellpodShipSeenTick;
        private static FieldInfo fBreachWarmupTicks, fBreachNextAttempt;
        private static FieldInfo fOrbitalShipCellsTick, fDigInHoldCacheTick;
        private static MethodInfo mDefenseActiveOnMap, mDefenseProvokeRaid;
        private static PropertyInfo pDefenseInstance;

        private static readonly List<(FieldInfo field, object resetVal)> WorksiteStaticResets = new List<(FieldInfo, object)>();

        public FieldV2Wave3aWorksites(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aWorksites);

            // 1. Patch_Caravan_GetGizmos: read-only GetSiteData in MP (no GetOrCreateSiteData mutation!)
            try
            {
                var tTracker = AccessTools.TypeByName("MiningOutpost.Parley.OutpostSiteTracker");
                mGetOrCreateSiteData = tTracker == null ? null : AccessTools.DeclaredMethod(tTracker, "GetOrCreateSiteData");
                mGetSiteData = tTracker == null ? null : AccessTools.DeclaredMethod(tTracker, "GetSiteData", new[] { typeof(int) });
                var mCaravanGizmos = AccessTools.DeclaredMethod("MiningOutpost.Parley.Patch_Caravan_GetGizmos:Postfix");
                if (mCaravanGizmos != null && mGetOrCreateSiteData != null && mGetSiteData != null)
                {
                    Track2SMF.Patch(mCaravanGizmos, me, transpiler: nameof(TranspileCaravanGizmosReadOnlySiteData), label: "Worksites Patch_Caravan_GetGizmos.Postfix");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Caravan gizmos block failed: " + ex); }

            // 2. Sync FloatMenuOptionProvider_AskMedicForHealing
            try
            {
                mSetHealRequest = AccessTools.DeclaredMethod("MiningOutpost.WorksiteHealRequestTracker:SetHealRequest");
                var tAskMedic = AccessTools.TypeByName("MiningOutpost.FloatMenuOptionProvider_AskMedicForHealing");
                var dc6 = tAskMedic?.GetNestedType("<>c__DisplayClass6_0", BindingFlags.NonPublic | BindingFlags.Public);
                var mAskB0 = dc6 == null ? null : AccessTools.DeclaredMethod(dc6, "<GetSingleOptionFor>b__0");
                if (mAskB0 != null && mSetHealRequest != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncAskMedicForHealing)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mAskB0, me, prefix: nameof(PreAskMedicForHealing), label: "Worksites AskMedicForHealing.<GetSingleOptionFor>b__0");
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "AskMedic block failed: " + ex); }

            // 3. Block unsynced Parley & Outpost Trade dialogs cleanly in MP (matching Field1xWorksitesExpandedFixes)
            try
            {
                var mParleyArrived = AccessTools.DeclaredMethod("MiningOutpost.Parley.CaravanArrivalAction_ParleyWithOutpost:Arrived", new[] { typeof(Caravan) });
                if (mParleyArrived != null && Track2SMF.Patch(mParleyArrived, me, prefix: nameof(PreBlockParleyOrTradeArrived), prefixPriority: Priority.First, label: "Worksites ParleyWithOutpost.Arrived"))
                    patched++;

                var mTradeArrived = AccessTools.DeclaredMethod("MiningOutpost.Parley.CaravanArrivalAction_TradeWithOutpost:Arrived", new[] { typeof(Caravan) });
                if (mTradeArrived != null && Track2SMF.Patch(mTradeArrived, me, prefix: nameof(PreBlockParleyOrTradeArrived), prefixPriority: Priority.First, label: "Worksites TradeWithOutpost.Arrived"))
                    patched++;
            }
            catch (Exception ex) { Log.Error(Tag + "Parley/Trade block failed: " + ex); }

            // 4. Scribe missing timers on Orbital MapComponents (forceSave: true + literal defaults)
            try
            {
                var tHellpod = AccessTools.TypeByName("MiningOutpost.Orbital.MapComponent_OrbitalHellpodStrike");
                if (tHellpod != null)
                {
                    fHellpodCooldownUntil = AccessTools.Field(tHellpod, "cooldownUntil");
                    fHellpodShipSeenTick = AccessTools.Field(tHellpod, "shipSeenTick");
                    var mExp = AccessTools.DeclaredMethod(tHellpod, "ExposeData");
                    if (mExp != null && fHellpodCooldownUntil != null && fHellpodShipSeenTick != null)
                    {
                        Track2SMF.Patch(mExp, me, postfix: nameof(PostHellpodExpose), label: "Worksites MapComponent_OrbitalHellpodStrike.ExposeData");
                        patched++;
                    }
                }

                var tBreach = AccessTools.TypeByName("MiningOutpost.Orbital.MapComponent_OrbitalBreachResponse");
                if (tBreach != null)
                {
                    fBreachWarmupTicks = AccessTools.Field(tBreach, "warmupTicks");
                    fBreachNextAttempt = AccessTools.Field(tBreach, "nextAttemptTick");
                    var mExp = AccessTools.DeclaredMethod(tBreach, "ExposeData");
                    if (mExp != null && fBreachWarmupTicks != null && fBreachNextAttempt != null)
                    {
                        Track2SMF.Patch(mExp, me, postfix: nameof(PostBreachExpose), label: "Worksites MapComponent_OrbitalBreachResponse.ExposeData");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Orbital timer ExposeData block failed: " + ex); }

            // 5. Align & reset new static caches + ReadyUp fallback sync
            try
            {
                var resetSpecs = new (string type, string field, object resetVal)[]
                {
                    ("MiningOutpost.JobGiver_DigInBreakPost", "standoffSince", null),
                    ("MiningOutpost.JobGiver_DigInBreakPost", "committedUntil", null),
                    ("MiningOutpost.Orbital.OrbitalTurretScope", "playerShipCells", null),
                    ("MiningOutpost.Orbital.OrbitalTurretScope", "shipCellsMapId", -1),
                    ("MiningOutpost.Orbital.OrbitalTurretScope", "shipCellsTick", -99999),
                    ("MiningOutpost.WorksiteDigInPosts", "holdCellCache", null),
                    ("MiningOutpost.WorksiteDigInPosts", "holdCacheMapId", -1),
                    ("MiningOutpost.WorksiteDigInPosts", "holdCacheTick", -99999),
                    ("MiningOutpost.WorksiteGarrisonResolveUtility", "cachedTick", -1),
                    ("MiningOutpost.WorksiteGarrisonResolveUtility", "cachedMapId", -1),
                    ("MiningOutpost.WorksiteGarrisonResolveUtility", "cachedResult", false),
                    ("MiningOutpost.Defense.WorksiteDefenseBuildAI", "lastStarvedMessageTick", -99999),
                    ("MiningOutpost.Loot.GenStep_SnapshotNaturalLava", "NaturalLavaByMap", null),
                    ("MiningOutpost.Loot.GenStep_SnapshotNaturalRock", "NaturalRockByMap", null),
                    ("MiningOutpost.Loot.KCSGLayoutTracker", "_chosenByMap", null),
                    ("MiningOutpost.Parley.Patch_CaravanAttack_BlackguardCheck", "bypassTiles", null),
                    ("MiningOutpost.Parley.Patch_TransporterArrival_ParleyCheck", "bypassTiles", null),
                };
                for (int i = 0; i < resetSpecs.Length; i++)
                {
                    var f = AccessTools.Field(resetSpecs[i].type + ":" + resetSpecs[i].field);
                    if (f != null) WorksiteStaticResets.Add((f, resetSpecs[i].resetVal));
                }
                if (WorksiteStaticResets.Count > 0)
                {
                    Track2SMF.RegisterReset(ResetWorksiteStatics);
                    patched++;
                }

                // Tick-align OrbitalTurretScope.IsPlayerShipTarget & WorksiteDigInPosts.HoldCellsOnMap (same-tick cache only in MP)
                fOrbitalShipCellsTick = AccessTools.Field("MiningOutpost.Orbital.OrbitalTurretScope:shipCellsTick");
                var mOrbitalShipTarget = AccessTools.DeclaredMethod("MiningOutpost.Orbital.OrbitalTurretScope:IsPlayerShipTarget");
                if (mOrbitalShipTarget != null && fOrbitalShipCellsTick != null)
                {
                    Track2SMF.Patch(mOrbitalShipTarget, me, prefix: nameof(PreAlignOrbitalShipCells), label: "Worksites OrbitalTurretScope.IsPlayerShipTarget");
                    patched++;
                }

                fDigInHoldCacheTick = AccessTools.Field("MiningOutpost.WorksiteDigInPosts:holdCacheTick");
                var mHoldCells = AccessTools.DeclaredMethod("MiningOutpost.WorksiteDigInPosts:HoldCellsOnMap");
                if (mHoldCells != null && fDigInHoldCacheTick != null)
                {
                    Track2SMF.Patch(mHoldCells, me, prefix: nameof(PreAlignDigInHoldCells), label: "Worksites WorksiteDigInPosts.HoldCellsOnMap");
                    patched++;
                }

                // FloatMenuOptionProvider_WorksiteDefenseReadyUp fallback ProvokeDefenseRaid sync
                var tDefTracker = AccessTools.TypeByName("MiningOutpost.WorkSiteDefenseTracker");
                var tReadyUp = AccessTools.TypeByName("MiningOutpost.Defense.FloatMenuOptionProvider_WorksiteDefenseReadyUp");
                var dcReady6 = tReadyUp?.GetNestedType("<>c__DisplayClass6_0", BindingFlags.NonPublic | BindingFlags.Public);
                var mReadyB0 = dcReady6 == null ? null : AccessTools.DeclaredMethod(dcReady6, "<GetOptionsFor>b__0");
                if (tDefTracker != null && mReadyB0 != null)
                {
                    pDefenseInstance = AccessTools.Property(tDefTracker, "Instance");
                    mDefenseActiveOnMap = AccessTools.DeclaredMethod(tDefTracker, "ActiveDefenseOnMap");
                    mDefenseProvokeRaid = AccessTools.DeclaredMethod(tDefTracker, "ProvokeDefenseRaid");
                    if (pDefenseInstance != null && mDefenseActiveOnMap != null && mDefenseProvokeRaid != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncProvokeDefenseRaid)).CancelIfAnyArgNull();
                        Track2SMF.Patch(mReadyB0, me, prefix: nameof(PreReadyUpFallback), label: "Worksites ReadyUp.<GetOptionsFor>b__0");
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Static caches/ReadyUp block failed: " + ex); }

            Log.Message($"{Tag}installed {patched} Wave 3A patches ({WorksiteStaticResets.Count} static resets).");
        }

        // --- Caravan gizmos read-only SiteData ---
        private static object GetSiteDataReadOnlyInMp(Site site)
        {
            if (site == null) return null;
            if (MP.IsInMultiplayer)
                return mGetSiteData.Invoke(null, new object[] { site.Tile.tileId });
            return mGetOrCreateSiteData.Invoke(null, new object[] { site });
        }

        private static IEnumerable<CodeInstruction> TranspileCaravanGizmosReadOnlySiteData(IEnumerable<CodeInstruction> instructions)
        {
            var mHelper = AccessTools.Method(typeof(FieldV2Wave3aWorksites), nameof(GetSiteDataReadOnlyInMp));
            foreach (var ci in instructions)
            {
                if (mGetOrCreateSiteData != null && ci.Calls(mGetOrCreateSiteData))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = mHelper;
                }
                yield return ci;
            }
        }

        // --- AskMedicForHealing ---
        private static bool PreAskMedicForHealing(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var t = __instance.GetType();
            var medic = AccessTools.Field(t, "clickedPawn")?.GetValue(__instance) as Pawn;
            var requester = AccessTools.Field(t, "requester")?.GetValue(__instance) as Pawn;
            if (medic == null || requester == null) return true;
            SyncAskMedicForHealing(medic, requester);
            return false;
        }

        private static void SyncAskMedicForHealing(Pawn medic, Pawn requester)
        {
            if (medic == null || requester == null || medic.Destroyed || requester.Destroyed) return;
            mSetHealRequest?.Invoke(null, new object[] { medic, requester });
            if (!requester.Downed && requester.Spawned && medic.Spawned && requester.Map == medic.Map)
            {
                var map = requester.Map;
                IntVec3 mid = (medic.Position + requester.Position) / 2;
                if (CellFinder.TryFindRandomCellNear(mid, map, 3, c => c.Standable(map) && !c.IsForbidden(requester) && requester.CanReach(c, PathEndMode.OnCell, Danger.Deadly), out var dest))
                {
                    Job job = JobMaker.MakeJob(JobDefOf.Goto, dest);
                    requester.jobs?.TryTakeOrderedJob(job, JobTag.Misc);
                }
            }
            Job job2 = JobMaker.MakeJob(JobDefOf.TendPatient, requester);
            job2.draftedTend = true;
            medic.jobs?.TryTakeOrderedJob(job2, JobTag.Misc);
        }

        // --- Parley / Trade block in MP ---
        private static bool PreBlockParleyOrTradeArrived(Caravan caravan)
        {
            if (!MP.IsInMultiplayer) return true;
            Messages.Message("Worksite Parley and Outpost Trade dialogs are disabled in Multiplayer (unsynced local dialogs).", caravan, MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        // --- Orbital MapComponent timer scribes ---
        private static void PostHellpodExpose(object __instance)
        {
            if (__instance == null) return;
            int cd = (int)fHellpodCooldownUntil.GetValue(__instance);
            int seen = (int)fHellpodShipSeenTick.GetValue(__instance);
            Scribe_Values.Look(ref cd, "mpCompat_cooldownUntil", 0, forceSave: true);
            Scribe_Values.Look(ref seen, "mpCompat_shipSeenTick", -1, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fHellpodCooldownUntil.SetValue(__instance, cd);
                fHellpodShipSeenTick.SetValue(__instance, seen);
            }
        }

        private static void PostBreachExpose(object __instance)
        {
            if (__instance == null) return;
            int warmup = (int)fBreachWarmupTicks.GetValue(__instance);
            Scribe_Values.Look(ref warmup, "mpCompat_warmupTicks", 0, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fBreachWarmupTicks.SetValue(__instance, warmup);

            var live = fBreachNextAttempt.GetValue(__instance) as Dictionary<int, int>;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var copy = live != null ? new Dictionary<int, int>(live) : new Dictionary<int, int>();
                Scribe_Collections.Look(ref copy, "mpCompat_nextAttemptTick", LookMode.Value, LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Dictionary<int, int> loaded = null;
                Scribe_Collections.Look(ref loaded, "mpCompat_nextAttemptTick", LookMode.Value, LookMode.Value);
                if (live != null)
                {
                    live.Clear();
                    if (loaded != null)
                        foreach (var kv in loaded) live[kv.Key] = kv.Value;
                }
            }
        }

        // --- Static cache reset & same-tick alignment ---
        private static void ResetWorksiteStatics()
        {
            for (int i = 0; i < WorksiteStaticResets.Count; i++)
            {
                var (f, val) = WorksiteStaticResets[i];
                if (val != null)
                {
                    f.SetValue(null, val);
                }
                else
                {
                    var cur = f.GetValue(null);
                    if (cur is IList l) l.Clear();
                    else if (cur is IDictionary d) d.Clear();
                    else if (cur is HashSet<int> hi) hi.Clear();
                    else if (cur is HashSet<IntVec3> hc) hc.Clear();
                    else if (cur != null)
                    {
                        var clearM = cur.GetType().GetMethod("Clear", Type.EmptyTypes);
                        clearM?.Invoke(cur, null);
                    }
                }
            }
        }

        private static void PreAlignOrbitalShipCells()
        {
            if (!MP.IsInMultiplayer || Find.TickManager == null) return;
            int cur = (int)fOrbitalShipCellsTick.GetValue(null);
            if (cur != Find.TickManager.TicksGame)
                fOrbitalShipCellsTick.SetValue(null, -99999);
        }

        private static void PreAlignDigInHoldCells()
        {
            if (!MP.IsInMultiplayer || Find.TickManager == null) return;
            int cur = (int)fDigInHoldCacheTick.GetValue(null);
            if (cur != Find.TickManager.TicksGame)
                fDigInHoldCacheTick.SetValue(null, -99999);
        }

        // --- ReadyUp fallback sync ---
        private static bool PreReadyUpFallback(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            if (DefDatabase<JobDef>.GetNamedSilentFail("MiningOutpost_ReadyUp") != null)
                return true; // normal path uses vanilla MP-synced TryTakeOrderedJob
            var clicked = AccessTools.Field(__instance.GetType(), "clickedPawn")?.GetValue(__instance) as Pawn;
            var map = clicked?.Map;
            if (map == null) return true;
            SyncProvokeDefenseRaid(map);
            return false;
        }

        private static void SyncProvokeDefenseRaid(Map map)
        {
            if (map == null || !Find.Maps.Contains(map)) return;
            var inst = pDefenseInstance?.GetValue(null);
            var def = mDefenseActiveOnMap?.Invoke(null, new object[] { map });
            if (inst != null && def != null)
                mDefenseProvokeRaid?.Invoke(inst, new object[] { def, map });
        }
    }
}
