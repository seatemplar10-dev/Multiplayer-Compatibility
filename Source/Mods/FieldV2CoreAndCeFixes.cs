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

namespace Multiplayer.Compat
{
    // =========================================================================
    // Phase 3 Fix Wave 2A — Part 2: Combat Extended, SmartMedicine,
    // SemiRandomResearch, TD Find Lib, Rimbody
    // =========================================================================

    // ---- 1. ceteam.combatextended (CE-1..CE-5 + CE LOWs) ----
    [MpCompatFor("ceteam.combatextended")]
    internal class FieldV2CombatExtendedFixes
    {
        private const string Tag = "[MPCompat - CE Wave2A] ";

        // CE-1 / CE-4 Loadouts
        private static Type dialogManageLoadoutsT;
        private static PropertyInfo pCurrentLoadout;
        private static MethodInfo mLoadoutManagerRemove;
        private static MethodInfo mLoadoutManagerGetById;
        private static MethodInfo mLoadoutManagerGetUniqueId;
        private static FieldInfo fLoadoutUniqueId;
        private static FieldInfo fLoadoutDropUndefined;
        private static FieldInfo fLoadoutAdHoc;
        private static FieldInfo fLoadoutAdHocMags;
        private static FieldInfo fLoadoutAdHocMass;
        private static FieldInfo fLoadoutAdHocBulk;
        private static PropertyInfo pLoadoutParentId;
        private static PropertyInfo pLoadoutOwnSlots;
        private static PropertyInfo pSlotAttachments;
        private static Type attachmentDefT;
        private static FieldInfo fAttachmentLinkAttachment;
        private static FieldInfo fDispSlot;
        private static FieldInfo fDispThis;

        // CE-2 Artillery world target
        private static Type turretGunCeT;
        private static PropertyInfo pTurretActive;
        private static PropertyInfo pTurretMaxWorldRange;
        private static MethodInfo mTryAttackWorldTarget;
        private static MethodInfo mGetDistancePlanetTiles;
        private static FieldInfo fArtilleryTurret;
        private static MethodInfo mArtilleryTryAttack;

        // CE-3 Autoloader gizmos
        private static Type autoloaderT;
        private static FieldInfo fShouldReplaceAmmo;
        private static MethodInfo mAutoloaderDropLambda;
        private static MethodInfo mAutoloaderForceReloadLambda;

        // CE-5 CIWS Targets dialog
        private static Type ciwsBuildingT;
        private static FieldInfo fCiwsIgnoredDefs;
        private static Type ciwsDialogT;
        private static FieldInfo fCiwsDialogIgnored;
        private static MethodInfo mCiwsResetFilter;
        private static readonly ConditionalWeakTable<Window, Building> CiwsDialogOwners = new();

        // CE LOWs
        private static FieldInfo fHoldTrackerLastPurge;
        private static Type psyBulletT;
        private static FieldInfo fPsyBulletDamage;
        private static FieldInfo fPsyBulletPen;
        private static Type psyRocketT;
        private static FieldInfo fPsyRocketDamage;

        // CE SyncWorker + null-arg guards
        private static Type compAmmoUserT;
        private static Type compFireModesT;
        private static FieldInfo fCompAmmoTurret;
        private static PropertyInfo pTurretCompAmmo;
        private static PropertyInfo pTurretCompFireModes;

        private struct LoadoutOptionsSnapshot
        {
            public bool Active;
            public int LoadoutId;
            public object Loadout;
            public bool DropUndefined;
            public bool AdHoc;
            public int AdHocMags;
            public int AdHocMass;
            public int AdHocBulk;
        }

        private struct CiwsSnapshot
        {
            public bool Active;
            public Building Owner;
            public List<ThingDef> Before;
        }

        public FieldV2CombatExtendedFixes(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2CombatExtendedFixes);
                int patched = 0;

                // ---- CE-1 & CE-4: Dialog_ManageLoadouts / Loadout / LoadoutManager ----
                dialogManageLoadoutsT = AccessTools.TypeByName("CombatExtended.Dialog_ManageLoadouts");
                var loadoutT = AccessTools.TypeByName("CombatExtended.Loadout");
                var loadoutMgrT = AccessTools.TypeByName("CombatExtended.LoadoutManager");
                var loadoutSlotT = AccessTools.TypeByName("CombatExtended.LoadoutSlot");
                attachmentDefT = AccessTools.TypeByName("CombatExtended.AttachmentDef");
                var attachmentLinkT = AccessTools.TypeByName("CombatExtended.AttachmentLink");

                if (dialogManageLoadoutsT != null && loadoutT != null && loadoutMgrT != null)
                {
                    pCurrentLoadout = AccessTools.Property(dialogManageLoadoutsT, "CurrentLoadout");
                    mLoadoutManagerRemove = AccessTools.DeclaredMethod(loadoutMgrT, "RemoveLoadout", new[] { loadoutT });
                    mLoadoutManagerGetById = AccessTools.DeclaredMethod(loadoutMgrT, "GetLoadoutById", new[] { typeof(int) });
                    mLoadoutManagerGetUniqueId = AccessTools.DeclaredMethod(loadoutMgrT, "GetUniqueLoadoutID", Type.EmptyTypes);
                    fLoadoutUniqueId = AccessTools.Field(loadoutT, "uniqueID");
                    fLoadoutDropUndefined = AccessTools.Field(loadoutT, "dropUndefined");
                    fLoadoutAdHoc = AccessTools.Field(loadoutT, "adHoc");
                    fLoadoutAdHocMags = AccessTools.Field(loadoutT, "adHocMags");
                    fLoadoutAdHocMass = AccessTools.Field(loadoutT, "adHocMass");
                    fLoadoutAdHocBulk = AccessTools.Field(loadoutT, "adHocBulk");
                    pLoadoutParentId = AccessTools.Property(loadoutT, "parentID");
                    pLoadoutOwnSlots = AccessTools.Property(loadoutT, "OwnSlots");
                    pSlotAttachments = loadoutSlotT == null ? null : AccessTools.Property(loadoutSlotT, "attachments");
                    fAttachmentLinkAttachment = attachmentLinkT == null ? null : AccessTools.Field(attachmentLinkT, "attachment");

                    // CE-1: null-safe RemoveLoadout when Dialog_ManageLoadouts is closed on receiving peers
                    var removeLoadoutM = AccessTools.DeclaredMethod(dialogManageLoadoutsT, "RemoveLoadout", new[] { loadoutT });
                    if (removeLoadoutM != null && pCurrentLoadout != null && mLoadoutManagerRemove != null)
                    {
                        if (Track2SMF.Patch(removeLoadoutM, me, prefix: nameof(PreRemoveLoadoutSynced),
                            prefixPriority: Priority.Low, label: "CE Dialog_ManageLoadouts.RemoveLoadout"))
                            patched++;
                    }

                    // CE-4a: DrawExtraOptions snapshot sync
                    var drawExtraM = AccessTools.DeclaredMethod(dialogManageLoadoutsT, "DrawExtraOptions", new[] { typeof(Rect) });
                    if (drawExtraM != null && fLoadoutUniqueId != null && fLoadoutDropUndefined != null && mLoadoutManagerGetById != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncLoadoutOptions));
                        if (Track2SMF.Patch(drawExtraM, me, prefix: nameof(PreDrawExtraOptions), finalizer: nameof(FinDrawExtraOptions),
                            label: "CE Dialog_ManageLoadouts.DrawExtraOptions"))
                            patched++;
                    }

