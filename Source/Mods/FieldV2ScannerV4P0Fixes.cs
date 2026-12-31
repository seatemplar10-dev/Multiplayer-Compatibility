using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Scanner 3 v4 (DeepGraphV4) Verified P0 & P1 Fixes (Wave 5)
    //
    // Brand-new co-op bugs surfaced by DeepGraphV4 outside Vlad Lists 1 & 2:
    //   1. oels.vehiclemapframework          - Drafted cross-map PawnGotoAction sync (P0-1)
    //   2. shunthewitch.cvnmechanoidwarfarecore - Designator_LandVehicle SyncWorker (P0-6)
    //   3. grimworld.framework               - GrimworldItemLimit.PostGetBillShouldDo UI read-only guard (P0-7)
    //   4. ray1203.simplecamerasetting       - CameraDriverOnGUIPatch.zoomMessage negative ID guard (P1-4)
    //   5. oels.nanamewalls                  - Designator_ConvertToNaname.CanDesignateThing replay guard (P1-6)
    //   6. seneal.mod.qoldev                 - QOLDev.Designator_SpawnItem SyncWorker (P1-7)
    // =========================================================================

    [MpCompatFor("oels.vehiclemapframework")]
    internal class V4Fix_VehicleMapFrameworkDraftedGoto
    {
        private const string Tag = "[MPCompat - V4 VMF DraftedGoto] ";
        private static MethodInfo mTryGetTargetMap, mSetTargetMap, mRemoveTargetInfo, mDraftedPrefix;

        public V4Fix_VehicleMapFrameworkDraftedGoto(ModContentPack mod)
        {
            try
            {
                var utilT = AccessTools.TypeByName("VehicleMapFramework.TargetMapUtility");
                var patchT = AccessTools.TypeByName("VehicleMapFramework.VMF_HarmonyPatches.Patch_FloatMenuOptionProvider_DraftedMove_PawnGotoAction");
                if (utilT == null || patchT == null) return;

                mTryGetTargetMap = AccessTools.Method(utilT, "TryGetTargetMap", new[] { typeof(Thing), typeof(Map).MakeByRefType() });
                mSetTargetMap = AccessTools.Method(utilT, "set_TargetMap", new[] { typeof(Thing), typeof(Map) });
                mRemoveTargetInfo = AccessTools.Method(utilT, "RemoveTargetInfo", new[] { typeof(Thing) });
                mDraftedPrefix = AccessTools.DeclaredMethod(patchT, "Prefix", new[] { typeof(IntVec3), typeof(Pawn), typeof(IntVec3) });

                if (mTryGetTargetMap != null && mSetTargetMap != null && mDraftedPrefix != null)
                {
                    MP.RegisterSyncMethod(typeof(V4Fix_VehicleMapFrameworkDraftedGoto), nameof(SyncVmfDraftedGoto))
                        .SetContext(SyncContext.QueueOrder_Down)
                        .CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(mDraftedPrefix,
                        prefix: new HarmonyMethod(typeof(V4Fix_VehicleMapFrameworkDraftedGoto), nameof(PreDraftedGotoPrefix)) { priority = Priority.First });
                    Log.Message($"{Tag}Patched Patch_FloatMenuOptionProvider_DraftedMove_PawnGotoAction.Prefix (V4 P0-1).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreDraftedGotoPrefix(IntVec3 clickCell, Pawn pawn, IntVec3 gotoLoc, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (pawn == null || !pawn.Spawned || pawn.Destroyed) return true;
            var args = new object[] { (Thing)pawn, null };
            if (!(bool)mTryGetTargetMap.Invoke(null, args)) return true;
            var targetMap = args[1] as Map;
            if (targetMap == null || pawn.Map == targetMap) return true;

            SyncVmfDraftedGoto(clickCell, pawn, targetMap, gotoLoc);
            __result = false;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVmfDraftedGoto(IntVec3 clickCell, Pawn pawn, Map targetMap, IntVec3 gotoLoc)
        {
            if (pawn == null || !pawn.Spawned || pawn.Destroyed || targetMap == null) return;
            mSetTargetMap.Invoke(null, new object[] { (Thing)pawn, targetMap });
            try
            {
                mDraftedPrefix.Invoke(null, new object[] { clickCell, pawn, gotoLoc });
            }
            finally
            {
                mRemoveTargetInfo?.Invoke(null, new object[] { (Thing)pawn });
            }
        }
    }

    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    internal class V4Fix_FlightCombatDesignatorLand
    {
        private const string Tag = "[MPCompat - V4 FlightCombat] ";
        private static Type tDesigLandVehicle;
        private static FieldInfo fComp, fRot;

        public V4Fix_FlightCombatDesignatorLand(ModContentPack mod)
        {
            try
            {
                tDesigLandVehicle = AccessTools.TypeByName("taranchuk_flightcombat.Designator_LandVehicle");
                if (tDesigLandVehicle == null) return;
                fComp = AccessTools.Field(tDesigLandVehicle, "comp");
                fRot = AccessTools.Field(tDesigLandVehicle, "placingRot");
                if (fComp != null && fRot != null)
                {
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorLandVehicle, tDesigLandVehicle, shouldConstruct: false);
                    Log.Message($"{Tag}Registered SyncWorker for taranchuk_flightcombat.Designator_LandVehicle (V4 P0-6).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void SyncDesignatorLandVehicle(SyncWorker sync, ref Designator desig)
        {
            if (sync.isWriting)
            {
                sync.Write(fComp.GetValue(desig) as ThingComp);
                sync.Write((Rot4)fRot.GetValue(desig));
            }
            else
            {
                var comp = sync.Read<ThingComp>();
                var rot = sync.Read<Rot4>();
                if (comp != null && comp.parent != null && !comp.parent.Destroyed && tDesigLandVehicle != null)
                {
                    var d = (Designator)Activator.CreateInstance(tDesigLandVehicle, comp);
                    fRot.SetValue(d, rot);
                    desig = d;
                }
            }
        }
    }

    [MpCompatFor("grimworld.framework")]
    internal class V4Fix_GrimworldItemLimitBillUiGuard
    {
        private const string Tag = "[MPCompat - V4 GrimworldItemLimit] ";
        private static MethodInfo mAtLimit;

        public V4Fix_GrimworldItemLimitBillUiGuard(ModContentPack mod)
        {
            try
            {
                var patchT = AccessTools.TypeByName("GrimworldItemLimit.ApplyHarmonyPatches");
                var extT = AccessTools.TypeByName("GrimworldItemLimit.ItemCraftingLimitExtensions");
                if (patchT == null || extT == null) return;

                var mPost = AccessTools.DeclaredMethod(patchT, "PostGetBillShouldDo");
                mAtLimit = AccessTools.Method(extT, "DoesRecipeHaveAnyProductThatIsAtLimit", new[] { typeof(RecipeDef) });
                if (mPost != null && mAtLimit != null)
                {
                    MpCompat.harmony.Patch(mPost,
                        prefix: new HarmonyMethod(typeof(V4Fix_GrimworldItemLimitBillUiGuard), nameof(PrePostGetBillShouldDo)) { priority = Priority.First });
                    Log.Message($"{Tag}Guarded PostGetBillShouldDo against UI float-menu suspended/Message mutation (V4 P0-7).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PrePostGetBillShouldDo(ref bool __result, Bill_Production __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (__result && __instance?.recipe != null && (bool)mAtLimit.Invoke(null, new object[] { __instance.recipe }))
                __result = false;
            return false; // Never mutate __instance.suspended or emit new Message() during UI float-menu checks!
        }
    }

    [MpCompatFor("ray1203.simplecamerasetting")]
    internal class V4Fix_SimpleCameraZoomMessageId
    {
        private const string Tag = "[MPCompat - V4 SimpleCamera] ";

        public V4Fix_SimpleCameraZoomMessageId(ModContentPack mod) => LongEventHandler.ExecuteWhenFinished(() =>
        {
            try
            {
                var patchT = AccessTools.TypeByName("SimpleCameraSetting.CameraDriverOnGUIPatch");
                var fMsg = patchT == null ? null : AccessTools.DeclaredField(patchT, "zoomMessage");
                var fMsgId = AccessTools.Field(typeof(Message), "ID");
                if (fMsg == null || fMsgId == null) return;

                var msg = fMsg.GetValue(null) as Message;
                if (msg != null)
                {
                    fMsgId.SetValue(msg, -1);
                    Log.Message($"{Tag}Pinned CameraDriverOnGUIPatch.zoomMessage.ID = -1 to prevent Entry Rand.Int archive desync (V4 P1-4).");
                }
            }
            catch (Exception ex) { Log.Warning($"{Tag}Init failed: {ex.Message}"); }
        });
    }

    [MpCompatFor("oels.nanamewalls")]
    internal class V4Fix_NanameWallsDesignatorReplay
    {
        private const string Tag = "[MPCompat - V4 NanameWalls] ";
        private static PropertyInfo pNanameMod;
        private static FieldInfo fNanameWallsDict;

        public V4Fix_NanameWallsDesignatorReplay(ModContentPack mod)
        {
            try
            {
                var modT = AccessTools.TypeByName("NanameWalls.NanameWalls");
                var desigT = AccessTools.TypeByName("NanameWalls.Designator_ConvertToNaname");
                if (modT == null || desigT == null) return;

                pNanameMod = AccessTools.Property(modT, "Mod");
                fNanameWallsDict = AccessTools.Field(modT, "nanameWalls");
                var mCanDesig = AccessTools.DeclaredMethod(desigT, "CanDesignateThing", new[] { typeof(Thing) });
                if (pNanameMod != null && fNanameWallsDict != null && mCanDesig != null)
                {
                    MpCompat.harmony.Patch(mCanDesig,
                        prefix: new HarmonyMethod(typeof(V4Fix_NanameWallsDesignatorReplay), nameof(PreCanDesignateThing)) { priority = Priority.First });
                    Log.Message($"{Tag}Guarded Designator_ConvertToNaname.CanDesignateThing against client meshSettings divergence on replay (V4 P1-6).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreCanDesignateThing(Designator __instance, Thing t, ref AcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand) return true;
            if (t == null || __instance?.Map == null)
            {
                __result = false;
                return false;
            }
            var modInst = pNanameMod.GetValue(null);
            var dict = modInst == null ? null : fNanameWallsDict.GetValue(modInst) as IDictionary;
            __result = __instance.Map.designationManager.DesignationOn(t) == null && dict != null && dict.Contains(t.def);
            return false;
        }
    }

    [MpCompatFor("seneal.mod.qoldev")]
    internal class V4Fix_QolDevDesignatorSpawnItem
    {
        private const string Tag = "[MPCompat - V4 QOLDev] ";
        private static Type tDesigSpawn;
        private static FieldInfo fDef, fCount, fStuff, fStuffRand, fQual, fQualRand, fColor, fColorRand;

        public V4Fix_QolDevDesignatorSpawnItem(ModContentPack mod)
        {
            try
            {
                tDesigSpawn = AccessTools.TypeByName("QOLDev.Designator_SpawnItem");
                if (tDesigSpawn == null) return;

                fDef = AccessTools.Field(tDesigSpawn, "def");
                fCount = AccessTools.Field(tDesigSpawn, "count");
                fStuff = AccessTools.Field(tDesigSpawn, "stuff");
                fStuffRand = AccessTools.Field(tDesigSpawn, "stuffIsRandom");
                fQual = AccessTools.Field(tDesigSpawn, "quality");
                fQualRand = AccessTools.Field(tDesigSpawn, "qualityIsRandom");
                fColor = AccessTools.Field(tDesigSpawn, "color");
                fColorRand = AccessTools.Field(tDesigSpawn, "colorIsRandom");

                if (fDef != null && fCount != null && fStuff != null && fStuffRand != null &&
                    fQual != null && fQualRand != null && fColor != null && fColorRand != null)
                {
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorSpawnItem, tDesigSpawn, shouldConstruct: false);
                    Log.Message($"{Tag}Registered SyncWorker for QOLDev.Designator_SpawnItem (V4 P1-7).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void SyncDesignatorSpawnItem(SyncWorker sync, ref Designator desig)
        {
            if (sync.isWriting)
            {
                sync.Write(fDef.GetValue(desig) as ThingDef);
                sync.Write((int)fCount.GetValue(desig));
                sync.Write(fStuff.GetValue(desig) as ThingDef);
                sync.Write((bool)fStuffRand.GetValue(desig));
                var q = (QualityCategory?)fQual.GetValue(desig);
                sync.Write(q.HasValue);
                if (q.HasValue) sync.Write(q.Value);
                sync.Write((bool)fQualRand.GetValue(desig));
                var col = (Color?)fColor.GetValue(desig);
                sync.Write(col.HasValue);
                if (col.HasValue) sync.Write(col.Value);
                sync.Write((bool)fColorRand.GetValue(desig));
            }
            else
            {
                var def = sync.Read<ThingDef>();
                int count = sync.Read<int>();
                var stuff = sync.Read<ThingDef>();
                bool stuffRand = sync.Read<bool>();
                QualityCategory? qual = sync.Read<bool>() ? (QualityCategory?)sync.Read<QualityCategory>() : null;
                bool qualRand = sync.Read<bool>();
                Color? col = sync.Read<bool>() ? (Color?)sync.Read<Color>() : null;
                bool colRand = sync.Read<bool>();
                if (def != null && tDesigSpawn != null)
                    desig = (Designator)Activator.CreateInstance(tDesigSpawn, def, count, stuff, stuffRand, qual, qualRand, col, colRand);
            }
        }
    }
}