                    // CE-4b: Loadout.set_parentID sync
                    var setParentM = pLoadoutParentId?.GetSetMethod(true);
                    if (setParentM != null && fLoadoutUniqueId != null && mLoadoutManagerGetById != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncLoadoutParent));
                        if (Track2SMF.Patch(setParentM, me, prefix: nameof(PreSetParentId), prefixPriority: Priority.First,
                            label: "CE Loadout.set_parentID"))
                            patched++;
                    }

                    // CE-4c: DrawSlot attachment edit/clear lambdas
                    if (loadoutSlotT != null && pSlotAttachments != null && attachmentDefT != null && fAttachmentLinkAttachment != null)
                    {
                        MethodInfo lambdaClear = null;
                        MethodInfo lambdaApply = null;
                        foreach (var nt in dialogManageLoadoutsT.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            var slotF = nt.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                .FirstOrDefault(f => f.FieldType == loadoutSlotT);
                            var thisF = nt.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                .FirstOrDefault(f => f.FieldType == dialogManageLoadoutsT);
                            if (slotF == null || thisF == null) continue;

                            var mInt = nt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                                .FirstOrDefault(m => m.Name.Contains("<DrawSlot>") && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(int));
                            var mLinks = nt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                                .FirstOrDefault(m => m.Name.Contains("<DrawSlot>") && m.GetParameters().Length == 1
                                    && m.GetParameters()[0].ParameterType.IsGenericType
                                    && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)
                                    && m.GetParameters()[0].ParameterType.GetGenericArguments()[0] == attachmentLinkT);
                            if (mInt != null && mLinks != null)
                            {
                                fDispSlot = slotF;
                                fDispThis = thisF;
                                lambdaClear = mInt;
                                lambdaApply = mLinks;
                                break;
                            }
                        }

                        if (lambdaClear != null && lambdaApply != null)
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncSlotAttachments));
                            if (Track2SMF.Patch(lambdaClear, me, prefix: nameof(PreDrawSlotAttachmentMenu), prefixPriority: Priority.First,
                                label: "CE Dialog_ManageLoadouts.<DrawSlot>b__1"))
                                patched++;
                            if (Track2SMF.Patch(lambdaApply, me, prefix: nameof(PreDrawSlotApplyAttachments), prefixPriority: Priority.First,
                                label: "CE Dialog_ManageLoadouts.<DrawSlot>b__2"))
                                patched++;
                        }
                        else
                        {
                            Log.Warning(Tag + "Dialog_ManageLoadouts DrawSlot attachment lambdas not found.");
                        }
                    }

                    // CE-4d: skip LoadoutManager.SortLoadouts in MP UI
                    var sortM = AccessTools.DeclaredMethod(loadoutMgrT, "SortLoadouts", Type.EmptyTypes);
                    if (Track2SMF.Patch(sortM, me, prefix: nameof(SkipInMpInterface), prefixPriority: Priority.First,
                        label: "CE LoadoutManager.SortLoadouts"))
                        patched++;

                    // CE-4e: prevent duplicate Loadout.uniqueID collisions when AddLoadoutExpose executes in MP
                    var addLoadoutExposeM = AccessTools.DeclaredMethod(dialogManageLoadoutsT, "AddLoadoutExpose", new[] { loadoutT });
                    if (addLoadoutExposeM != null && fLoadoutUniqueId != null && mLoadoutManagerGetById != null && mLoadoutManagerGetUniqueId != null)
                    {
                        if (Track2SMF.Patch(addLoadoutExposeM, me, prefix: nameof(PreAddLoadoutExpose), prefixPriority: Priority.First,
                            label: "CE Dialog_ManageLoadouts.AddLoadoutExpose"))
                            patched++;
                    }
                }

                // ---- CE-2: Building_TurretGunCE.TryAttackWorldTarget + Command_ArtilleryTarget.AttackWorldObject ----
                turretGunCeT = AccessTools.TypeByName("CombatExtended.Building_TurretGunCE");
                var shellingUtilT = AccessTools.TypeByName("CombatExtended.ShellingUtility");
                var artilleryCmdT = AccessTools.TypeByName("CombatExtended.Command_ArtilleryTarget");
                if (turretGunCeT != null && shellingUtilT != null)
                {
                    pTurretActive = AccessTools.Property(turretGunCeT, "Active");
                    pTurretMaxWorldRange = AccessTools.Property(turretGunCeT, "MaxWorldRange");
                    mTryAttackWorldTarget = AccessTools.DeclaredMethod(turretGunCeT, "TryAttackWorldTarget",
                        new[] { typeof(GlobalTargetInfo), typeof(LocalTargetInfo) });
                    mGetDistancePlanetTiles = AccessTools.DeclaredMethod(shellingUtilT, "GetDistancePlanetTiles",
                        new[] { typeof(PlanetTile), typeof(PlanetTile), typeof(int) });

                    if (mTryAttackWorldTarget != null && pTurretActive != null && pTurretMaxWorldRange != null && mGetDistancePlanetTiles != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncWorldAttack));
                        if (Track2SMF.Patch(mTryAttackWorldTarget, me, prefix: nameof(PreTryAttackWorldTarget), prefixPriority: Priority.First,
                            label: "CE Building_TurretGunCE.TryAttackWorldTarget"))
                            patched++;
                    }
                }

                if (artilleryCmdT != null && turretGunCeT != null)
                {
                    fArtilleryTurret = AccessTools.Field(artilleryCmdT, "turret");
                    mArtilleryTryAttack = AccessTools.DeclaredMethod(artilleryCmdT, "TryAttack");
                    var attackWoM = AccessTools.DeclaredMethod(artilleryCmdT, "AttackWorldObject");
                    if (attackWoM != null && fArtilleryTurret != null && mArtilleryTryAttack != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncMakeInitialRelations)).CancelIfAnyArgNull();
                        if (Track2SMF.Patch(attackWoM, me, prefix: nameof(PreAttackWorldObject), prefixPriority: Priority.First,
                            label: "CE Command_ArtilleryTarget.AttackWorldObject"))
                            patched++;
                    }
                }

                // ---- CE-3: Building_AutoloaderCE gizmo actions ----
                // Live CombatExtended.dll verified ordinals:
                //   0 = shouldReplaceAmmo toggle, 1..3 = DEV ammo gizmos, 4 = DropAmmo, 5 = ForceReload
                autoloaderT = AccessTools.TypeByName("CombatExtended.Building_AutoloaderCE");
                if (autoloaderT != null)
                {
                    fShouldReplaceAmmo = AccessTools.Field(autoloaderT, "shouldReplaceAmmo");
                    var mToggleReplace = TryGetLambda(autoloaderT, "GetGizmos", 0);
                    mAutoloaderDropLambda = TryGetLambda(autoloaderT, "GetGizmos", 4);
                    mAutoloaderForceReloadLambda = TryGetLambda(autoloaderT, "GetGizmos", 5);

                    MpCompat.RegisterLambdaMethod(autoloaderT, "GetGizmos", 1, 2, 3).SetDebugOnly();

                    if (mToggleReplace != null && fShouldReplaceAmmo != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAutoloaderSetReplace)).CancelIfAnyArgNull();
                        if (Track2SMF.Patch(mToggleReplace, me, prefix: nameof(PreAutoloaderToggleReplace), prefixPriority: Priority.First,
                            label: "CE Building_AutoloaderCE.<GetGizmos>b__36_0"))
                            patched++;
                    }
                    if (mAutoloaderDropLambda != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAutoloaderDrop)).CancelIfAnyArgNull();
                        if (Track2SMF.Patch(mAutoloaderDropLambda, me, prefix: nameof(PreAutoloaderDrop), prefixPriority: Priority.First,
                            label: "CE Building_AutoloaderCE.<GetGizmos>b__36_4"))
                            patched++;
                    }
                    if (mAutoloaderForceReloadLambda != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncAutoloaderForceReload)).CancelIfAnyArgNull();
                        if (Track2SMF.Patch(mAutoloaderForceReloadLambda, me, prefix: nameof(PreAutoloaderForceReload), prefixPriority: Priority.First,
                            label: "CE Building_AutoloaderCE.<GetGizmos>b__36_5"))
                            patched++;
                    }
                }

                // ---- CE-5: Dialog_ManageCIWSTargets ----
                ciwsBuildingT = AccessTools.TypeByName("CombatExtended.Building_CIWS_CE");
                ciwsDialogT = AccessTools.TypeByName("CombatExtended.CombatExtended.Dialog_ManageCIWSTargets");
                if (ciwsBuildingT != null && ciwsDialogT != null)
                {
                    fCiwsIgnoredDefs = AccessTools.Field(ciwsBuildingT, "ignoredDefs");
                    fCiwsDialogIgnored = AccessTools.Field(ciwsDialogT, "ignored");
                    mCiwsResetFilter = AccessTools.DeclaredMethod(ciwsDialogT, "ResetFilterCollection", Type.EmptyTypes);
                    var ciwsCtor = AccessTools.DeclaredConstructor(ciwsDialogT, new[] { typeof(IList<ThingDef>), typeof(IList<ThingDef>) });
                    var ciwsDoWin = AccessTools.DeclaredMethod(ciwsDialogT, "DoWindowContents", new[] { typeof(Rect) });

                    if (ciwsCtor != null && ciwsDoWin != null && fCiwsIgnoredDefs != null && fCiwsDialogIgnored != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCiwsIgnored));
                        if (Track2SMF.Patch(ciwsCtor, me, postfix: nameof(PostCiwsDialogCtor), label: "CE Dialog_ManageCIWSTargets..ctor"))
                            patched++;
                        if (Track2SMF.Patch(ciwsDoWin, me, prefix: nameof(PreCiwsDoWindowContents), finalizer: nameof(FinCiwsDoWindowContents),
                            label: "CE Dialog_ManageCIWSTargets.DoWindowContents"))
                            patched++;
                    }
                }

                // ---- CE LOWs: Utility_HoldTracker._tickLastPurge deterministic alignment + skip saving purge + PsyBlastersCompat ExposeData ----
                var holdTrackerT = AccessTools.TypeByName("CombatExtended.Utility_HoldTracker");
                fHoldTrackerLastPurge = holdTrackerT == null ? null : AccessTools.Field(holdTrackerT, "_tickLastPurge");
                if (fHoldTrackerLastPurge != null)
                {
                    Track2SMF.RegisterReset(ResetHoldTracker);
                    patched++;

                    var loadoutExposeM = loadoutMgrT == null ? null : AccessTools.DeclaredMethod(loadoutMgrT, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(loadoutExposeM, me, postfix: nameof(PostLoadoutManagerExposeData),
                        label: "CE LoadoutManager.ExposeData"))
                        patched++;

                    var mPurgeHold = loadoutMgrT == null ? null : AccessTools.DeclaredMethod(loadoutMgrT, "PurgeHoldTrackerRolls", Type.EmptyTypes);
                    if (Track2SMF.Patch(mPurgeHold, me, prefix: nameof(PreCeSkipSavingPurge), prefixPriority: Priority.First,
                        label: "CE LoadoutManager.PurgeHoldTrackerRolls"))
                        patched++;

                    var mPurgeLoadout = loadoutMgrT == null ? null : AccessTools.DeclaredMethod(loadoutMgrT, "PurgeLoadoutRolls", Type.EmptyTypes);
                    if (Track2SMF.Patch(mPurgeLoadout, me, prefix: nameof(PreCeSkipSavingPurge), prefixPriority: Priority.First,
                        label: "CE LoadoutManager.PurgeLoadoutRolls"))
                        patched++;
                }

                // ---- CE SyncWorkers: safe CompAmmoUser (handles Building_AutoloaderCE + null turret) & CompFireModes ----
                // Registered in Mod ctor BEFORE CE's MultiplayerCompat.SlowInit (QueueLongEvent), so SyncWorkerEntry runs ours first.
                compAmmoUserT = AccessTools.TypeByName("CombatExtended.CompAmmoUser");
                var compVarAmmoUserT = AccessTools.TypeByName("CombatExtended.CompVariableAmmoUser");
                compFireModesT = AccessTools.TypeByName("CombatExtended.CompFireModes");
                if (turretGunCeT != null)
                {
                    pTurretCompAmmo = AccessTools.Property(turretGunCeT, "CompAmmo");
                    pTurretCompFireModes = AccessTools.Property(turretGunCeT, "CompFireModes");
                }
                if (compAmmoUserT != null)
                {
                    fCompAmmoTurret = AccessTools.Field(compAmmoUserT, "turret");
                    MP.RegisterSyncWorker<ThingComp>(SyncCompAmmoUser, compAmmoUserT);
                    patched++;
                    if (compVarAmmoUserT != null)
                    {
                        MP.RegisterSyncWorker<ThingComp>(SyncCompAmmoUser, compVarAmmoUserT);
                        patched++;
                    }
                }
                if (compFireModesT != null)
                {
                    MP.RegisterSyncWorker<ThingComp>(SyncCompFireMode, compFireModesT);
                    patched++;
                }

                // ---- CE Null-arg guards on synced commands (destroyed/despawned targets in flight) ----
                var cmdReloadT = AccessTools.TypeByName("CombatExtended.Command_Reload");
                if (cmdReloadT != null)
                {
                    var mSetAmmoType = AccessTools.DeclaredMethod(cmdReloadT, "SetAmmoType");
                    if (Track2SMF.Patch(mSetAmmoType, me, prefix: nameof(PreCeFirstArgNonNull), prefixPriority: Priority.First,
                        label: "CE Command_Reload.SetAmmoType"))
                        patched++;

                    var mTryUnload = AccessTools.DeclaredMethod(cmdReloadT, "SyncedTryUnload");
                    if (Track2SMF.Patch(mTryUnload, me, prefix: nameof(PreCeUnloadAmmoUsers), prefixPriority: Priority.First,
                        label: "CE Command_Reload.SyncedTryUnload"))
                        patched++;
                }

                var pickupUtilT = AccessTools.TypeByName("CombatExtended.Pickup_Utility");
                if (pickupUtilT != null)
                {
                    foreach (var name in new[] { "Pickup", "PickupAll", "PickupCount" })
                    {
                        var m = AccessTools.DeclaredMethod(pickupUtilT, name);
                        if (Track2SMF.Patch(m, me, prefix: nameof(PreCePickupNullGuard), prefixPriority: Priority.First,
                            label: "CE Pickup_Utility." + name))
                            patched++;
                    }
                }

                var stabUtilT = AccessTools.TypeByName("CombatExtended.Stabilization_Utility");
                if (stabUtilT != null)
                {
                    var mStab = AccessTools.DeclaredMethod(stabUtilT, "Stabilize", new[] { typeof(Pawn), typeof(Pawn) });
                    if (Track2SMF.Patch(mStab, me, prefix: nameof(PreCeStabilizeNullGuard), prefixPriority: Priority.First,
                        label: "CE Stabilization_Utility.Stabilize"))
                        patched++;
                }

                var itabInvT = AccessTools.TypeByName("CombatExtended.ITab_Inventory");
                if (itabInvT != null)
                {
                    var mIngest = AccessTools.DeclaredMethod(itabInvT, "SyncedInterfaceIngest", new[] { typeof(Thing) });
                    if (Track2SMF.Patch(mIngest, me, prefix: nameof(PreCeITabIngestGuard), prefixPriority: Priority.First,
                        label: "CE ITab_Inventory.SyncedInterfaceIngest"))
                        patched++;

                    foreach (var name in new[] { "SyncedInterfaceDropHaul", "SyncedInterfaceDrop" })
                    {
                        var m = AccessTools.DeclaredMethod(itabInvT, name, new[] { typeof(Thing) });
                        if (Track2SMF.Patch(m, me, prefix: nameof(PreCeITabDropGuard), prefixPriority: Priority.First,
                            label: "CE ITab_Inventory." + name))
                            patched++;
                    }
                    var mTransferEq = AccessTools.DeclaredMethod(itabInvT, "SyncedTryTransferEquipmentToContainer", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mTransferEq, me, prefix: nameof(PreCeTransferEquipmentGuard), prefixPriority: Priority.First,
                        label: "CE ITab_Inventory.SyncedTryTransferEquipmentToContainer"))
                        patched++;

                    var mSwitchWep = AccessTools.DeclaredMethod(itabInvT, "SyncedTrySwitchToWeapon");
                    if (Track2SMF.Patch(mSwitchWep, me, prefix: nameof(PreCeSwitchWeaponGuard), prefixPriority: Priority.First,
                        label: "CE ITab_Inventory.SyncedTrySwitchToWeapon"))
                        patched++;

                    var mReloadApp = AccessTools.DeclaredMethod(itabInvT, "SyncedReloadApparel", new[] { typeof(Pawn), typeof(Apparel), typeof(Thing) });
                    if (Track2SMF.Patch(mReloadApp, me, prefix: nameof(PreCeReloadApparelGuard), prefixPriority: Priority.First,
                        label: "CE ITab_Inventory.SyncedReloadApparel"))
                        patched++;

                    var mHoldForget = AccessTools.DeclaredMethod(itabInvT, "SyncedHoldTrackerForget", new[] { typeof(Pawn), typeof(Thing) });
                    if (Track2SMF.Patch(mHoldForget, me, prefix: nameof(PreCePawnThingGuard), prefixPriority: Priority.First,
                        label: "CE ITab_Inventory.SyncedHoldTrackerForget"))
                        patched++;

                    var mAddLoadout = AccessTools.DeclaredMethod(itabInvT, "SyncedAddLoadout", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mAddLoadout, me, prefix: nameof(PreCePawnOnlyGuard), prefixPriority: Priority.First,
                        label: "CE ITab_Inventory.SyncedAddLoadout"))
                        patched++;
                }

                // ---- CE Shift-queue (SyncContext.QueueOrder_Down) after CE's SlowInit QueueLongEvent registers SyncMethods ----
                LongEventHandler.ExecuteWhenFinished(() =>
                    LongEventHandler.QueueLongEvent(ApplyCeQueueOrderFlags, "MpCompat_CeQueue", doAsynchronously: false, null));

                psyBulletT = AccessTools.TypeByName("CombatExtended.Compatibility.PsyBlastersCompat.PsychicBlasterBulletCE");
                psyRocketT = AccessTools.TypeByName("CombatExtended.Compatibility.PsyBlastersCompat.PsychicBlasterRocketCE");
                if (psyBulletT != null || psyRocketT != null)
                {
                    fPsyBulletDamage = psyBulletT == null ? null : AccessTools.Field(psyBulletT, "_damageAmount");
                    fPsyBulletPen = psyBulletT == null ? null : AccessTools.Field(psyBulletT, "_penetrationAmount");
                    fPsyRocketDamage = psyRocketT == null ? null : AccessTools.Field(psyRocketT, "_damageAmount");

                    var projCeT = AccessTools.TypeByName("CombatExtended.ProjectileCE");
                    var projExpose = projCeT == null ? null : AccessTools.DeclaredMethod(projCeT, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(projExpose, me, postfix: nameof(PostProjectileCeExposeData),
                        label: "CE ProjectileCE.ExposeData (PsyBlastersCompat)"))
                        patched++;
                }

                Log.Message($"{Tag}patched {patched} CE Wave 2A sites (CE-1..CE-5 + HoldTracker reset + PsyBlastersCompat).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static MethodInfo TryGetLambda(Type type, string parentMethod, int ordinal)
        {
            try { return MpMethodUtil.GetLambda(type, parentMethod, lambdaOrdinal: ordinal); }
            catch { return null; }
        }

        private static bool SkipInMpInterface() => !(MP.IsInMultiplayer && MP.InInterface);

        // ---- CE-1 ----
        private static bool PreRemoveLoadoutSynced(object loadout)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;

            if (dialogManageLoadoutsT != null && pCurrentLoadout != null && Find.WindowStack?.Windows != null)
            {
                var windows = Find.WindowStack.Windows;
                for (int i = 0; i < windows.Count; i++)
                {
                    var w = windows[i];
                    if (w != null && dialogManageLoadoutsT.IsInstanceOfType(w) && ReferenceEquals(pCurrentLoadout.GetValue(w), loadout))
                        pCurrentLoadout.SetValue(w, null);
                }
            }
            if (loadout != null)
                mLoadoutManagerRemove?.Invoke(null, new[] { loadout });
            return false;
        }

        // ---- CE-2 ----
        private static bool PreTryAttackWorldTarget(Building __instance, GlobalTargetInfo targetInfo, LocalTargetInfo localTarget, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            if (__instance.Map == null || !(bool)pTurretActive.GetValue(__instance))
            {
                __result = false;
                return false;
            }

            float maxRange = (float)pTurretMaxWorldRange.GetValue(__instance);
            int dist = (int)mGetDistancePlanetTiles.Invoke(null, new object[] { __instance.Map.Tile, targetInfo.Tile, (int)(maxRange * 1.5f) });
            if ((float)dist > maxRange)
            {
                __result = false;
                return false;
            }

            int targetMapId = targetInfo.Map != null ? targetInfo.Map.uniqueID : -1;
            bool hasLocalTarget = localTarget.IsValid;
            IntVec3 localTargetCell = hasLocalTarget ? localTarget.Cell : IntVec3.Invalid;
            SyncWorldAttack(__instance, targetInfo.WorldObject, targetInfo.Tile, targetMapId, targetInfo.Cell, hasLocalTarget, localTargetCell);
            __result = true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncWorldAttack(Building turret, WorldObject worldObject, PlanetTile tile, int targetMapId, IntVec3 targetCell, bool hasLocalTarget, IntVec3 localTargetCell)
        {
            if (turret == null || turret.Destroyed || !turret.Spawned || mTryAttackWorldTarget == null)
                return;

            Map targetMap = targetMapId >= 0 ? Find.Maps?.FirstOrDefault(m => m != null && m.uniqueID == targetMapId) : null;
            LocalTargetInfo localTarget = hasLocalTarget ? new LocalTargetInfo(localTargetCell) : LocalTargetInfo.Invalid;

            GlobalTargetInfo gti;
            if (worldObject != null)
            {
                gti = new GlobalTargetInfo(worldObject);
                if (targetMap != null)
                {
                    gti.mapInt = targetMap;
                    gti.tileInt = tile;
                    gti.cellInt = targetCell;
                }
            }
            else if (targetMap != null)
            {
                gti = new GlobalTargetInfo(targetCell, targetMap);
            }
            else
            {
                gti = new GlobalTargetInfo(tile);
            }

            if (worldObject?.Faction != null && turret.Faction != null && worldObject.Faction != turret.Faction
                && worldObject.Faction.RelationWith(turret.Faction, allowNull: true) == null)
            {
                worldObject.Faction.TryMakeInitialRelationsWith(turret.Faction);
            }

            mTryAttackWorldTarget.Invoke(turret, new object[] { gti, localTarget });
        }

        private static bool PreAttackWorldObject(object __instance, object turrets, GlobalTargetInfo targetInfo, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            var wo = targetInfo.WorldObject;
            if (wo == null || wo.Destroyed || wo is DestroyedSettlement || wo.def == WorldObjectDefOf.DestroyedSettlement)
                return true;

            var targetFaction = wo.Faction;
            var turret = fArtilleryTurret?.GetValue(__instance) as Building;
            var turretFaction = turret?.Faction;
            if (targetFaction == null || turretFaction == null)
                return true;

            if (targetFaction == turretFaction || targetFaction == Faction.OfPlayer)
            {
                __result = false;
                return false;
            }

            if (targetFaction.RelationWith(turretFaction, allowNull: true) != null)
                return true;

            // Missing initial relation: sync TryMakeInitialRelationsWith and avoid local mutation + HostileTo NRE.
            SyncMakeInitialRelations(targetFaction, turretFaction);
            if (!targetFaction.def.permanentEnemy && !targetFaction.Hidden)
            {
                var capturedCmd = __instance;
                var capturedTurrets = turrets;
                var capturedTarget = targetInfo;
                Find.WindowStack.Add(new Dialog_MessageBox(
                    "CE_ArtilleryTarget_AttackingAllies".Translate().Formatted(wo.Label, targetFaction.Name),
                    "CE_Yes".Translate(),
                    () =>
                    {
                        mArtilleryTryAttack?.Invoke(capturedCmd, new object[] { capturedTurrets, capturedTarget, LocalTargetInfo.Invalid });
                        Find.WorldTargeter.StopTargeting();
                    },
                    "CE_No".Translate(),
                    () => { Find.WorldTargeter.StopTargeting(); },
                    null,
                    buttonADestructive: true));
                __result = false;
                return false;
            }

            __result = mArtilleryTryAttack != null && (bool)mArtilleryTryAttack.Invoke(__instance, new object[] { turrets, targetInfo, LocalTargetInfo.Invalid });
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncMakeInitialRelations(Faction faction, Faction other)
        {
            if (faction == null || other == null || faction == other)
                return;
            if (faction.RelationWith(other, allowNull: true) == null)
                faction.TryMakeInitialRelationsWith(other);
        }

        // ---- CE-3 ----
        private static bool PreAutoloaderDrop(Building __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;
            SyncAutoloaderDrop(__instance);
            return false;
        }

        private static bool PreAutoloaderForceReload(Building __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;
            SyncAutoloaderForceReload(__instance);
            return false;
        }

        private static bool PreAutoloaderToggleReplace(Building __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null || fShouldReplaceAmmo == null)
                return true;
            bool next = !(bool)fShouldReplaceAmmo.GetValue(__instance);
            SyncAutoloaderSetReplace(__instance, next);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAutoloaderDrop(Building building)
        {
            if (building == null || building.Destroyed || !autoloaderT.IsInstanceOfType(building))
                return;
            mAutoloaderDropLambda?.Invoke(building, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAutoloaderForceReload(Building building)
        {
            if (building == null || building.Destroyed || !autoloaderT.IsInstanceOfType(building))
                return;
            mAutoloaderForceReloadLambda?.Invoke(building, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAutoloaderSetReplace(Building building, bool value)
        {
            if (building == null || building.Destroyed || !autoloaderT.IsInstanceOfType(building) || fShouldReplaceAmmo == null)
                return;
            fShouldReplaceAmmo.SetValue(building, value);
        }

        // ---- CE-4 ----
        private static void PreDrawExtraOptions(object __instance, out LoadoutOptionsSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return;
            var loadout = pCurrentLoadout?.GetValue(__instance);
            if (loadout == null)
                return;
            __state = new LoadoutOptionsSnapshot
            {
                Active = true,
                LoadoutId = (int)fLoadoutUniqueId.GetValue(loadout),
                Loadout = loadout,
                DropUndefined = (bool)fLoadoutDropUndefined.GetValue(loadout),
                AdHoc = (bool)fLoadoutAdHoc.GetValue(loadout),
                AdHocMags = (int)fLoadoutAdHocMags.GetValue(loadout),
                AdHocMass = (int)fLoadoutAdHocMass.GetValue(loadout),
                AdHocBulk = (int)fLoadoutAdHocBulk.GetValue(loadout),
            };
        }

        private static void FinDrawExtraOptions(LoadoutOptionsSnapshot __state)
        {
            if (!__state.Active || __state.Loadout == null)
                return;
            var l = __state.Loadout;
            bool dropU = (bool)fLoadoutDropUndefined.GetValue(l);
            bool adHoc = (bool)fLoadoutAdHoc.GetValue(l);
            int mags = (int)fLoadoutAdHocMags.GetValue(l);
            int mass = (int)fLoadoutAdHocMass.GetValue(l);
            int bulk = (int)fLoadoutAdHocBulk.GetValue(l);
            if (dropU != __state.DropUndefined || adHoc != __state.AdHoc || mags != __state.AdHocMags
                || mass != __state.AdHocMass || bulk != __state.AdHocBulk)
            {
                fLoadoutDropUndefined.SetValue(l, __state.DropUndefined);
                fLoadoutAdHoc.SetValue(l, __state.AdHoc);
                fLoadoutAdHocMags.SetValue(l, __state.AdHocMags);
                fLoadoutAdHocMass.SetValue(l, __state.AdHocMass);
                fLoadoutAdHocBulk.SetValue(l, __state.AdHocBulk);
                SyncLoadoutOptions(__state.LoadoutId, dropU, adHoc, mags, mass, bulk);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncLoadoutOptions(int loadoutId, bool dropUndefined, bool adHoc, int adHocMags, int adHocMass, int adHocBulk)
        {
            var l = mLoadoutManagerGetById?.Invoke(null, new object[] { loadoutId });
            if (l == null) return;
            fLoadoutDropUndefined.SetValue(l, dropUndefined);
            fLoadoutAdHoc.SetValue(l, adHoc);
            fLoadoutAdHocMags.SetValue(l, adHocMags);
            fLoadoutAdHocMass.SetValue(l, adHocMass);
            fLoadoutAdHocBulk.SetValue(l, adHocBulk);
        }

        private static bool PreSetParentId(object __instance, int value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            int id = (int)fLoadoutUniqueId.GetValue(__instance);
            var registered = mLoadoutManagerGetById?.Invoke(null, new object[] { id });
            if (!ReferenceEquals(registered, __instance))
                return true; // Unregistered staging loadout (e.g. Loadout.FromConfig)

            int cur = (int)pLoadoutParentId.GetValue(__instance);
            if (cur != value)
                SyncLoadoutParent(id, value);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncLoadoutParent(int loadoutId, int parentId)
        {
            var l = mLoadoutManagerGetById?.Invoke(null, new object[] { loadoutId });
            if (l == null) return;
            pLoadoutParentId?.SetValue(l, parentId);
        }

        private static bool PreDrawSlotAttachmentMenu(object __instance, int __0)
        {
            if (__0 != 1 || !MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;
            if (TryResolveSlotTarget(__instance, out int loadoutId, out int slotIdx))
            {
                SyncSlotAttachments(loadoutId, slotIdx, new List<string>());
                return false;
            }
            return true;
        }

        private static bool PreDrawSlotApplyAttachments(object __instance, IList __0)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;
            if (__0 == null)
                return false;
            if (TryResolveSlotTarget(__instance, out int loadoutId, out int slotIdx))
            {
                var defNames = new List<string>(__0.Count);
                for (int i = 0; i < __0.Count; i++)
                {
                    var link = __0[i];
                    if (link != null && fAttachmentLinkAttachment.GetValue(link) is Def attDef && !attDef.defName.NullOrEmpty())
                        defNames.Add(attDef.defName);
                }
                SyncSlotAttachments(loadoutId, slotIdx, defNames);
                return false;
            }
            return true;
        }

        private static bool TryResolveSlotTarget(object dispObj, out int loadoutId, out int slotIdx)
        {
            loadoutId = -1;
            slotIdx = -1;
            var dlg = fDispThis?.GetValue(dispObj);
            var slot = fDispSlot?.GetValue(dispObj);
            var loadout = dlg == null ? null : pCurrentLoadout?.GetValue(dlg);
            if (loadout == null || slot == null || pLoadoutOwnSlots?.GetValue(loadout) is not IList ownSlots)
                return false;
            int idx = ownSlots.IndexOf(slot);
            if (idx < 0) return false;
            loadoutId = (int)fLoadoutUniqueId.GetValue(loadout);
            slotIdx = idx;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSlotAttachments(int loadoutId, int slotIdx, List<string> attachmentDefNames)
        {
            var loadout = mLoadoutManagerGetById?.Invoke(null, new object[] { loadoutId });
            if (loadout == null || pLoadoutOwnSlots?.GetValue(loadout) is not IList ownSlots)
                return;
            if (slotIdx < 0 || slotIdx >= ownSlots.Count)
                return;
            var slot = ownSlots[slotIdx];
            if (slot == null || pSlotAttachments?.GetValue(slot) is not IList attachments)
                return;

            attachments.Clear();
            if (attachmentDefNames != null && attachmentDefT != null)
            {
                for (int i = 0; i < attachmentDefNames.Count; i++)
                {
                    var def = GenDefDatabase.GetDefSilentFail(attachmentDefT, attachmentDefNames[i], specialCaseForSoundDefs: false);
                    if (def != null)
                        attachments.Add(def);
                }
            }
        }

        // ---- CE-5 ----
        private static void PostCiwsDialogCtor(Window __instance, IList<ThingDef> ignored)
        {
            if (__instance == null || ignored == null || ciwsBuildingT == null || fCiwsIgnoredDefs == null)
                return;

            Building owner = FindCiwsOwner(ignored);
            if (owner != null)
                CiwsDialogOwners.AddOrUpdate(__instance, owner);
        }

        private static Building FindCiwsOwner(IList<ThingDef> ignoredList)
        {
            var selected = Find.Selector?.SelectedObjectsListForReading;
            if (selected != null)
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    if (selected[i] is Building b && ciwsBuildingT.IsInstanceOfType(b) && ReferenceEquals(fCiwsIgnoredDefs.GetValue(b), ignoredList))
                        return b;
                }
            }
            var map = Find.CurrentMap;
            var buildings = map?.listerBuildings?.allBuildingsColonist;
            if (buildings != null)
            {
                for (int i = 0; i < buildings.Count; i++)
                {
                    var b = buildings[i];
                    if (b != null && ciwsBuildingT.IsInstanceOfType(b) && ReferenceEquals(fCiwsIgnoredDefs.GetValue(b), ignoredList))
                        return b;
                }
            }
            return null;
        }

        private static void PreCiwsDoWindowContents(Window __instance, out CiwsSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return;

            if (fCiwsDialogIgnored?.GetValue(__instance) is not IList<ThingDef> ignored)
                return;

            if (!CiwsDialogOwners.TryGetValue(__instance, out var owner) || owner == null || owner.Destroyed)
            {
                owner = FindCiwsOwner(ignored);
                if (owner == null) return;
                CiwsDialogOwners.AddOrUpdate(__instance, owner);
            }

            __state = new CiwsSnapshot
            {
                Active = true,
                Owner = owner,
                Before = new List<ThingDef>(ignored)
            };
        }

        private static void FinCiwsDoWindowContents(Window __instance, CiwsSnapshot __state)
        {
            if (!__state.Active || __instance == null || __state.Owner == null)
                return;

            if (fCiwsDialogIgnored?.GetValue(__instance) is not IList<ThingDef> ignored)
                return;

            bool changed = ignored.Count != __state.Before.Count;
            if (!changed)
            {
                for (int i = 0; i < ignored.Count; i++)
                {
                    if (ignored[i] != __state.Before[i]) { changed = true; break; }
                }
            }

            if (changed)
            {
                var updated = new List<ThingDef>(ignored);
                ignored.Clear();
                for (int i = 0; i < __state.Before.Count; i++)
                    ignored.Add(__state.Before[i]);
                mCiwsResetFilter?.Invoke(__instance, null);
                SyncCiwsIgnored(__state.Owner, updated);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncCiwsIgnored(Building ciws, List<ThingDef> newIgnored)
        {
            if (ciws == null || ciws.Destroyed || !ciwsBuildingT.IsInstanceOfType(ciws))
                return;

            var list = fCiwsIgnoredDefs?.GetValue(ciws) as List<ThingDef>;
            if (list == null)
            {
                list = new List<ThingDef>();
                fCiwsIgnoredDefs?.SetValue(ciws, list);
            }
            list.Clear();
            if (newIgnored != null)
            {
                for (int i = 0; i < newIgnored.Count; i++)
                {
                    if (newIgnored[i] != null)
                        list.Add(newIgnored[i]);
                }
            }

            if (ciwsDialogT != null && mCiwsResetFilter != null && Find.WindowStack?.Windows != null)
            {
                var windows = Find.WindowStack.Windows;
                for (int i = 0; i < windows.Count; i++)
                {
                    var w = windows[i];
                    if (w != null && ciwsDialogT.IsInstanceOfType(w) && ReferenceEquals(fCiwsDialogIgnored?.GetValue(w), list))
                        mCiwsResetFilter.Invoke(w, null);
                }
            }
        }

        // ---- CE LOWs ----
        private static void ResetHoldTracker()
        {
            try { fHoldTrackerLastPurge?.SetValue(null, 0); } catch { }
        }

        private static bool PreCeSkipSavingPurge() =>
            !(MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving);

        private static void PostLoadoutManagerExposeData()
        {
            if (!MP.IsInMultiplayer || fHoldTrackerLastPurge == null)
                return;
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.LoadingVars)
            {
                int tickLastPurge = (int)fHoldTrackerLastPurge.GetValue(null);
                Scribe_Values.Look(ref tickLastPurge, "mp_holdTrackerTickLastPurge", 0);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                    fHoldTrackerLastPurge.SetValue(null, tickLastPurge);
            }
        }

        private static void PreAddLoadoutExpose(object loadout)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || loadout == null
                || fLoadoutUniqueId == null || mLoadoutManagerGetById == null || mLoadoutManagerGetUniqueId == null)
                return;
            int id = (int)fLoadoutUniqueId.GetValue(loadout);
            if (mLoadoutManagerGetById.Invoke(null, new object[] { id }) != null)
            {
                int nextId = (int)mLoadoutManagerGetUniqueId.Invoke(null, null);
                fLoadoutUniqueId.SetValue(loadout, nextId);
            }
        }

        private static ThingComp FindCompByType(ThingWithComps thing, Type compType)
        {
            if (thing?.AllComps == null || compType == null)
                return null;
            var comps = thing.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] != null && compType.IsInstanceOfType(comps[i]))
                    return comps[i];
            }
            return null;
        }

        private static void SyncCompAmmoUser(SyncWorker sync, ref ThingComp comp)
        {
            if (sync.isWriting)
            {
                if (comp == null)
                {
                    sync.Write((byte)0);
                    return;
                }
                var parent = comp.parent;
                if (parent != null && autoloaderT != null && autoloaderT.IsInstanceOfType(parent))
                {
                    sync.Write((byte)2);
                    sync.Write<Thing>(parent);
                    return;
                }
                Thing caster = parent?.GetComp<CompEquippable>()?.PrimaryVerb?.Caster;
                if (caster == null && fCompAmmoTurret != null)
                    caster = fCompAmmoTurret.GetValue(comp) as Thing;
                if (caster != null && turretGunCeT != null && turretGunCeT.IsInstanceOfType(caster))
                {
                    sync.Write((byte)1);
                    sync.Write(caster);
                }
                else
                {
                    sync.Write((byte)3);
                    sync.Write(comp);
                }
            }
            else
            {
                byte mode = sync.Read<byte>();
                if (mode == 1)
                {
                    var turret = sync.Read<Thing>();
                    comp = turret != null && turretGunCeT != null && turretGunCeT.IsInstanceOfType(turret)
                        ? pTurretCompAmmo?.GetValue(turret) as ThingComp
                        : null;
                }
                else if (mode == 2)
                {
                    var loader = sync.Read<Thing>() as ThingWithComps;
                    comp = FindCompByType(loader, compAmmoUserT);
                }
                else if (mode == 3)
                {
                    var tc = sync.Read<ThingComp>();
                    comp = tc != null && compAmmoUserT != null && compAmmoUserT.IsInstanceOfType(tc) ? tc : null;
                }
                else
                {
                    comp = null;
                }
            }
        }

        private static void SyncCompFireMode(SyncWorker sync, ref ThingComp comp)
        {
            if (sync.isWriting)
            {
                if (comp == null)
                {
                    sync.Write((byte)0);
                    return;
                }
                Thing caster = comp.parent?.GetComp<CompEquippable>()?.PrimaryVerb?.Caster;
                if (caster != null && turretGunCeT != null && turretGunCeT.IsInstanceOfType(caster))
                {
                    sync.Write((byte)1);
                    sync.Write(caster);
                }
                else
                {
                    sync.Write((byte)2);
                    sync.Write(comp);
                }
            }
            else
            {
                byte mode = sync.Read<byte>();
                if (mode == 1)
                {
                    var turret = sync.Read<Thing>();
                    comp = turret != null && turretGunCeT != null && turretGunCeT.IsInstanceOfType(turret)
                        ? pTurretCompFireModes?.GetValue(turret) as ThingComp
                        : null;
                }
                else if (mode == 2)
                {
                    var tc = sync.Read<ThingComp>();
                    comp = tc != null && compFireModesT != null && compFireModesT.IsInstanceOfType(tc) ? tc : null;
                }
                else
                {
                    comp = null;
                }
            }
        }

        private static bool PreCeFirstArgNonNull(object __0) => !MP.IsInMultiplayer || __0 != null;

        private static bool PreCeUnloadAmmoUsers(IList __0)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null) return false;
            for (int i = __0.Count - 1; i >= 0; i--)
            {
                if (__0[i] == null)
                    __0.RemoveAt(i);
            }
            return __0.Count > 0;
        }

        private static bool PreCePickupNullGuard(Pawn pawn, Thing item)
        {
            if (!MP.IsInMultiplayer) return true;
            return pawn != null && !pawn.Destroyed && !pawn.Dead && pawn.jobs != null
                && item != null && !item.Destroyed;
        }

        private static bool PreCeStabilizeNullGuard(Pawn pawn, Pawn patient)
        {
            if (!MP.IsInMultiplayer) return true;
            return pawn != null && !pawn.Destroyed && !pawn.Dead && pawn.Spawned && pawn.jobs != null && pawn.carryTracker != null
                && patient != null && !patient.Destroyed && !patient.Dead && patient.Spawned;
        }

        private static bool PreCeITabIngestGuard(ITab_Pawn_Gear __instance, Thing __0)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__instance == null || __0 == null || __0.Destroyed) return false;
            var pawn = __instance.SelPawn ?? (__instance.SelThing as Corpse)?.InnerPawn;
            return pawn != null && !pawn.Destroyed && pawn.jobs != null;
        }

        private static bool PreCeITabDropGuard(ITab_Pawn_Gear __instance, Thing __0)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__instance == null || __0 == null || __0.Destroyed) return false;
            var pawn = __instance.SelPawn ?? (__instance.SelThing as Corpse)?.InnerPawn;
            return pawn != null && !pawn.Destroyed;
        }

        private static bool PreCeTransferEquipmentGuard(Pawn p)
        {
            if (!MP.IsInMultiplayer) return true;
            return p != null && !p.Destroyed && p.equipment?.Primary != null && p.inventory?.innerContainer != null;
        }

        private static bool PreCeSwitchWeaponGuard(object __0, ThingWithComps __1)
        {
            if (!MP.IsInMultiplayer) return true;
            return __0 != null && __1 != null && !__1.Destroyed;
        }

        private static bool PreCeReloadApparelGuard(Pawn p, Apparel apparel, Thing thing)
        {
            if (!MP.IsInMultiplayer) return true;
            return p != null && !p.Destroyed && p.jobs != null
                && apparel != null && !apparel.Destroyed
                && thing != null && !thing.Destroyed;
        }

        private static bool PreCePawnThingGuard(Pawn p, Thing thing)
        {
            if (!MP.IsInMultiplayer) return true;
            return p != null && !p.Destroyed && thing != null;
        }

        private static bool PreCePawnOnlyGuard(Pawn p)
        {
            if (!MP.IsInMultiplayer) return true;
            return p != null && !p.Destroyed;
        }

        internal static bool AddQueueOrderDownFlag(MethodBase target)
        {
            if (target == null) return false;
            var syncT = AccessTools.TypeByName("Multiplayer.Client.Sync");
            var handlerT = AccessTools.TypeByName("Multiplayer.Client.SyncHandler");
            if (syncT == null || handlerT == null) return false;
            var mapF = AccessTools.Field(syncT, "methodBaseToInternalId");
            var listF = AccessTools.Field(syncT, "internalIdToSyncMethod");
            var ctxF = AccessTools.Field(handlerT, "context");
            if (mapF == null || listF == null || ctxF == null) return false;
            if (mapF.GetValue(null) is not IDictionary map || listF.GetValue(null) is not IList list)
                return false;
            if (!map.Contains(target))
                return false;
            int id = (int)map[target];
            if (id < 0 || id >= list.Count)
                return false;
            var handler = list[id];
            if (handler == null || !handlerT.IsInstanceOfType(handler))
                return false;
            var cur = (SyncContext)ctxF.GetValue(handler);
            ctxF.SetValue(handler, cur | SyncContext.QueueOrder_Down);
            return true;
        }

        private static void ApplyCeQueueOrderFlags()
        {
            try
            {
                int n = 0;
                var targets = new MethodBase[]
                {
                    AccessTools.DeclaredMethod("CombatExtended.Pickup_Utility:Pickup"),
                    AccessTools.DeclaredMethod("CombatExtended.Pickup_Utility:PickupAll"),
                    AccessTools.DeclaredMethod("CombatExtended.Pickup_Utility:PickupCount"),
                    AccessTools.DeclaredMethod("CombatExtended.Stabilization_Utility:Stabilize"),
                    AccessTools.DeclaredMethod("CombatExtended.Stabilization_Utility:AssignStabilizeJob"),
                    AccessTools.DeclaredMethod("CombatExtended.ITab_Inventory:SyncedInterfaceIngest"),
                    AccessTools.DeclaredMethod("CombatExtended.ITab_Inventory:SyncedInterfaceDropHaul"),
                    AccessTools.DeclaredMethod("CombatExtended.ITab_Inventory:SyncedInterfaceDrop"),
                    AccessTools.DeclaredMethod("CombatExtended.ITab_Inventory:SyncedReloadApparel"),
                    AccessTools.DeclaredMethod("CombatExtended.Verb_LaunchProjectileStaticCE:OrderForceTarget"),
                    AccessTools.DeclaredMethod("CombatExtended.Verb_ShootCEOneUseStatic:OrderForceTarget"),
                };
                for (int i = 0; i < targets.Length; i++)
                {
                    if (AddQueueOrderDownFlag(targets[i]))
                        n++;
                }
                Log.Message($"{Tag}applied SyncContext.QueueOrder_Down to {n}/{targets.Length} CE SyncMethods.");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "ApplyCeQueueOrderFlags warning: " + ex.Message);
            }
        }

        private static void PostProjectileCeExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;

            if (psyBulletT != null && psyBulletT.IsInstanceOfType(__instance))
            {
                if (fPsyBulletDamage != null)
                {
                    float dmg = (float)fPsyBulletDamage.GetValue(__instance);
                    Scribe_Values.Look(ref dmg, "mp_psyDamageAmount", 0f);
                    if (Scribe.mode == LoadSaveMode.LoadingVars)
                        fPsyBulletDamage.SetValue(__instance, dmg);
                }
                if (fPsyBulletPen != null)
                {
                    float pen = (float)fPsyBulletPen.GetValue(__instance);
                    Scribe_Values.Look(ref pen, "mp_psyPenetrationAmount", 0f);
                    if (Scribe.mode == LoadSaveMode.LoadingVars)
                        fPsyBulletPen.SetValue(__instance, pen);
                }
            }
            else if (psyRocketT != null && psyRocketT.IsInstanceOfType(__instance) && fPsyRocketDamage != null)
            {
                float dmg = (float)fPsyRocketDamage.GetValue(__instance);
                Scribe_Values.Look(ref dmg, "mp_psyDamageAmount", 0f);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                    fPsyRocketDamage.SetValue(__instance, dmg);
            }
        }
    }

    // ---- 2. memegoddess.smartmedicine (UI FilterInjuriesForMedCount mutation restore + StockUpSettingsAsCounts cache bypass) ----
    [MpCompatFor("memegoddess.smartmedicine")]
    [MpCompatFor("uuugggg.smartmedicine")]
    internal class FieldV2SmartMedicineFixes
    {
        private const string Tag = "[MPCompat - SmartMedicine Wave2A] ";

        private static Type defaultCareFixT;
        private static FieldInfo fOriginalCare;
        private static FieldInfo fOriginalCareExpiry;
        private static MethodInfo mStockUpSettings;
        private static FieldInfo fStockUpCache;
        private static FieldInfo fStockUpCacheExpire;

        private struct MedCountUiSnapshot
        {
            public bool Active;
            public Pawn Pawn;
            public MedicalCareCategory PrevMedCare;
            public IDictionary OrigCareDict;
            public bool HadOrigCare;
            public object PrevOrigCareVal;
            public IDictionary OrigExpDict;
            public bool HadOrigExp;
            public object PrevOrigExpVal;
        }

        public FieldV2SmartMedicineFixes(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SmartMedicineFixes);
                int patched = 0;

                defaultCareFixT = AccessTools.TypeByName("SmartMedicine.DefaultCareFix");
                if (defaultCareFixT != null)
                {
                    fOriginalCare = AccessTools.Field(defaultCareFixT, "OriginalCare");
                    fOriginalCareExpiry = AccessTools.Field(defaultCareFixT, "OriginalCareExpiry");
                }

                var filterM = AccessTools.DeclaredMethod("SmartMedicine.GetMedicineCountToFullyHeal_Patch:FilterInjuriesForMedCount",
                    new[] { typeof(List<Hediff>) });
                if (filterM != null && defaultCareFixT != null && fOriginalCare != null && fOriginalCareExpiry != null)
                {
                    if (Track2SMF.Patch(filterM, me, prefix: nameof(PreFilterInjuries), finalizer: nameof(FinFilterInjuries),
                        prefixPriority: Priority.First, label: "SmartMedicine FilterInjuriesForMedCount"))
                        patched++;
                }

                var stockUtilT = AccessTools.TypeByName("SmartMedicine.StockUpUtility");
                if (stockUtilT != null)
                {
                    mStockUpSettings = AccessTools.DeclaredMethod(stockUtilT, "StockUpSettings", new[] { typeof(Pawn) });
                    fStockUpCache = AccessTools.Field(stockUtilT, "_cache");
                    fStockUpCacheExpire = AccessTools.Field(stockUtilT, "_cacheExpire");
                    var asCountsM = AccessTools.DeclaredMethod(stockUtilT, "StockUpSettingsAsCounts", new[] { typeof(Pawn) });

                    if (asCountsM != null && mStockUpSettings != null)
                    {
                        if (Track2SMF.Patch(asCountsM, me, prefix: nameof(PreStockUpSettingsAsCounts),
                            prefixPriority: Priority.First, label: "SmartMedicine StockUpUtility.StockUpSettingsAsCounts"))
                            patched++;
                    }
                    if (fStockUpCache != null || fStockUpCacheExpire != null)
                        Track2SMF.RegisterReset(ResetStockUpCache);
                }

                Log.Message($"{Tag}patched {patched}/2 sites (FilterInjuriesForMedCount UI snapshot/restore + StockUpSettingsAsCounts cache bypass).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreFilterInjuries(List<Hediff> hediffs, out MedCountUiSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || hediffs == null || hediffs.Count == 0)
                return;

            var pawn = hediffs[0]?.pawn;
            if (pawn?.playerSettings == null)
                return;

            var comp = Current.Game?.GetComponent(defaultCareFixT);
            var origDict = comp == null ? null : fOriginalCare?.GetValue(comp) as IDictionary;
            var expDict = comp == null ? null : fOriginalCareExpiry?.GetValue(comp) as IDictionary;

            bool hadOrig = origDict != null && origDict.Contains(pawn);
            bool hadExp = expDict != null && expDict.Contains(pawn);

            __state = new MedCountUiSnapshot
            {
                Active = true,
                Pawn = pawn,
                PrevMedCare = pawn.playerSettings.medCare,
                OrigCareDict = origDict,
                HadOrigCare = hadOrig,
                PrevOrigCareVal = hadOrig ? origDict[pawn] : null,
                OrigExpDict = expDict,
                HadOrigExp = hadExp,
                PrevOrigExpVal = hadExp ? expDict[pawn] : null
            };
        }

        private static void FinFilterInjuries(MedCountUiSnapshot __state)
        {
            if (!__state.Active || __state.Pawn?.playerSettings == null)
                return;

            __state.Pawn.playerSettings.medCare = __state.PrevMedCare;
            if (__state.OrigCareDict != null)
            {
                if (__state.HadOrigCare) __state.OrigCareDict[__state.Pawn] = __state.PrevOrigCareVal;
                else __state.OrigCareDict.Remove(__state.Pawn);
            }
            if (__state.OrigExpDict != null)
            {
                if (__state.HadOrigExp) __state.OrigExpDict[__state.Pawn] = __state.PrevOrigExpVal;
                else __state.OrigExpDict.Remove(__state.Pawn);
            }
        }

        private static bool PreStockUpSettingsAsCounts(Pawn pawn, ref List<ThingDefCount> __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var res = new List<ThingDefCount>();
            if (pawn != null && mStockUpSettings?.Invoke(null, new object[] { pawn }) is Dictionary<ThingDef, int> settings)
            {
                foreach (var kv in settings)
                {
                    if (kv.Key != null)
                        res.Add(new ThingDefCount(kv.Key, kv.Value));
                }
            }
            __result = res;
            return false;
        }

        private static void ResetStockUpCache()
        {
            Track2SMF.ClearFieldCollection(fStockUpCache);
            try { fStockUpCacheExpire?.SetValue(null, -1); } catch { }
        }
    }

    // ---- 3. cruesoe.semirandompfork.continued (ResearchTracker.get_AutoPickArmed) ----
    [MpCompatFor("cruesoe.semirandompfork.continued")]
    internal class FieldV2SemiRandomResearchFixes
    {
        private const string Tag = "[MPCompat - SemiRandomResearch Wave2A] ";
        private static FieldInfo fResearchTabOpened;

        public FieldV2SemiRandomResearchFixes(ModContentPack mod)
        {
            var trackerT = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchTracker");
            if (trackerT == null)
            {
                Log.Warning(Tag + "CM_Semi_Random_Research.ResearchTracker not found.");
                return;
            }
            fResearchTabOpened = AccessTools.Field(trackerT, "researchTabOpened");
            var getter = AccessTools.DeclaredPropertyGetter(trackerT, "AutoPickArmed");
            if (getter != null && fResearchTabOpened != null)
            {
                if (Track2SMF.Patch(getter, typeof(FieldV2SemiRandomResearchFixes), prefix: nameof(PreGetAutoPickArmed),
                    prefixPriority: Priority.First, label: "SemiRandomResearch ResearchTracker.get_AutoPickArmed"))
                    Log.Message(Tag + "patched ResearchTracker.get_AutoPickArmed to use synced researchTabOpened in MP.");
            }
        }

        private static bool PreGetAutoPickArmed(object __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || __instance == null || fResearchTabOpened == null)
                return true;
            __result = (bool)fResearchTabOpened.GetValue(__instance);
            return false;
        }
    }

    // ---- 4. memegoddess.tdfindlib (RemakeList, OnScreen, godMode, Ideology null-guards, static resets) ----
    [MpCompatFor("memegoddess.tdfindlib")]
    internal class FieldV2TdFindLibFixes
    {
        private const string Tag = "[MPCompat - TdFindLib Wave2A] ";

        [ThreadStatic] private static Map activeBillMap;

        private static FieldInfo fChangedSinceRemake;
        private static FieldInfo fAllKnownThingsList;
        private static FieldInfo fHediffAdded;

        private static readonly FieldInfo DebugGodModeF = AccessTools.Field(typeof(DebugSettings), nameof(DebugSettings.godMode));
        private static readonly MethodInfo EffectiveGodModeM = AccessTools.Method(typeof(FieldV2TdFindLibFixes), nameof(EffectiveGodMode));
        private static readonly MethodInfo ListMapAddM = AccessTools.Method(typeof(List<Map>), nameof(List<Map>.Add), new[] { typeof(Map) });
        private static readonly MethodInfo AddSearchMapDetM = AccessTools.Method(typeof(FieldV2TdFindLibFixes), nameof(AddSearchMapDeterministic));
        private static readonly MethodInfo FactionOfPlayerGetter = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        private static readonly FieldInfo FactionIdeosF = AccessTools.Field(typeof(Faction), nameof(Faction.ideos));
        private static readonly MethodInfo PrimaryIdeoGetter = AccessTools.PropertyGetter(typeof(FactionIdeosTracker), nameof(FactionIdeosTracker.PrimaryIdeo));
        private static readonly MethodInfo SafePrimaryIdeoM = AccessTools.Method(typeof(FieldV2TdFindLibFixes), nameof(SafePrimaryIdeo));

        public FieldV2TdFindLibFixes(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2TdFindLibFixes);
                int patched = 0;

                // Optional Everybody_Gets_One bill map tracker
                var egoCountForM = AccessTools.DeclaredMethod("Everybody_Gets_One.PersonCountWorldComp:CountFor", new[] { typeof(Bill_Production) });
                if (egoCountForM != null)
                {
                    if (Track2SMF.Patch(egoCountForM, me, prefix: nameof(PreEgoCountFor), finalizer: nameof(FinEgoCountFor),
                        label: "EverybodyGetsOne PersonCountWorldComp.CountFor"))
                        patched++;
                }

                // QuerySearch.RemakeList (changedSinceRemake + CurMap deterministic + godMode) & QuerySearch.Get (godMode)
                var qsT = AccessTools.TypeByName("TD_Find_Lib.QuerySearch");
                if (qsT != null)
                {
                    fChangedSinceRemake = AccessTools.Field(qsT, "changedSinceRemake");
                    var remakeM = AccessTools.DeclaredMethod(qsT, "RemakeList", Type.EmptyTypes);
                    if (remakeM != null && fChangedSinceRemake != null)
                    {
                        if (Track2SMF.Patch(remakeM, me, prefix: nameof(PreRemakeList), transpiler: nameof(TranspileRemakeList),
                            prefixPriority: Priority.First, label: "TdFindLib QuerySearch.RemakeList"))
                            patched++;
                    }

                    var getM = AccessTools.DeclaredMethod(qsT, "Get");
                    if (getM != null)
                    {
                        if (Track2SMF.Patch(getM, me, transpiler: nameof(TranspileGodMode),
                            label: "TdFindLib QuerySearch.Get"))
                            patched++;
                    }
                }

                // ThingQueryOnScreen.AppliesDirectlyTo -> false in sim
                var onScreenM = AccessTools.DeclaredMethod("TD_Find_Lib.ThingQueryOnScreen:AppliesDirectlyTo", new[] { typeof(Thing) });
                if (Track2SMF.Patch(onScreenM, me, prefix: nameof(PreOnScreenApplies), prefixPriority: Priority.First,
                    label: "TdFindLib ThingQueryOnScreen.AppliesDirectlyTo"))
                    patched++;

                // ContentsUtility.AddAllKnownThingsInside (and AllKnownThingsInside / CanPeekMap) godMode
                var contentsT = AccessTools.TypeByName("TD_Find_Lib.ContentsUtility");
                if (contentsT != null)
                {
                    fAllKnownThingsList = AccessTools.Field(contentsT, "_allKnownThingsList");
                    foreach (var name in new[] { "AddAllKnownThingsInside", "AllKnownThingsInside", "CanPeekMap" })
                    {
                        var m = AccessTools.DeclaredMethod(contentsT, name);
                        if (m != null && Track2SMF.Patch(m, me, transpiler: nameof(TranspileGodMode),
                            label: "TdFindLib ContentsUtility." + name))
                            patched++;
                    }
                }

                // 4 Ideology query classes: null-guard Faction.OfPlayer?.ideos?.PrimaryIdeo
                foreach (var ideoTypeName in new[]
                {
                    "TDFindLib_Ideology.ThingQueryIdeoligion",
                    "TDFindLib_Ideology.ThingQueryIdeoXenotype",
                    "TDFindLib_Ideology.ThingQueryVeneratedAnimal",
                    "TDFindLib_Ideology.ThingQueryWeaponDisposition"
                })
                {
                    var m = AccessTools.DeclaredMethod(ideoTypeName + ":AppliesDirectlyTo", new[] { typeof(Thing) });
                    if (m != null && Track2SMF.Patch(m, me, transpiler: nameof(TranspileSafePrimaryIdeo),
                        label: "TdFindLib " + ideoTypeName + ".AppliesDirectlyTo"))
                        patched++;
                }

                var accT = AccessTools.TypeByName("TD_Find_Lib.ThingQueryAccessible");
                fHediffAdded = accT == null ? null : AccessTools.Field(accT, "_hediffAdded");
                Track2SMF.RegisterReset(ResetStatics);

                Log.Message($"{Tag}patched {patched} sites (EGO bill map, RemakeList, OnScreen, godMode, 4x Ideology PrimaryIdeo, static resets).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreEgoCountFor(Bill_Production bill, out Map __state)
        {
            __state = activeBillMap;
            activeBillMap = bill?.Map;
        }

        private static void FinEgoCountFor(Map __state)
        {
            activeBillMap = __state;
        }

        private static void PreRemakeList(object __instance)
        {
            if (MP.IsInMultiplayer && !MP.InInterface && __instance != null && fChangedSinceRemake != null)
                fChangedSinceRemake.SetValue(__instance, true);
        }

        private static bool PreOnScreenApplies(ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.InInterface)
                return true;
            __result = false;
            return false;
        }

        internal static bool EffectiveGodMode()
            => (MP.IsInMultiplayer && !MP.InInterface) ? false : DebugSettings.godMode;

        internal static void AddSearchMapDeterministic(List<Map> resultMaps, Map currentMap)
        {
            if (resultMaps == null) return;
            if (!MP.IsInMultiplayer || MP.InInterface)
            {
                resultMaps.Add(currentMap);
                return;
            }
            if (activeBillMap != null)
                resultMaps.Add(activeBillMap);
            else if (Find.Maps != null)
                resultMaps.AddRange(Find.Maps);
        }

        internal static Ideo SafePrimaryIdeo()
            => Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo;

        private static IEnumerable<CodeInstruction> TranspileRemakeList(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (ListMapAddM != null && ci.Calls(ListMapAddM))
                {
                    yield return new CodeInstruction(OpCodes.Call, AddSearchMapDetM).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                if (DebugGodModeF != null && ci.LoadsField(DebugGodModeF))
                {
                    yield return new CodeInstruction(OpCodes.Call, EffectiveGodModeM).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileGodMode(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (DebugGodModeF != null && ci.LoadsField(DebugGodModeF))
                {
                    yield return new CodeInstruction(OpCodes.Call, EffectiveGodModeM).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileSafePrimaryIdeo(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var list = instructions.ToList();
            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (i + 2 < list.Count
                    && FactionOfPlayerGetter != null && list[i].Calls(FactionOfPlayerGetter)
                    && FactionIdeosF != null && list[i + 1].LoadsField(FactionIdeosF)
                    && PrimaryIdeoGetter != null && list[i + 2].Calls(PrimaryIdeoGetter))
                {
                    var call = new CodeInstruction(OpCodes.Call, SafePrimaryIdeoM);
                    call.MoveLabelsFrom(list[i]);
                    call.MoveBlocksFrom(list[i]);
                    yield return call;
                    i += 2;
                    replaced++;
                    continue;
                }
                yield return list[i];
            }
            if (replaced == 0)
                Log.Warning($"{Tag}TranspileSafePrimaryIdeo replaced 0 patterns in {original?.DeclaringType?.FullName}:{original?.Name}.");
        }

        private static void ResetStatics()
        {
            Track2SMF.ClearFieldCollection(fAllKnownThingsList);
            Track2SMF.ClearFieldCollection(fHediffAdded);
            activeBillMap = null;
        }
    }

    // ---- 5. maux36.rimbody (RimbodyCardUtility sync, PhysiqueCacheManager, PostLoadInit Rand, shouldTrack multifaction) ----
    [MpCompatFor("maux36.rimbody")]
    internal class FieldV2RimbodyFixes
    {
        private const string Tag = "[MPCompat - Rimbody Wave2A] ";

        [ThreadStatic] private static bool inDrawRimbodyCard;
        [ThreadStatic] private static bool resetBodyRequested;

        private static Type compPhysiqueT;
        private static FieldInfo fUseMuscleGoal;
        private static FieldInfo fMuscleGoal;
        private static FieldInfo fUseFatgoal;
        private static FieldInfo fFatGoal;
        private static FieldInfo fMuscleMass;
        private static FieldInfo fBodyFat;
        private static MethodInfo mResetBody;
        private static FieldInfo fCompPhysiqueCache;

        // 5) Host-synced RimbodySettings (prevents BodyFat/MuscleMass/MoveSpeed/fatigue drift across PCs)
        internal static bool SettingsSyncActive;
        private static Type rimbodyModT;
        private static Type rimbodySettingsT;
        private static FieldInfo fCalcEveryTick, fNonSenescentPoint;
        private static FieldInfo fFatThresholdFat, fFatThresholdThin, fMuscleThresholdHulk, fMuscleThresholdThin;
        private static FieldInfo fGracePeriod, fRateFactor, fWorkOutGainEfficiency, fCarryRateMultiplier;
        private static FieldInfo fGenderDifference, fUseFatigue, fUseExhaustion, fWorkoutDuringRecTime, fUseRecToSelect;

        internal sealed class RimbodySettingsSnapshot
        {
            public int calcEveryTick = 75;
            public int nonSenescentpoint = 25;
            public float fatThresholdFat = 35f;
            public float fatThresholdThin = 15f;
            public float muscleThresholdHulk = 35f;
            public float muscleThresholdThin = 15f;
            public float gracePeriod = 1f;
            public float rateFactor = 1f;
            public float workOutGainEfficiency = 1f;
            public float carryRateMultiplier = 1f;
            public bool genderDifference = true;
            public bool useFatigue = true;
            public bool useExhaustion;
            public bool workoutDuringRecTime = true;
            public bool useRecToSelect;
        }

        private static RimbodySettingsSnapshot localSettingsBackup;
        private static bool sessionSettingsApplied;
        [ThreadStatic] private static bool inSettingsWindow;

        private struct PhysiqueUiSnapshot
        {
            public bool Active;
            public ThingComp Comp;
            public bool UseMuscleGoal;
            public float MuscleGoal;
            public bool UseFatgoal;
            public float FatGoal;
            public float MuscleMass;
            public float BodyFat;
            public bool PrevInDraw;
            public bool PrevResetReq;
        }

        public FieldV2RimbodyFixes(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2RimbodyFixes);
                int patched = 0;

                compPhysiqueT = AccessTools.TypeByName("Maux36.Rimbody.CompPhysique");
                var cardUtilT = AccessTools.TypeByName("Maux36.Rimbody.RimbodyCardUtility");
                var cacheMgrT = AccessTools.TypeByName("Maux36.Rimbody.PhysiqueCacheManager");
                var utilT = AccessTools.TypeByName("Maux36.Rimbody.Rimbody_Utility");

                if (compPhysiqueT != null)
                {
                    fUseMuscleGoal = AccessTools.Field(compPhysiqueT, "useMuscleGoal");
                    fMuscleGoal = AccessTools.Field(compPhysiqueT, "MuscleGoal");
                    fUseFatgoal = AccessTools.Field(compPhysiqueT, "useFatgoal");
                    fFatGoal = AccessTools.Field(compPhysiqueT, "FatGoal");
                    fMuscleMass = AccessTools.Field(compPhysiqueT, "MuscleMass");
                    fBodyFat = AccessTools.Field(compPhysiqueT, "BodyFat");
                    mResetBody = AccessTools.DeclaredMethod(compPhysiqueT, "ResetBody", Type.EmptyTypes);

                    // 1) Sync DrawRimbodyCard + RimbodyIntegrationPatch DrawRimbodyExtension UI edits + ResetBody
                    var drawCardM = cardUtilT == null ? null : AccessTools.DeclaredMethod(cardUtilT, "DrawRimbodyCard", new[] { typeof(Rect), typeof(Pawn) });
                    var healthExtT = AccessTools.TypeByName("RimbodyIntegrationPatch.RimbodyHealthTabExtension");
                    var drawExtM = healthExtT == null ? null : AccessTools.DeclaredMethod(healthExtT, "DrawRimbodyExtension", new[] { typeof(Rect), typeof(Pawn) });
                    if ((drawCardM != null || drawExtM != null) && fUseMuscleGoal != null && fMuscleGoal != null && fUseFatgoal != null
                        && fFatGoal != null && fMuscleMass != null && fBodyFat != null && mResetBody != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncEditPhysique)).CancelIfAnyArgNull();
                        if (drawCardM != null && Track2SMF.Patch(drawCardM, me, prefix: nameof(PreDrawRimbodyCard), finalizer: nameof(FinDrawRimbodyCard),
                            label: "Rimbody RimbodyCardUtility.DrawRimbodyCard"))
                            patched++;
                        if (drawExtM != null && Track2SMF.Patch(drawExtM, me, prefix: nameof(PreDrawRimbodyCard), finalizer: nameof(FinDrawRimbodyCard),
                            label: "RimbodyIntegrationPatch RimbodyHealthTabExtension.DrawRimbodyExtension"))
                            patched++;
                        if (Track2SMF.Patch(mResetBody, me, prefix: nameof(PreResetBody), prefixPriority: Priority.First,
                            label: "Rimbody CompPhysique.ResetBody"))
                            patched++;
                    }

                    // 3) Deterministic Rand around CompPhysique.PhysiqueValueSetup during PostLoadInit
                    var setupM = AccessTools.DeclaredMethod(compPhysiqueT, "PhysiqueValueSetup", new[] { typeof(bool) });
                    if (Track2SMF.Patch(setupM, me, prefix: nameof(PrePhysiqueValueSetup), finalizer: nameof(FinPhysiqueValueSetup),
                        prefixPriority: Priority.First, label: "Rimbody CompPhysique.PhysiqueValueSetup"))
                        patched++;
                }

                // 2) PhysiqueCacheManager reset + stale eviction
                if (cacheMgrT != null)
                {
                    fCompPhysiqueCache = AccessTools.Field(cacheMgrT, "CompPhysiqueCache");
                    if (fCompPhysiqueCache != null)
                        Track2SMF.RegisterReset(ResetPhysiqueCache);

                    var getCachedM = AccessTools.DeclaredMethod(cacheMgrT, "GetCompPhysiqueCached", new[] { typeof(Pawn) });
                    if (getCachedM != null && fCompPhysiqueCache != null)
                    {
                        if (Track2SMF.Patch(getCachedM, me, prefix: nameof(PreGetCompPhysiqueCached), prefixPriority: Priority.First,
                            label: "Rimbody PhysiqueCacheManager.GetCompPhysiqueCached"))
                            patched++;
                    }
                }

                // 4) Rimbody_Utility.shouldTrack multifaction
                var shouldTrackM = utilT == null ? null : AccessTools.DeclaredMethod(utilT, "shouldTrack", new[] { typeof(Pawn) });
                if (Track2SMF.Patch(shouldTrackM, me, prefix: nameof(PreShouldTrack), prefixPriority: Priority.First,
                    label: "Rimbody Rimbody_Utility.shouldTrack"))
                    patched++;

                // 5) Host-synced RimbodySettings (static thresholds/rates/fatigue flags)
                rimbodyModT = AccessTools.TypeByName("Maux36.Rimbody.Rimbody");
                rimbodySettingsT = AccessTools.TypeByName("Maux36.Rimbody.RimbodySettings");
                if (rimbodyModT != null && rimbodySettingsT != null)
                {
                    fCalcEveryTick = AccessTools.Field(rimbodySettingsT, "CalcEveryTick");
                    fNonSenescentPoint = AccessTools.Field(rimbodySettingsT, "nonSenescentpoint");
                    fFatThresholdFat = AccessTools.Field(rimbodySettingsT, "fatThresholdFat");
                    fFatThresholdThin = AccessTools.Field(rimbodySettingsT, "fatThresholdThin");
                    fMuscleThresholdHulk = AccessTools.Field(rimbodySettingsT, "muscleThresholdHulk");
                    fMuscleThresholdThin = AccessTools.Field(rimbodySettingsT, "muscleThresholdThin");
                    fGracePeriod = AccessTools.Field(rimbodySettingsT, "gracePeriod");
                    fRateFactor = AccessTools.Field(rimbodySettingsT, "rateFactor");
                    fWorkOutGainEfficiency = AccessTools.Field(rimbodySettingsT, "WorkOutGainEfficiency");
                    fCarryRateMultiplier = AccessTools.Field(rimbodySettingsT, "carryRateMultiplier");
                    fGenderDifference = AccessTools.Field(rimbodySettingsT, "genderDifference");
                    fUseFatigue = AccessTools.Field(rimbodySettingsT, "useFatigue");
                    fUseExhaustion = AccessTools.Field(rimbodySettingsT, "useExhaustion");
                    fWorkoutDuringRecTime = AccessTools.Field(rimbodySettingsT, "workoutDuringRecTime");
                    fUseRecToSelect = AccessTools.Field(rimbodySettingsT, "useRecToSelect");

                    if (fCalcEveryTick != null && fFatThresholdFat != null && fMuscleThresholdHulk != null && fRateFactor != null && fUseFatigue != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRimbodySettings)).SetHostOnly();
                        var doWin = AccessTools.DeclaredMethod(rimbodyModT, "DoSettingsWindowContents", new[] { typeof(Rect) });
                        if (doWin != null)
                        {
                            Track2SMF.Patch(doWin, me, prefix: nameof(PreDoSettingsWindow), finalizer: nameof(FinalizerDoSettingsWindow),
                                label: "Rimbody Rimbody.DoSettingsWindowContents");
                        }
                        var writeSettings = AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings));
                        if (writeSettings != null)
                        {
                            Track2SMF.Patch(writeSettings, me,
                                prefix: nameof(PreWriteSettings),
                                postfix: nameof(PostWriteSettings),
                                finalizer: nameof(FinalizerWriteSettings),
                                label: "Rimbody Mod.WriteSettings");
                        }
                        Track2SMF.RegisterReset(RestoreLocalSettings);
                        SettingsSyncActive = true;
                        patched++;
                    }
                }

                Log.Message($"{Tag}patched {patched} sites (DrawRimbodyCard/DrawRimbodyExtension sync, ResetBody, PhysiqueValueSetup Rand, cache eviction/reset, shouldTrack multifaction, RimbodySettings sync).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static ThingComp GetCompPhysique(Pawn pawn)
        {
            if (pawn == null || compPhysiqueT == null || pawn.AllComps == null)
                return null;
            var comps = pawn.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (compPhysiqueT.IsInstanceOfType(comps[i]))
                    return comps[i];
            }
            return null;
        }

        private static void PreDrawRimbodyCard(Pawn pawn, out PhysiqueUiSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || pawn == null)
                return;

            var comp = GetCompPhysique(pawn);
            if (comp == null)
                return;

            __state = new PhysiqueUiSnapshot
            {
                Active = true,
                Comp = comp,
                UseMuscleGoal = (bool)fUseMuscleGoal.GetValue(comp),
                MuscleGoal = (float)fMuscleGoal.GetValue(comp),
                UseFatgoal = (bool)fUseFatgoal.GetValue(comp),
                FatGoal = (float)fFatGoal.GetValue(comp),
                MuscleMass = (float)fMuscleMass.GetValue(comp),
                BodyFat = (float)fBodyFat.GetValue(comp),
                PrevInDraw = inDrawRimbodyCard,
                PrevResetReq = resetBodyRequested
            };
            inDrawRimbodyCard = true;
            resetBodyRequested = false;
        }

        private static void FinDrawRimbodyCard(Pawn pawn, PhysiqueUiSnapshot __state)
        {
            if (!__state.Active)
                return;

            bool resetReq = resetBodyRequested;
            inDrawRimbodyCard = __state.PrevInDraw;
            resetBodyRequested = __state.PrevResetReq;

            var comp = __state.Comp;
            if (comp == null || pawn == null)
                return;

            bool umg = (bool)fUseMuscleGoal.GetValue(comp);
            float mg = (float)fMuscleGoal.GetValue(comp);
            bool ufg = (bool)fUseFatgoal.GetValue(comp);
            float fg = (float)fFatGoal.GetValue(comp);
            float mm = (float)fMuscleMass.GetValue(comp);
            float bf = (float)fBodyFat.GetValue(comp);

            // 1e-4f tolerance avoids 1-ULP IEEE-754 roundtrip noise from RimbodyIntegrationPatch's
            // scaleStatsTo20 slider transform (goal / 50f * 20f -> slider / 20f * 50f) spamming every frame.
            bool goalsChanged = umg != __state.UseMuscleGoal
                || Mathf.Abs(mg - __state.MuscleGoal) > 1e-4f
                || ufg != __state.UseFatgoal
                || Mathf.Abs(fg - __state.FatGoal) > 1e-4f;
            bool editChanged = resetReq
                || Mathf.Abs(mm - __state.MuscleMass) > 1e-4f
                || Mathf.Abs(bf - __state.BodyFat) > 1e-4f;

            if (goalsChanged || editChanged)
            {
                fUseMuscleGoal.SetValue(comp, __state.UseMuscleGoal);
                fMuscleGoal.SetValue(comp, __state.MuscleGoal);
                fUseFatgoal.SetValue(comp, __state.UseFatgoal);
                fFatGoal.SetValue(comp, __state.FatGoal);
                fMuscleMass.SetValue(comp, __state.MuscleMass);
                fBodyFat.SetValue(comp, __state.BodyFat);
                SyncEditPhysique(pawn, umg, mg, ufg, fg, editChanged, mm, bf, resetReq);
            }
            else
            {
                if (mg != __state.MuscleGoal) fMuscleGoal.SetValue(comp, __state.MuscleGoal);
                if (fg != __state.FatGoal) fFatGoal.SetValue(comp, __state.FatGoal);
                if (mm != __state.MuscleMass) fMuscleMass.SetValue(comp, __state.MuscleMass);
                if (bf != __state.BodyFat) fBodyFat.SetValue(comp, __state.BodyFat);
            }
        }

        private static bool PreResetBody()
        {
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand && inDrawRimbodyCard)
            {
                resetBodyRequested = true;
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncEditPhysique(Pawn pawn, bool useMuscleGoal, float muscleGoal, bool useFatgoal, float fatGoal, bool applyEdit, float muscleMass, float bodyFat, bool resetBody)
        {
            var comp = GetCompPhysique(pawn);
            if (comp == null || pawn.Destroyed)
                return;
            fUseMuscleGoal.SetValue(comp, useMuscleGoal);
            fMuscleGoal.SetValue(comp, muscleGoal);
            fUseFatgoal.SetValue(comp, useFatgoal);
            fFatGoal.SetValue(comp, fatGoal);
            if (applyEdit)
            {
                fMuscleMass.SetValue(comp, muscleMass);
                fBodyFat.SetValue(comp, bodyFat);
                if (resetBody)
                    mResetBody?.Invoke(comp, null);
            }
        }

        private static void PreGetCompPhysiqueCached(Pawn pawn)
        {
            if (pawn == null || fCompPhysiqueCache?.GetValue(null) is not IDictionary cache)
                return;
            int id = pawn.thingIDNumber;
            if (cache.Contains(id) && cache[id] is ThingComp cached && !ReferenceEquals(cached.parent, pawn))
                cache.Remove(id);
        }

        private static void ResetPhysiqueCache()
        {
            Track2SMF.ClearFieldCollection(fCompPhysiqueCache);
        }

        private static void PrePhysiqueValueSetup(ThingComp __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.PostLoadInit || __instance?.parent == null)
                return;
            int seed = Gen.HashCombineInt(__instance.parent.thingIDNumber, Find.World?.ConstantRandSeed ?? 0);
            Rand.PushState(seed);
            __state = true;
        }

        private static void FinPhysiqueValueSetup(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static bool PreShouldTrack(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (pawn == null)
            {
                __result = false;
                return false;
            }

            bool isTrackedFaction = (Track2SMF.IsRealPlayerFaction(pawn.Faction) && pawn.RaceProps != null && pawn.RaceProps.Humanlike && !pawn.IsSubhuman)
                || (pawn.IsPrisoner && Track2SMF.IsRealPlayerFaction(pawn.HostFaction));
            __result = isTrackedFaction && (pawn.SpawnedOrAnyParentSpawned || pawn.IsCaravanMember() || PawnUtility.IsTravelingInTransportPodWorldObject(pawn));
            return false;
        }

        // ---- Host-Synced RimbodySettings Helpers ----

        internal static RimbodySettingsSnapshot CaptureLiveSettings()
        {
            var s = new RimbodySettingsSnapshot();
            if (!SettingsSyncActive) return s;
            if (fCalcEveryTick != null) s.calcEveryTick = (int)fCalcEveryTick.GetValue(null);
            if (fNonSenescentPoint != null) s.nonSenescentpoint = (int)fNonSenescentPoint.GetValue(null);
            if (fFatThresholdFat != null) s.fatThresholdFat = (float)fFatThresholdFat.GetValue(null);
            if (fFatThresholdThin != null) s.fatThresholdThin = (float)fFatThresholdThin.GetValue(null);
            if (fMuscleThresholdHulk != null) s.muscleThresholdHulk = (float)fMuscleThresholdHulk.GetValue(null);
            if (fMuscleThresholdThin != null) s.muscleThresholdThin = (float)fMuscleThresholdThin.GetValue(null);
            if (fGracePeriod != null) s.gracePeriod = (float)fGracePeriod.GetValue(null);
            if (fRateFactor != null) s.rateFactor = (float)fRateFactor.GetValue(null);
            if (fWorkOutGainEfficiency != null) s.workOutGainEfficiency = (float)fWorkOutGainEfficiency.GetValue(null);
            if (fCarryRateMultiplier != null) s.carryRateMultiplier = (float)fCarryRateMultiplier.GetValue(null);
            if (fGenderDifference != null) s.genderDifference = (bool)fGenderDifference.GetValue(null);
            if (fUseFatigue != null) s.useFatigue = (bool)fUseFatigue.GetValue(null);
            if (fUseExhaustion != null) s.useExhaustion = (bool)fUseExhaustion.GetValue(null);
            if (fWorkoutDuringRecTime != null) s.workoutDuringRecTime = (bool)fWorkoutDuringRecTime.GetValue(null);
            if (fUseRecToSelect != null) s.useRecToSelect = (bool)fUseRecToSelect.GetValue(null);
            return s;
        }

        internal static void ApplySettingsSnapshot(RimbodySettingsSnapshot snap, bool isSessionApply)
        {
            if (snap == null || !SettingsSyncActive) return;
            if (isSessionApply && localSettingsBackup == null)
                localSettingsBackup = CaptureLiveSettings();

            fCalcEveryTick?.SetValue(null, Math.Max(1, snap.calcEveryTick));
            fNonSenescentPoint?.SetValue(null, snap.nonSenescentpoint);
            fFatThresholdFat?.SetValue(null, snap.fatThresholdFat);
            fFatThresholdThin?.SetValue(null, snap.fatThresholdThin);
            fMuscleThresholdHulk?.SetValue(null, snap.muscleThresholdHulk);
            fMuscleThresholdThin?.SetValue(null, snap.muscleThresholdThin);
            fGracePeriod?.SetValue(null, snap.gracePeriod);
            fRateFactor?.SetValue(null, snap.rateFactor);
            fWorkOutGainEfficiency?.SetValue(null, snap.workOutGainEfficiency);
            fCarryRateMultiplier?.SetValue(null, snap.carryRateMultiplier);
            fGenderDifference?.SetValue(null, snap.genderDifference);
            fUseFatigue?.SetValue(null, snap.useFatigue);
            fUseExhaustion?.SetValue(null, snap.useExhaustion);
            fWorkoutDuringRecTime?.SetValue(null, snap.workoutDuringRecTime);
            fUseRecToSelect?.SetValue(null, snap.useRecToSelect);
            if (isSessionApply) sessionSettingsApplied = true;
        }

        private static bool SettingsEqual(RimbodySettingsSnapshot a, RimbodySettingsSnapshot b)
        {
            if (a == null || b == null) return false;
            return a.calcEveryTick == b.calcEveryTick
                && a.nonSenescentpoint == b.nonSenescentpoint
                && a.fatThresholdFat == b.fatThresholdFat
                && a.fatThresholdThin == b.fatThresholdThin
                && a.muscleThresholdHulk == b.muscleThresholdHulk
                && a.muscleThresholdThin == b.muscleThresholdThin
                && a.gracePeriod == b.gracePeriod
                && a.rateFactor == b.rateFactor
                && a.workOutGainEfficiency == b.workOutGainEfficiency
                && a.carryRateMultiplier == b.carryRateMultiplier
                && a.genderDifference == b.genderDifference
                && a.useFatigue == b.useFatigue
                && a.useExhaustion == b.useExhaustion
                && a.workoutDuringRecTime == b.workoutDuringRecTime
                && a.useRecToSelect == b.useRecToSelect;
        }

        private static void RestoreLocalSettings()
        {
            GameComponent_RimbodySessionSettings.Instance = null;
            if (!sessionSettingsApplied || localSettingsBackup == null) return;
            var backup = localSettingsBackup;
            sessionSettingsApplied = false;
            localSettingsBackup = null;
            ApplySettingsSnapshot(backup, isSessionApply: false);
        }

        private static void PreDoSettingsWindow()
        {
            if (!MP.IsInMultiplayer || !sessionSettingsApplied || localSettingsBackup == null || inSettingsWindow) return;
            inSettingsWindow = true;
            ApplySettingsSnapshot(localSettingsBackup, isSessionApply: false);
        }

        private static Exception FinalizerDoSettingsWindow(Exception __exception)
        {
            if (inSettingsWindow)
            {
                inSettingsWindow = false;
                localSettingsBackup = CaptureLiveSettings();
                var comp = GameComponent_RimbodySessionSettings.Instance;
                if (MP.IsInMultiplayer && comp != null && comp.settingsCaptured)
                    ApplySettingsSnapshot(comp.ToSnapshot(), isSessionApply: true);
            }
            return __exception;
        }

        private static void PreWriteSettings(Mod __instance, out bool __state)
        {
            __state = false;
            if (!SettingsSyncActive || !MP.IsInMultiplayer || !sessionSettingsApplied || localSettingsBackup == null
                || __instance == null || __instance.GetType() != rimbodyModT)
                return;
            // Restore local backup before RimbodySettings.ExposeData serializes static fields to disk,
            // so closing the settings window preserves each PC's own local config on disk.
            ApplySettingsSnapshot(localSettingsBackup, isSessionApply: false);
            __state = true;
        }

        private static void PostWriteSettings(Mod __instance)
        {
            if (!SettingsSyncActive || Current.Game == null || __instance == null || __instance.GetType() != rimbodyModT) return;
            var comp = GameComponent_RimbodySessionSettings.Instance;
            if (comp == null) return;

            var localSnap = (MP.IsInMultiplayer && localSettingsBackup != null) ? localSettingsBackup : CaptureLiveSettings();
            if (!MP.IsInMultiplayer)
            {
                comp.StoreSettings(localSnap);
                return;
            }
            if (!MP.InInterface || !MP.IsHosting) return;
            if (comp.settingsCaptured && SettingsEqual(localSnap, comp.ToSnapshot())) return;

            SyncRimbodySettings(
                new[] { localSnap.calcEveryTick, localSnap.nonSenescentpoint },
                new[]
                {
                    localSnap.fatThresholdFat, localSnap.fatThresholdThin,
                    localSnap.muscleThresholdHulk, localSnap.muscleThresholdThin,
                    localSnap.gracePeriod, localSnap.rateFactor,
                    localSnap.workOutGainEfficiency, localSnap.carryRateMultiplier
                },
                new[]
                {
                    localSnap.genderDifference, localSnap.useFatigue,
                    localSnap.useExhaustion, localSnap.workoutDuringRecTime,
                    localSnap.useRecToSelect
                });
        }

        private static Exception FinalizerWriteSettings(bool __state, Exception __exception)
        {
            if (__state && MP.IsInMultiplayer)
            {
                var comp = GameComponent_RimbodySessionSettings.Instance;
                if (comp != null && comp.settingsCaptured)
                    ApplySettingsSnapshot(comp.ToSnapshot(), isSessionApply: true);
            }
            return __exception;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncRimbodySettings(int[] ints, float[] floats, bool[] bools)
        {
            var comp = GameComponent_RimbodySessionSettings.Instance;
            if (!SettingsSyncActive || comp == null || ints == null || ints.Length < 2 || floats == null || floats.Length < 8 || bools == null || bools.Length < 5)
                return;
            var snap = new RimbodySettingsSnapshot
            {
                calcEveryTick = Math.Max(1, ints[0]),
                nonSenescentpoint = ints[1],
                fatThresholdFat = floats[0],
                fatThresholdThin = floats[1],
                muscleThresholdHulk = floats[2],
                muscleThresholdThin = floats[3],
                gracePeriod = floats[4],
                rateFactor = floats[5],
                workOutGainEfficiency = floats[6],
                carryRateMultiplier = floats[7],
                genderDifference = bools[0],
                useFatigue = bools[1],
                useExhaustion = bools[2],
                workoutDuringRecTime = bools[3],
                useRecToSelect = bools[4]
            };
            comp.ApplySyncedSettings(snap);
        }
    }

    public class GameComponent_RimbodySessionSettings : GameComponent
    {
        public static GameComponent_RimbodySessionSettings Instance;

        public bool settingsCaptured;
        private int calcEveryTick = 75;
        private int nonSenescentpoint = 25;
        private float fatThresholdFat = 35f;
        private float fatThresholdThin = 15f;
        private float muscleThresholdHulk = 35f;
        private float muscleThresholdThin = 15f;
        private float gracePeriod = 1f;
        private float rateFactor = 1f;
        private float workOutGainEfficiency = 1f;
        private float carryRateMultiplier = 1f;
        private bool genderDifference = true;
        private bool useFatigue = true;
        private bool useExhaustion;
        private bool workoutDuringRecTime = true;
        private bool useRecToSelect;

        public GameComponent_RimbodySessionSettings(Game game)
        {
            Instance = this;
        }

        internal void StoreSettings(FieldV2RimbodyFixes.RimbodySettingsSnapshot s)
        {
            settingsCaptured = true;
            calcEveryTick = Math.Max(1, s.calcEveryTick);
            nonSenescentpoint = s.nonSenescentpoint;
            fatThresholdFat = s.fatThresholdFat;
            fatThresholdThin = s.fatThresholdThin;
            muscleThresholdHulk = s.muscleThresholdHulk;
            muscleThresholdThin = s.muscleThresholdThin;
            gracePeriod = s.gracePeriod;
            rateFactor = s.rateFactor;
            workOutGainEfficiency = s.workOutGainEfficiency;
            carryRateMultiplier = s.carryRateMultiplier;
            genderDifference = s.genderDifference;
            useFatigue = s.useFatigue;
            useExhaustion = s.useExhaustion;
            workoutDuringRecTime = s.workoutDuringRecTime;
            useRecToSelect = s.useRecToSelect;
        }

        internal FieldV2RimbodyFixes.RimbodySettingsSnapshot ToSnapshot() => new FieldV2RimbodyFixes.RimbodySettingsSnapshot
        {
            calcEveryTick = calcEveryTick,
            nonSenescentpoint = nonSenescentpoint,
            fatThresholdFat = fatThresholdFat,
            fatThresholdThin = fatThresholdThin,
            muscleThresholdHulk = muscleThresholdHulk,
            muscleThresholdThin = muscleThresholdThin,
            gracePeriod = gracePeriod,
            rateFactor = rateFactor,
            workOutGainEfficiency = workOutGainEfficiency,
            carryRateMultiplier = carryRateMultiplier,
            genderDifference = genderDifference,
            useFatigue = useFatigue,
            useExhaustion = useExhaustion,
            workoutDuringRecTime = workoutDuringRecTime,
            useRecToSelect = useRecToSelect
        };

        internal void ApplySyncedSettings(FieldV2RimbodyFixes.RimbodySettingsSnapshot s)
        {
            StoreSettings(s);
            if (MP.IsInMultiplayer)
                FieldV2RimbodyFixes.ApplySettingsSnapshot(s, isSessionApply: true);
        }

        internal void EnsureSettingsSynced()
        {
            if (!FieldV2RimbodyFixes.SettingsSyncActive) return;
            if (!MP.IsInMultiplayer)
            {
                StoreSettings(FieldV2RimbodyFixes.CaptureLiveSettings());
                return;
            }
            if (!settingsCaptured && MP.IsHosting)
                StoreSettings(FieldV2RimbodyFixes.CaptureLiveSettings());
            if (settingsCaptured)
                FieldV2RimbodyFixes.ApplySettingsSnapshot(ToSnapshot(), isSessionApply: true);
        }

        public override void StartedNewGame() { base.StartedNewGame(); Instance = this; EnsureSettingsSynced(); }
        public override void LoadedGame() { base.LoadedGame(); Instance = this; EnsureSettingsSynced(); }
        public override void FinalizeInit()
        {
            base.FinalizeInit();
            Instance = this;
            EnsureSettingsSynced();
            if (FieldV2RimbodyFixes.SettingsSyncActive && MP.IsInMultiplayer && settingsCaptured)
                Log.Message($"[MPCompat] Rimbody session settings: tick={calcEveryTick} rate={rateFactor:0.##} eff={workOutGainEfficiency:0.##} carry={carryRateMultiplier:0.##} fat={fatThresholdThin:0.#}-{fatThresholdFat:0.#} muscle={muscleThresholdThin:0.#}-{muscleThresholdHulk:0.#} grace={gracePeriod:0.##} fatigue={useFatigue} exhaust={useExhaustion} rec={workoutDuringRecTime}");
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!FieldV2RimbodyFixes.SettingsSyncActive) return;

            Scribe_Values.Look(ref settingsCaptured, "rbSettingsCaptured", false, true);
            Scribe_Values.Look(ref calcEveryTick, "rbCalcEveryTick", 75, true);
            Scribe_Values.Look(ref nonSenescentpoint, "rbNonSenescent", 25, true);
            Scribe_Values.Look(ref fatThresholdFat, "rbFatMax", 35f, true);
            Scribe_Values.Look(ref fatThresholdThin, "rbFatMin", 15f, true);
            Scribe_Values.Look(ref muscleThresholdHulk, "rbMuscleMax", 35f, true);
            Scribe_Values.Look(ref muscleThresholdThin, "rbMuscleMin", 15f, true);
            Scribe_Values.Look(ref gracePeriod, "rbGrace", 1f, true);
            Scribe_Values.Look(ref rateFactor, "rbRate", 1f, true);
            Scribe_Values.Look(ref workOutGainEfficiency, "rbGainEff", 1f, true);
            Scribe_Values.Look(ref carryRateMultiplier, "rbCarryMult", 1f, true);
            Scribe_Values.Look(ref genderDifference, "rbGenderDiff", true, true);
            Scribe_Values.Look(ref useFatigue, "rbUseFatigue", true, true);
            Scribe_Values.Look(ref useExhaustion, "rbUseExhaustion", false, true);
            Scribe_Values.Look(ref workoutDuringRecTime, "rbWorkoutRec", true, true);
            Scribe_Values.Look(ref useRecToSelect, "rbUseRecToSelect", false, true);

            if (Scribe.mode == LoadSaveMode.LoadingVars && settingsCaptured && MP.IsInMultiplayer)
                FieldV2RimbodyFixes.ApplySettingsSnapshot(ToSnapshot(), isSessionApply: true);
        }
    }

    // ---- 6. brrainz.achtung (Shift-queue SyncContext.QueueOrder_Down on Achtung synced orders) ----
    [MpCompatFor("brrainz.achtung")]
    internal class FieldV2AchtungQueueOrderCompat
    {
        public FieldV2AchtungQueueOrderCompat(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.ExecuteWhenFinished(ApplyQueueOrderFlags));
        }

        private static void ApplyQueueOrderFlags()
        {
            try
            {
                int n = 0;
                var targets = new MethodBase[]
                {
                    AccessTools.DeclaredMethod("AchtungMod.MultiplayerSupport:OrderTo"),
                    AccessTools.DeclaredMethod("AchtungMod.MultiplayerSupport:StartThoroughWork"),
                    AccessTools.DeclaredMethod("AchtungMod.MultiplayerSupport:ForceWork"),
                    AccessTools.DeclaredMethod("AchtungMod.MultiplayerSupport:EnterPortal"),
                    AccessTools.DeclaredMethod(typeof(Achtung), "SyncedForceAction"),
                };
                for (int i = 0; i < targets.Length; i++)
                {
                    if (FieldV2CombatExtendedFixes.AddQueueOrderDownFlag(targets[i]))
                        n++;
                }
                if (n > 0)
                    Log.Message($"[MPCompat - Achtung] applied SyncContext.QueueOrder_Down to {n} Achtung SyncMethods.");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - Achtung] ApplyQueueOrderFlags warning: " + ex.Message);
            }
        }
    }
}
