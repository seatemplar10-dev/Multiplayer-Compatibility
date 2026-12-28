using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Field v2 Gameplay-Blocker & Desync Fixes (15 verified P0/P1/HIGH mods)
    //
    //  1. simeyo.pathavoid              — layer CRUD/rename/color/assignment + painting layer sync
    //  2. sirkostya.flooroffsetarea     — Area_FloorOffset create/offset/tiling/label/delete + SelectedArea sync
    //  3. merthsoft.designatorshapes    — block HistoryManager Undo/Redo/AddEntry/StartBuilding in MP
    //  4. eeg.moxasf                    — LagerTyp.Waehlen sync + Kopie UI guard + LagerTypDaten save-prune skip
    //  5. tsa.trapgridplacement         — TrapGridLayout.Mode sync + per-drag map-ordered mode sync + load reset
    //  6. mrbeverage.shiftchange        — guard Patch_DraftClearsDressBlock.Postfix on unsynced UI clicks
    //  7. ferny.stylemerging            — guard Designator_Build_DesignateSingleCell_Patch.Postfix outside sync
    //  8. igora.stockpilegroups         — skip MapComponent_StockpileGroups.PropagateFrom in MP UI
    //  9. ferny.floorpipettetool        — keep Designator_FloorEyedropper local to issuing player on replay
    // 10. memegoddess.giddyup           — guard Pawn_DrawTracker_DrawPos.DrawOffset against UI Dismount/insert
    // 11. hlx.ultratechalteredcarbon    — wrap AC_Utils.LoadPresets in local IDs + reassign nested sleeve IDs
    // 12. woolstrand.realruins          — gate DuplicateLoadIds Hediff_ExposeData + clear RestorePawnHealth loadIDs
    // 13. mlie.flickablestorage         — skip GlobalStorageTracker.cull on MP save + null-guard destination?.Map
    // 14. kaitorisenkou.modularweapons2 — sync CompModularWeapon.UnpackExposer (ExposeParameter 0) + UI refresh
    // 15. chaotic.rvinterior            — assign synced job IDs to JobMapContext.continuation in TryTakeOrderedJob
    // =========================================================================

    // ---- 1. simeyo.pathavoid (Path Avoid 1.6/1.7, 3779284077) ----
    [MpCompatFor("simeyo.pathavoid")]
    internal class FieldV2PathAvoid
    {
        private const string Tag = "[MPCompat - PathAvoid 1.7] ";

        private sealed class BoxedInt
        {
            public int Value;
        }

        private struct RenameState
        {
            public bool Active;
            public object Layer;
            public string OldLabel;
        }

        private static readonly ConditionalWeakTable<Designator, BoxedInt> syncedLayerByDesignator = new();

        private static FieldInfo fDesigDef;
        private static FieldInfo fDefTier;
        private static FieldInfo fLayerId;
        private static FieldInfo fLayerLabel;
        private static FieldInfo fLayerMap;
        private static FieldInfo fRenameDlgLayer;

        private static MethodInfo mCompGetDefaultLayer;
        private static MethodInfo mCompGetPaintingLayer;
        private static MethodInfo mCompGetLayer;
        private static MethodInfo mCompAddLayer;
        private static MethodInfo mCompDuplicateLayer;
        private static MethodInfo mCompRemoveLayer;
        private static MethodInfo mCompSetTier;
        private static MethodInfo mLayerGetTier;
        private static MethodInfo mLayerSetColor;
        private static MethodInfo mUtilGetOrCreate;
        private static MethodInfo mUtilSetAssignedLayerId;

        private static int lastAssignPawnId = int.MinValue;
        private static int lastAssignMapId = int.MinValue;
        private static int lastAssignLayerId = int.MinValue;
        private static int lastAssignFrame = -1000;

        public FieldV2PathAvoid(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2PathAvoid);
                int patched = 0;

                var tDesig = AccessTools.TypeByName("PathAvoid.Designator_PathAvoid");
                var tDef = AccessTools.TypeByName("PathAvoid.PathAvoidDef");
                var tLayer = AccessTools.TypeByName("PathAvoid.PathAvoidLayer");
                var tComp = AccessTools.TypeByName("PathAvoid.PathAvoidMapComponent");
                var tUtil = AccessTools.TypeByName("PathAvoid.PathAvoidUtility");
                var tRenameDlg = AccessTools.TypeByName("PathAvoid.Dialog_RenamePathAvoidLayer");

                if (tDesig == null || tDef == null || tLayer == null || tComp == null || tUtil == null)
                {
                    Log.Warning(Tag + "core PathAvoid types not found; skipped.");
                    return;
                }

                fDesigDef = AccessTools.Field(tDesig, "def");
                fDefTier = AccessTools.Field(tDef, "tier");
                fLayerId = AccessTools.Field(tLayer, "id");
                fLayerLabel = AccessTools.Field(tLayer, "label");
                fLayerMap = AccessTools.Field(tLayer, "map");
                fRenameDlgLayer = tRenameDlg == null ? null : AccessTools.DeclaredField(tRenameDlg, "pathAvoidLayer");

                mCompGetDefaultLayer = AccessTools.DeclaredPropertyGetter(tComp, "DefaultLayer");
                mCompGetPaintingLayer = AccessTools.DeclaredPropertyGetter(tComp, "PaintingLayer");
                mCompGetLayer = AccessTools.DeclaredMethod(tComp, "GetLayer", new[] { typeof(int) });
                mCompAddLayer = AccessTools.DeclaredMethod(tComp, "AddLayer", new[] { typeof(string) });
                mCompDuplicateLayer = AccessTools.DeclaredMethod(tComp, "DuplicateLayer", new[] { tLayer });
                mCompRemoveLayer = AccessTools.DeclaredMethod(tComp, "RemoveLayer", new[] { tLayer });
                mCompSetTier = AccessTools.DeclaredMethod(tComp, "SetTier", new[] { tLayer, typeof(IntVec3), typeof(byte) });
                mLayerGetTier = AccessTools.DeclaredMethod(tLayer, "GetTier", new[] { typeof(IntVec3) });
                mLayerSetColor = AccessTools.DeclaredMethod(tLayer, "SetColor", new[] { typeof(Color) });
                mUtilGetOrCreate = AccessTools.DeclaredMethod(tUtil, "GetOrCreate", new[] { typeof(Map) });
                mUtilSetAssignedLayerId = AccessTools.DeclaredMethod(tUtil, "SetAssignedLayerId", new[] { typeof(Pawn), typeof(Map), typeof(int) });

                MP.RegisterSyncMethod(me, nameof(SyncAddLayer));
                MP.RegisterSyncMethod(me, nameof(SyncDuplicateLayer));
                MP.RegisterSyncMethod(me, nameof(SyncRemoveLayer));
                MP.RegisterSyncMethod(me, nameof(SyncRenameLayer));
                MP.RegisterSyncMethod(me, nameof(SyncSetLayerColor));
                MP.RegisterSyncMethod(me, nameof(SyncSetAssignedLayerId)).CancelIfAnyArgNull();

                // 1) Designator_PathAvoid SyncWorker carrying issuer's PaintingLayer.id
                if (fDesigDef != null && fDefTier != null && fLayerId != null
                    && mCompGetDefaultLayer != null && mCompGetPaintingLayer != null
                    && mCompGetLayer != null && mCompSetTier != null && mLayerGetTier != null && mUtilGetOrCreate != null)
                {
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorPathAvoid, tDesig, isImplicit: true, shouldConstruct: true);
                    patched++;

                    var mCanDesig = AccessTools.DeclaredMethod(tDesig, "CanDesignateCell", new[] { typeof(IntVec3) });
                    if (Track2SMF.Patch(mCanDesig, me, prefix: nameof(PreCanDesignateCell), label: "PathAvoid Designator_PathAvoid.CanDesignateCell"))
                        patched++;

                    var mDesigSingle = AccessTools.DeclaredMethod(tDesig, "DesignateSingleCell", new[] { typeof(IntVec3) });
                    if (Track2SMF.Patch(mDesigSingle, me, prefix: nameof(PreDesignateSingleCell), label: "PathAvoid Designator_PathAvoid.DesignateSingleCell"))
                        patched++;
                }

                // 2) Layer CRUD on PathAvoidMapComponent
                if (Track2SMF.Patch(mCompAddLayer, me, prefix: nameof(PreAddLayer), prefixPriority: Priority.First, label: "PathAvoid PathAvoidMapComponent.AddLayer"))
                    patched++;
                if (fLayerId != null && Track2SMF.Patch(mCompDuplicateLayer, me, prefix: nameof(PreDuplicateLayer), prefixPriority: Priority.First, label: "PathAvoid PathAvoidMapComponent.DuplicateLayer"))
                    patched++;
                if (fLayerId != null && Track2SMF.Patch(mCompRemoveLayer, me, prefix: nameof(PreRemoveLayer), prefixPriority: Priority.First, label: "PathAvoid PathAvoidMapComponent.RemoveLayer"))
                    patched++;

                // 3) Rename via Dialog_RenamePathAvoidLayer.DoWindowContents
                var mRenameDraw = tRenameDlg == null ? null : AccessTools.DeclaredMethod(tRenameDlg, "DoWindowContents", new[] { typeof(Rect) });
                if (mRenameDraw != null && fRenameDlgLayer != null && fLayerId != null && fLayerLabel != null && fLayerMap != null)
                {
                    if (Track2SMF.Patch(mRenameDraw, me, prefix: nameof(PreRenameDoWindowContents), postfix: nameof(PostRenameDoWindowContents),
                        label: "PathAvoid Dialog_RenamePathAvoidLayer.DoWindowContents"))
                        patched++;
                }

                // 4) Color change via PathAvoidLayer.SetColor
                if (fLayerId != null && fLayerMap != null && Track2SMF.Patch(mLayerSetColor, me, prefix: nameof(PreLayerSetColor), prefixPriority: Priority.First,
                    label: "PathAvoid PathAvoidLayer.SetColor"))
                    patched++;

                // 5) Per-pawn layer assignment via PathAvoidUtility.SetAssignedLayerId
                if (Track2SMF.Patch(mUtilSetAssignedLayerId, me, prefix: nameof(PreSetAssignedLayerId), prefixPriority: Priority.First,
                    label: "PathAvoid PathAvoidUtility.SetAssignedLayerId"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/9 targets (Designator SyncWorker + CanDesignate/DesignateSingleCell + layer CRUD/rename/color/assign).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void SyncDesignatorPathAvoid(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
            {
                int layerId = 0;
                var map = designator?.Map ?? Find.CurrentMap;
                if (map != null && mUtilGetOrCreate != null && mCompGetPaintingLayer != null && fLayerId != null)
                {
                    var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
                    var painting = comp == null ? null : mCompGetPaintingLayer.Invoke(comp, null);
                    if (painting != null)
                        layerId = (int)fLayerId.GetValue(painting);
                }
                sync.Write(layerId);
            }
            else
            {
                int layerId = sync.Read<int>();
                if (designator != null)
                    syncedLayerByDesignator.AddOrUpdate(designator, new BoxedInt { Value = layerId });
            }
        }

        private static bool PreCanDesignateCell(Designator __instance, IntVec3 loc, ref AcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || __instance == null)
                return true;
            if (!syncedLayerByDesignator.TryGetValue(__instance, out var box))
                return true;

            var map = __instance.Map;
            if (map == null || !loc.InBounds(map))
            {
                __result = false;
                return false;
            }

            var def = fDesigDef.GetValue(__instance);
            if (def != null && Convert.ToByte(fDefTier.GetValue(def)) == 1)
            {
                var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
                if (comp == null)
                {
                    __result = false;
                    return false;
                }
                var layer = mCompGetLayer.Invoke(comp, new object[] { box.Value }) ?? mCompGetDefaultLayer.Invoke(comp, null);
                __result = layer != null && (byte)mLayerGetTier.Invoke(layer, new object[] { loc }) != 1;
                return false;
            }

            __result = true;
            return false;
        }

        private static bool PreDesignateSingleCell(Designator __instance, IntVec3 c)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || __instance == null)
                return true;
            if (!syncedLayerByDesignator.TryGetValue(__instance, out var box))
                return true;

            var map = __instance.Map;
            var def = fDesigDef.GetValue(__instance);
            if (map != null && def != null)
            {
                var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
                if (comp != null)
                {
                    var layer = mCompGetLayer.Invoke(comp, new object[] { box.Value }) ?? mCompGetDefaultLayer.Invoke(comp, null);
                    if (layer != null)
                        mCompSetTier.Invoke(comp, new object[] { layer, c, Convert.ToByte(fDefTier.GetValue(def)) });
                }
            }
            return false;
        }

        private static bool PreAddLayer(MapComponent __instance, string label, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (__instance?.map != null)
                SyncAddLayer(__instance.map, label);
            __result = null;
            return false;
        }

        private static bool PreDuplicateLayer(MapComponent __instance, object source, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (__instance?.map != null && source != null)
                SyncDuplicateLayer(__instance.map, (int)fLayerId.GetValue(source));
            __result = null;
            return false;
        }

        private static bool PreRemoveLayer(MapComponent __instance, object layer, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (__instance?.map != null && layer != null)
                SyncRemoveLayer(__instance.map, (int)fLayerId.GetValue(layer));
            __result = false;
            return false;
        }

        private static void PreRenameDoWindowContents(Window __instance, out RenameState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return;

            var layer = fRenameDlgLayer?.GetValue(__instance);
            if (layer == null)
                return;

            __state = new RenameState
            {
                Active = true,
                Layer = layer,
                OldLabel = fLayerLabel.GetValue(layer) as string
            };
        }

        private static void PostRenameDoWindowContents(RenameState __state)
        {
            if (!__state.Active || __state.Layer == null)
                return;

            var newLabel = fLayerLabel.GetValue(__state.Layer) as string;
            if (string.Equals(newLabel, __state.OldLabel, StringComparison.Ordinal) || newLabel.NullOrEmpty())
                return;

            fLayerLabel.SetValue(__state.Layer, __state.OldLabel);
            var map = fLayerMap.GetValue(__state.Layer) as Map;
            int id = (int)fLayerId.GetValue(__state.Layer);
            if (map != null)
                SyncRenameLayer(map, id, newLabel);
        }

        private static bool PreLayerSetColor(object __instance, Color newColor)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            var map = fLayerMap.GetValue(__instance) as Map;
            if (map == null)
                return true;

            int id = (int)fLayerId.GetValue(__instance);
            if (id == 0)
                return false;

            SyncSetLayerColor(map, id, newColor);
            return false;
        }

        private static bool PreSetAssignedLayerId(Pawn pawn, Map map, int layerId)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (pawn == null || map == null)
                return false;

            int frame = Time.frameCount;
            if (pawn.thingIDNumber == lastAssignPawnId
                && map.uniqueID == lastAssignMapId
                && layerId == lastAssignLayerId
                && frame - lastAssignFrame < 30)
                return false;

            lastAssignPawnId = pawn.thingIDNumber;
            lastAssignMapId = map.uniqueID;
            lastAssignLayerId = layerId;
            lastAssignFrame = frame;

            SyncSetAssignedLayerId(pawn, map, layerId);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAddLayer(Map map, string label)
        {
            if (map == null || mUtilGetOrCreate == null || mCompAddLayer == null)
                return;
            var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
            if (comp != null)
                mCompAddLayer.Invoke(comp, new object[] { label });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDuplicateLayer(Map map, int sourceLayerId)
        {
            if (map == null || mUtilGetOrCreate == null || mCompGetLayer == null || mCompDuplicateLayer == null)
                return;
            var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
            var layer = comp == null ? null : mCompGetLayer.Invoke(comp, new object[] { sourceLayerId });
            if (layer != null)
                mCompDuplicateLayer.Invoke(comp, new object[] { layer });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncRemoveLayer(Map map, int layerId)
        {
            if (map == null || mUtilGetOrCreate == null || mCompGetLayer == null || mCompRemoveLayer == null)
                return;
            var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
            var layer = comp == null ? null : mCompGetLayer.Invoke(comp, new object[] { layerId });
            if (layer != null)
                mCompRemoveLayer.Invoke(comp, new object[] { layer });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncRenameLayer(Map map, int layerId, string newLabel)
        {
            if (map == null || newLabel.NullOrEmpty() || mUtilGetOrCreate == null || mCompGetLayer == null || fLayerLabel == null)
                return;
            var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
            var layer = comp == null ? null : mCompGetLayer.Invoke(comp, new object[] { layerId });
            if (layer != null)
                fLayerLabel.SetValue(layer, newLabel);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetLayerColor(Map map, int layerId, Color newColor)
        {
            if (map == null || mUtilGetOrCreate == null || mCompGetLayer == null || mLayerSetColor == null)
                return;
            var comp = mUtilGetOrCreate.Invoke(null, new object[] { map });
            var layer = comp == null ? null : mCompGetLayer.Invoke(comp, new object[] { layerId });
            if (layer != null)
                mLayerSetColor.Invoke(layer, new object[] { newColor });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetAssignedLayerId(Pawn pawn, Map map, int layerId)
        {
            if (pawn != null && map != null && pawn.thingIDNumber == lastAssignPawnId && map.uniqueID == lastAssignMapId)
                lastAssignFrame = -1000;
            if (pawn == null || map == null || pawn.Destroyed || mUtilSetAssignedLayerId == null)
                return;
            mUtilSetAssignedLayerId.Invoke(null, new object[] { pawn, map, layerId });
        }
    }

    // ---- 2. sirkostya.flooroffsetarea (Floors Scale&Offset, 3759130720) ----
    [MpCompatFor("sirkostya.flooroffsetarea")]
    internal class FieldV2FloorOffsetArea
    {
        private const string Tag = "[MPCompat - FloorOffsetArea] ";

        private sealed class BoxedArea
        {
            public Area Value;
        }

        private struct SwapAreaState
        {
            public bool Active;
            public object PrevArea;
        }

        private static readonly ConditionalWeakTable<Designator, BoxedArea> syncedAreaByDesignator = new();

        private static Type tArea;
        private static Type tDesigExpand;
        private static Type tDialogSettings;

        private static ConstructorInfo cArea;
        private static ConstructorInfo cDialogSettings;

        private static FieldInfo fSelectedArea;
        private static FieldInfo fDialogArea;

        private static MethodInfo mAreaGetXOffset;
        private static MethodInfo mAreaGetYOffset;
        private static MethodInfo mAreaGetTiling;
        private static MethodInfo mAreaSetOffset;
        private static MethodInfo mAreaSetTiling;
        private static MethodInfo mAreaSetLabel;
        private static MethodInfo mAreaDelete;
        private static MethodInfo mDialogSyncBuffers;

        private static int lastOffsetAreaId = int.MinValue;
        private static float lastOffsetX;
        private static float lastOffsetY;
        private static int lastOffsetFrame = -1000;

        private static int lastTilingAreaId = int.MinValue;
        private static float lastTilingVal;
        private static int lastTilingFrame = -1000;

        private static int lastLabelAreaId = int.MinValue;
        private static string lastLabelVal;
        private static int lastLabelFrame = -1000;

        public FieldV2FloorOffsetArea(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2FloorOffsetArea);
                int patched = 0;

                tArea = AccessTools.TypeByName("FloorOffsetArea.Area_FloorOffset");
                var tDesig = AccessTools.TypeByName("FloorOffsetArea.Designator_AreaFloorOffset");
                tDesigExpand = AccessTools.TypeByName("FloorOffsetArea.Designator_AreaFloorOffsetExpand");
                tDialogSettings = AccessTools.TypeByName("FloorOffsetArea.Dialog_OffsetSettings");

                if (tArea == null || tDesig == null || tDesigExpand == null)
                {
                    Log.Warning(Tag + "core FloorOffsetArea types not found; skipped.");
                    return;
                }

                cArea = AccessTools.Constructor(tArea, new[] { typeof(AreaManager) });
                cDialogSettings = tDialogSettings == null ? null : AccessTools.Constructor(tDialogSettings, new[] { tArea });

                fSelectedArea = AccessTools.DeclaredField(tDesig, "SelectedArea");
                fDialogArea = tDialogSettings == null ? null : AccessTools.DeclaredField(tDialogSettings, "area");
                mDialogSyncBuffers = tDialogSettings == null ? null : AccessTools.DeclaredMethod(tDialogSettings, "SyncBuffers", Type.EmptyTypes);

                mAreaGetXOffset = AccessTools.DeclaredPropertyGetter(tArea, "XOffset");
                mAreaGetYOffset = AccessTools.DeclaredPropertyGetter(tArea, "YOffset");
                mAreaGetTiling = AccessTools.DeclaredPropertyGetter(tArea, "Tiling");
                mAreaSetOffset = AccessTools.DeclaredMethod(tArea, "SetOffset", new[] { typeof(float), typeof(float) });
                mAreaSetTiling = AccessTools.DeclaredMethod(tArea, "SetTiling", new[] { typeof(float) });
                mAreaSetLabel = AccessTools.DeclaredPropertySetter(tArea, "RenamableLabel");
                mAreaDelete = AccessTools.DeclaredMethod(tArea, "DeleteFromManager", Type.EmptyTypes);

                MP.RegisterSyncMethod(me, nameof(SyncCreateArea)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncSetOffset)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncSetTiling)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncSetLabel)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncDeleteArea)).CancelIfAnyArgNull();

                // 1) Designator_AreaFloorOffset SyncWorker + SelectedArea swap during replay
                if (fSelectedArea != null)
                {
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorFloorOffset, tDesig, isImplicit: true, shouldConstruct: true);
                    patched++;

                    var mCanDesig = AccessTools.DeclaredMethod(tDesig, "CanDesignateCell", new[] { typeof(IntVec3) });
                    if (Track2SMF.Patch(mCanDesig, me, prefix: nameof(PreSwapSelectedArea), finalizer: nameof(FinSwapSelectedArea),
                        label: "FloorOffsetArea Designator_AreaFloorOffset.CanDesignateCell"))
                        patched++;

                    var mDesigSingle = AccessTools.DeclaredMethod(tDesig, "DesignateSingleCell", new[] { typeof(IntVec3) });
                    if (Track2SMF.Patch(mDesigSingle, me, prefix: nameof(PreSwapSelectedArea), finalizer: nameof(FinSwapSelectedArea),
                        label: "FloorOffsetArea Designator_AreaFloorOffset.DesignateSingleCell"))
                        patched++;
                }

                // 2) Creating a new Area_FloorOffset via BuildAreaPickerOptions
                var mBuildOpts = AccessTools.DeclaredMethod(tDesigExpand, "BuildAreaPickerOptions", new[] { typeof(Event), typeof(bool) });
                if (cArea != null && Track2SMF.Patch(mBuildOpts, me, postfix: nameof(PostBuildAreaPickerOptions),
                    label: "FloorOffsetArea Designator_AreaFloorOffsetExpand.BuildAreaPickerOptions"))
                    patched++;

                // 3) Area_FloorOffset mutators
                if (Track2SMF.Patch(mAreaSetOffset, me, prefix: nameof(PreSetOffset), prefixPriority: Priority.First,
                    label: "FloorOffsetArea Area_FloorOffset.SetOffset"))
                    patched++;
                if (Track2SMF.Patch(mAreaSetTiling, me, prefix: nameof(PreSetTiling), prefixPriority: Priority.First,
                    label: "FloorOffsetArea Area_FloorOffset.SetTiling"))
                    patched++;
                if (Track2SMF.Patch(mAreaSetLabel, me, prefix: nameof(PreSetRenamableLabel), prefixPriority: Priority.First,
                    label: "FloorOffsetArea Area_FloorOffset.set_RenamableLabel"))
                    patched++;
                if (Track2SMF.Patch(mAreaDelete, me, prefix: nameof(PreDeleteFromManager), prefixPriority: Priority.First,
                    label: "FloorOffsetArea Area_FloorOffset.DeleteFromManager"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/8 targets (Designator SyncWorker + SelectedArea replay swap + create/offset/tiling/label/delete).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void SyncDesignatorFloorOffset(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
            {
                var selected = fSelectedArea?.GetValue(null) as Area;
                if (selected != null && designator?.Map != null && selected.Map != designator.Map)
                    selected = null;
                sync.Write(selected);
            }
            else
            {
                var selected = sync.Read<Area>();
                if (designator != null)
                    syncedAreaByDesignator.AddOrUpdate(designator, new BoxedArea { Value = selected });
            }
        }

        private static void PreSwapSelectedArea(Designator __instance, out SwapAreaState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || __instance == null || fSelectedArea == null)
                return;
            if (!syncedAreaByDesignator.TryGetValue(__instance, out var box))
                return;

            __state = new SwapAreaState
            {
                Active = true,
                PrevArea = fSelectedArea.GetValue(null)
            };
            fSelectedArea.SetValue(null, box.Value);
        }

        private static Exception FinSwapSelectedArea(Exception __exception, SwapAreaState __state)
        {
            if (__state.Active && fSelectedArea != null)
                fSelectedArea.SetValue(null, __state.PrevArea);
            return __exception;
        }

        private static void PostBuildAreaPickerOptions(Designator __instance, Event ev, bool openSettingsAfter, List<FloatMenuOption> __result)
        {
            if (!MP.IsInMultiplayer || __instance?.Map == null || __result == null || __result.Count == 0)
                return;

            var firstOpt = __result[0];
            if (firstOpt?.action == null)
                return;

            var map = __instance.Map;
            bool selectTool = ev != null;
            bool openSettings = openSettingsAfter;
            firstOpt.action = () => SyncCreateArea(map, selectTool, openSettings);
        }

        private static bool PreSetOffset(Area __instance, float x, float y)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            if (mAreaGetXOffset != null && mAreaGetYOffset != null)
            {
                float curX = (float)mAreaGetXOffset.Invoke(__instance, null);
                float curY = (float)mAreaGetYOffset.Invoke(__instance, null);
                if (Mathf.Approximately(x, curX) && Mathf.Approximately(y, curY))
                    return false;
            }

            int frame = Time.frameCount;
            if (__instance.ID == lastOffsetAreaId
                && Mathf.Approximately(x, lastOffsetX)
                && Mathf.Approximately(y, lastOffsetY)
                && frame - lastOffsetFrame < 30)
                return false;

            lastOffsetAreaId = __instance.ID;
            lastOffsetX = x;
            lastOffsetY = y;
            lastOffsetFrame = frame;

            SyncSetOffset(__instance, x, y);
            return false;
        }

        private static bool PreSetTiling(Area __instance, float t)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            if (mAreaGetTiling != null && Mathf.Approximately(t, (float)mAreaGetTiling.Invoke(__instance, null)))
                return false;

            int frame = Time.frameCount;
            if (__instance.ID == lastTilingAreaId
                && Mathf.Approximately(t, lastTilingVal)
                && frame - lastTilingFrame < 30)
                return false;

            lastTilingAreaId = __instance.ID;
            lastTilingVal = t;
            lastTilingFrame = frame;

            SyncSetTiling(__instance, t);
            return false;
        }

        private static bool PreSetRenamableLabel(Area __instance, string value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;
            if (value.NullOrEmpty())
                return false;

            int frame = Time.frameCount;
            if (__instance.ID == lastLabelAreaId
                && string.Equals(value, lastLabelVal, StringComparison.Ordinal)
                && frame - lastLabelFrame < 30)
                return false;

            lastLabelAreaId = __instance.ID;
            lastLabelVal = value;
            lastLabelFrame = frame;

            SyncSetLabel(__instance, value);
            return false;
        }

        private static bool PreDeleteFromManager(Area __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            SyncDeleteArea(__instance);
            return false;
        }

        private static void RefreshSettingsDialogsFor(Area area, bool close)
        {
            if (area == null || tDialogSettings == null || fDialogArea == null)
                return;
            var windows = Find.WindowStack?.Windows;
            if (windows == null)
                return;

            for (int i = windows.Count - 1; i >= 0; i--)
            {
                var w = windows[i];
                if (w == null || !tDialogSettings.IsInstanceOfType(w))
                    continue;
                if (!ReferenceEquals(fDialogArea.GetValue(w), area))
                    continue;

                if (close)
                    w.Close(doCloseSound: false);
                else
                    mDialogSyncBuffers?.Invoke(w, null);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncCreateArea(Map map, bool selectTool, bool openSettings)
        {
            if (map?.areaManager == null || cArea == null)
                return;

            if (cArea.Invoke(new object[] { map.areaManager }) is not Area area)
                return;

            map.areaManager.AllAreas.Add(area);

            if (!MP.IsExecutingSyncCommandIssuedBySelf)
                return;

            fSelectedArea?.SetValue(null, area);

            if (selectTool && tDesigExpand != null && Find.DesignatorManager != null)
            {
                var zoneCat = DefDatabase<DesignationCategoryDef>.GetNamedSilentFail("Zone");
                var list = zoneCat?.AllResolvedDesignators;
                Designator found = null;
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] != null && tDesigExpand.IsInstanceOfType(list[i]))
                        {
                            found = list[i];
                            break;
                        }
                    }
                }
                if (found != null)
                    Find.DesignatorManager.Select(found);
            }

            if (openSettings && cDialogSettings != null && Find.WindowStack != null)
            {
                if (cDialogSettings.Invoke(new object[] { area }) is Window win)
                    Find.WindowStack.Add(win);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetOffset(Area area, float x, float y)
        {
            if (area == null || tArea == null || !tArea.IsInstanceOfType(area) || mAreaSetOffset == null)
                return;
            if (area.ID == lastOffsetAreaId)
                lastOffsetFrame = -1000;
            mAreaSetOffset.Invoke(area, new object[] { x, y });
            RefreshSettingsDialogsFor(area, close: false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetTiling(Area area, float t)
        {
            if (area == null || tArea == null || !tArea.IsInstanceOfType(area) || mAreaSetTiling == null)
                return;
            if (area.ID == lastTilingAreaId)
                lastTilingFrame = -1000;
            mAreaSetTiling.Invoke(area, new object[] { t });
            RefreshSettingsDialogsFor(area, close: false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetLabel(Area area, string label)
        {
            if (area == null || label.NullOrEmpty() || tArea == null || !tArea.IsInstanceOfType(area) || mAreaSetLabel == null)
                return;
            if (area.ID == lastLabelAreaId)
                lastLabelFrame = -1000;
            mAreaSetLabel.Invoke(area, new object[] { label });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDeleteArea(Area area)
        {
            if (area == null || tArea == null || !tArea.IsInstanceOfType(area) || mAreaDelete == null)
                return;
            if (fSelectedArea != null && ReferenceEquals(fSelectedArea.GetValue(null), area))
                fSelectedArea.SetValue(null, null);
            mAreaDelete.Invoke(area, null);
            RefreshSettingsDialogsFor(area, close: true);
        }
    }

    // ---- 3. merthsoft.designatorshapes (Designator Shapes Undo/Redo, 1235181370) ----
    [MpCompatFor("merthsoft.designatorshapes")]
    internal class FieldV2DesignatorShapesHistory
    {
        private const string Tag = "[MPCompat - DesignatorShapes History] ";

        public FieldV2DesignatorShapesHistory(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2DesignatorShapesHistory);
                var tHist = AccessTools.TypeByName("Merthsoft.DesignatorShapes.HistoryManager");
                if (tHist == null)
                {
                    Log.Warning(Tag + "HistoryManager not found; skipped.");
                    return;
                }

                int patched = 0;
                var targets = new MethodBase[]
                {
                    AccessTools.DeclaredMethod(tHist, "Undo", Type.EmptyTypes),
                    AccessTools.DeclaredMethod(tHist, "Redo", Type.EmptyTypes),
                    AccessTools.DeclaredMethod(tHist, "StartBuilding", Type.EmptyTypes),
                    AccessTools.DeclaredMethod(tHist, "AddEntry", new[] { typeof(Designation) }),
                    AccessTools.DeclaredMethod(tHist, "AddEntry", new[] { typeof(Blueprint) }),
                    AccessTools.DeclaredMethod(tHist, "AddEntry", new[] { typeof(Designation), typeof(Blueprint) })
                };

                for (int i = 0; i < targets.Length; i++)
                {
                    if (Track2SMF.Patch(targets[i], me, prefix: nameof(SkipInMp), prefixPriority: Priority.First,
                        label: "DesignatorShapes HistoryManager." + (targets[i]?.Name ?? "?")))
                        patched++;
                }

                Log.Message($"{Tag}patched {patched}/6 HistoryManager targets (Undo/Redo/StartBuilding/AddEntry disabled in MP).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }

    // ---- 4. eeg.moxasf (Medieval Overhaul: Adaptive Storage, 3425601715) ----
    [MpCompatFor("eeg.moxasf")]
    internal class FieldV2MedievalOverhaulAdaptiveStorage
    {
        private const string Tag = "[MPCompat - MOxASF] ";

        private static MethodInfo mWaehlen;

        public FieldV2MedievalOverhaulAdaptiveStorage(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2MedievalOverhaulAdaptiveStorage);
                int patched = 0;

                var tLagerTyp = AccessTools.TypeByName("MedievalOverhaulAdaptiveStorage.LagerTyp");
                var tLagerTypDaten = AccessTools.TypeByName("MedievalOverhaulAdaptiveStorage.LagerTypDaten");

                if (tLagerTyp != null)
                {
                    mWaehlen = AccessTools.DeclaredMethod(tLagerTyp, "Waehlen", new[] { typeof(Bill_Production), typeof(ThingDef) });
                    if (mWaehlen != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncWaehlen)).CancelIfAnyArgNull();
                        if (Track2SMF.Patch(mWaehlen, me, prefix: nameof(PreWaehlen), prefixPriority: Priority.First,
                            label: "MOxASF LagerTyp.Waehlen"))
                            patched++;
                    }

                    var mKopie = AccessTools.DeclaredMethod(tLagerTyp, "Kopie", new[] { typeof(Bill_Production), typeof(Bill) });
                    if (Track2SMF.Patch(mKopie, me, prefix: nameof(PreKopie), prefixPriority: Priority.First,
                        label: "MOxASF LagerTyp.Kopie"))
                        patched++;
                }

                if (tLagerTypDaten != null)
                {
                    var mExpose = AccessTools.DeclaredMethod(tLagerTypDaten, "ExposeData", Type.EmptyTypes);
                    if (FieldV2SavePruneUtil.PatchSkipSavingPrune(mExpose, "MOxASF LagerTypDaten.ExposeData"))
                        patched++;
                }

                Log.Message($"{Tag}patched {patched}/3 targets (LagerTyp.Waehlen synced, LagerTyp.Kopie UI guarded, LagerTypDaten.ExposeData save-prune skipped in MP).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreWaehlen(Bill_Production bill, ThingDef typ, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;

            if (bill == null || typ == null)
            {
                __result = false;
                return false;
            }

            SyncWaehlen(bill, typ);
            __result = true;
            return false;
        }

        private static bool PreKopie() => !(MP.IsInMultiplayer && MP.InInterface);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncWaehlen(Bill bill, ThingDef typ)
        {
            if (bill is not Bill_Production bp || typ == null || bp.DeletedOrDereferenced || mWaehlen == null)
                return;
            mWaehlen.Invoke(null, new object[] { bp, typ });
        }
    }

    // ---- 5. tsa.trapgridplacement (Trap Grid Placement, 3714090272) ----
    [MpCompatFor("tsa.trapgridplacement")]
    internal class FieldV2TrapGridPlacement
    {
        private const string Tag = "[MPCompat - TrapGridPlacement] ";

        private static Type tModeEnum;
        private static MethodInfo mGetMode;
        private static MethodInfo mSetMode;
        private static MethodInfo mUsesGridPlacement;

        public FieldV2TrapGridPlacement(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2TrapGridPlacement);
                int patched = 0;

                var tLayout = AccessTools.TypeByName("TrapGridPlacement.TrapGridLayout");
                tModeEnum = AccessTools.TypeByName("TrapGridPlacement.TrapBandLayoutMode");
                if (tLayout == null || tModeEnum == null)
                {
                    Log.Warning(Tag + "TrapGridLayout / TrapBandLayoutMode not found; skipped.");
                    return;
                }

                mGetMode = AccessTools.DeclaredPropertyGetter(tLayout, "Mode");
                mSetMode = AccessTools.DeclaredPropertySetter(tLayout, "Mode");
                mUsesGridPlacement = AccessTools.DeclaredMethod(tLayout, "UsesGridPlacement", new[] { typeof(ThingDef) });
                var mCycleMode = AccessTools.DeclaredMethod(tLayout, "CycleMode", Type.EmptyTypes);

                if (mGetMode == null || mSetMode == null)
                {
                    Log.Warning(Tag + "TrapGridLayout.Mode accessor missing; skipped.");
                    return;
                }

                MP.RegisterSyncMethod(me, nameof(SyncSetTrapGridMode));

                if (Track2SMF.Patch(mCycleMode, me, prefix: nameof(PreCycleMode), prefixPriority: Priority.First,
                    label: "TrapGridPlacement TrapGridLayout.CycleMode"))
                    patched++;

                // Also emit map-ordered mode sync right before DesignatorPatches.DesignateMultiCell (priority 801)
                // so mid-session joiners always agree on TrapGridLayout.Mode before trap placement replays.
                if (mUsesGridPlacement != null)
                {
                    var mMultiCell = AccessTools.DeclaredMethod(typeof(Designator), nameof(Designator.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) });
                    if (Track2SMF.Patch(mMultiCell, me, prefix: nameof(PreDesignateMultiCell), prefixPriority: 802,
                        label: "TrapGridPlacement Designator.DesignateMultiCell mode sync"))
                        patched++;
                }

                Track2SMF.RegisterReset(ResetMode);

                Log.Message($"{Tag}patched {patched}/2 targets (TrapGridLayout.CycleMode + map-ordered DesignateMultiCell mode sync + load reset).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void ResetMode()
        {
            if (mSetMode != null && tModeEnum != null)
                mSetMode.Invoke(null, new[] { Enum.ToObject(tModeEnum, 0) });
        }

        private static bool PreCycleMode()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;

            int curMode = Convert.ToInt32(mGetMode.Invoke(null, null));
            int nextMode = curMode == 0 ? 1 : 0;
            SyncSetTrapGridMode(Find.CurrentMap, nextMode);
            return false;
        }

        private static void PreDesignateMultiCell(Designator __instance, IEnumerable<IntVec3> cells)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return;
            if (__instance is not Designator_Build db || db.PlacingDef is not ThingDef td)
                return;
            if (cells is ICollection<IntVec3> col && col.Count == 0)
                return;
            if (!(bool)mUsesGridPlacement.Invoke(null, new object[] { td }))
                return;

            var map = __instance.Map ?? Find.CurrentMap;
            if (map == null)
                return;

            int curMode = Convert.ToInt32(mGetMode.Invoke(null, null));
            SyncSetTrapGridMode(map, curMode);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetTrapGridMode(Map map, int mode)
        {
            if (mSetMode == null || tModeEnum == null)
                return;
            if (mode != 0 && mode != 1)
                return;
            mSetMode.Invoke(null, new[] { Enum.ToObject(tModeEnum, mode) });
        }
    }

    // ---- 6. mrbeverage.shiftchange (Shift Change, 3783456242) ----
    [MpCompatFor("mrbeverage.shiftchange")]
    internal class FieldV2ShiftChangeDraftGuard
    {
        private const string Tag = "[MPCompat - ShiftChange DraftGuard] ";

        public FieldV2ShiftChangeDraftGuard(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("ShiftChange.Patch_DraftClearsDressBlock");
                var mPostfix = t == null ? null : AccessTools.DeclaredMethod(t, "Postfix");
                int patched = 0;
                if (Track2SMF.Patch(mPostfix, typeof(AuditSyncOnlyPostfixGuard),
                    prefix: nameof(AuditSyncOnlyPostfixGuard.SkipUnsyncedUiClick),
                    prefixPriority: Priority.First,
                    label: "ShiftChange Patch_DraftClearsDressBlock.Postfix"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/1 target (Patch_DraftClearsDressBlock.Postfix guarded on unsynced UI clicks).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // ---- 7. ferny.stylemerging (Style Merging, 3673644556) ----
    [MpCompatFor("ferny.stylemerging")]
    internal class FieldV2StyleMergingDesignatorGuard
    {
        private const string Tag = "[MPCompat - StyleMerging] ";

        public FieldV2StyleMergingDesignatorGuard(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("StyleMerging.Designator_Build_DesignateSingleCell_Patch");
                var mPostfix = t == null ? null : AccessTools.DeclaredMethod(t, "Postfix");
                int patched = 0;
                if (Track2SMF.Patch(mPostfix, typeof(AuditSyncOnlyPostfixGuard),
                    prefix: nameof(AuditSyncOnlyPostfixGuard.SkipOutsideSyncCommand),
                    prefixPriority: Priority.First,
                    label: "StyleMerging Designator_Build_DesignateSingleCell_Patch.Postfix"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/1 target (Designator_Build_DesignateSingleCell_Patch.Postfix guarded outside sync command).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // ---- 8. igora.stockpilegroups (StockpileGroups, 3780470964) ----
    [MpCompatFor("igora.stockpilegroups")]
    internal class FieldV2StockpileGroupsUiGuard
    {
        private const string Tag = "[MPCompat - StockpileGroups UI] ";

        public FieldV2StockpileGroupsUiGuard(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("StockpileGroups.MapComponent_StockpileGroups");
                var mProp = t == null ? null : AccessTools.DeclaredMethod(t, "PropagateFrom", new[] { typeof(Zone_Stockpile), typeof(bool) });
                int patched = 0;
                if (Track2SMF.Patch(mProp, typeof(FieldV2StockpileGroupsUiGuard),
                    prefix: nameof(PrePropagateFrom),
                    prefixPriority: Priority.First,
                    label: "StockpileGroups MapComponent_StockpileGroups.PropagateFrom"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/1 target (PropagateFrom skipped in MP UI frames).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PrePropagateFrom() => !(MP.IsInMultiplayer && MP.InInterface);
    }

    // ---- 9. ferny.floorpipettetool (Floor Pipette Tool, 3706877822) ----
    [MpCompatFor("ferny.floorpipettetool")]
    internal class FieldV2FloorPipetteTool
    {
        private const string Tag = "[MPCompat - FloorPipetteTool] ";

        public FieldV2FloorPipetteTool(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("FloorPipetteTool.Designator_FloorEyedropper");
                var mSingle = t == null ? null : AccessTools.DeclaredMethod(t, "DesignateSingleCell", new[] { typeof(IntVec3) });
                int patched = 0;
                if (Track2SMF.Patch(mSingle, typeof(FieldV2FloorPipetteTool),
                    prefix: nameof(PreDesignateSingleCell),
                    label: "FloorPipetteTool Designator_FloorEyedropper.DesignateSingleCell"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/1 target (Designator_FloorEyedropper kept local to issuer on sync replay).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreDesignateSingleCell()
            => !(MP.IsInMultiplayer && MP.IsExecutingSyncCommand && !MP.IsExecutingSyncCommandIssuedBySelf);
    }

    // ---- 10. memegoddess.giddyup (Giddy-Up 2 - Continued, 3674332861) ----
    [MpCompatFor("memegoddess.giddyup")]
    internal class FieldV2GiddyUpDrawOffsetGuard
    {
        private const string Tag = "[MPCompat - GiddyUp DrawOffset] ";

        private static MethodInfo mStorageGetSingleton;
        private static FieldInfo fExtendedPawnDataStore;
        private static MethodInfo mExtDataGetMount;

        public FieldV2GiddyUpDrawOffsetGuard(ModContentPack mod)
        {
            try
            {
                var tPatch = AccessTools.TypeByName("GiddyUp.Harmony.Pawn_DrawTracker_DrawPos");
                var tStorage = AccessTools.TypeByName("GiddyUp.ExtendedDataStorage");
                var tExtData = AccessTools.TypeByName("GiddyUp.ExtendedPawnData");
                if (tPatch == null || tStorage == null || tExtData == null)
                {
                    Log.Warning(Tag + "GiddyUp DrawPos/Storage types not found; skipped.");
                    return;
                }

                mStorageGetSingleton = AccessTools.DeclaredPropertyGetter(tStorage, "Singleton");
                fExtendedPawnDataStore = AccessTools.DeclaredField(tStorage, "_extendedPawnDataStore");
                mExtDataGetMount = AccessTools.DeclaredPropertyGetter(tExtData, "Mount");
                var mDrawOffset = AccessTools.DeclaredMethod(tPatch, "DrawOffset", new[] { typeof(Pawn_DrawTracker) });

                int patched = 0;
                if (mStorageGetSingleton != null && fExtendedPawnDataStore != null && mExtDataGetMount != null)
                {
                    if (Track2SMF.Patch(mDrawOffset, typeof(FieldV2GiddyUpDrawOffsetGuard),
                        prefix: nameof(PreDrawOffset),
                        prefixPriority: Priority.First,
                        label: "GiddyUp Pawn_DrawTracker_DrawPos.DrawOffset"))
                        patched++;
                }

                Log.Message($"{Tag}patched {patched}/1 target (DrawOffset prevented from UI Dismount/store mutation when Mount == null).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        // Target DrawOffset is static with parameter 0 named "__instance", so bind via __0.
        private static bool PreDrawOffset(Pawn_DrawTracker __0, ref Vector3 __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __0?.pawn == null)
                return true;

            var singleton = mStorageGetSingleton.Invoke(null, null);
            if (singleton == null || fExtendedPawnDataStore.GetValue(singleton) is not IDictionary store)
            {
                __result = Vector3.zero;
                return false;
            }

            int pawnId = __0.pawn.thingIDNumber;
            if (!store.Contains(pawnId))
            {
                __result = Vector3.zero;
                return false;
            }

            var extData = store[pawnId];
            if (extData == null || mExtDataGetMount.Invoke(extData, null) == null)
            {
                __result = Vector3.zero;
                return false;
            }

            return true;
        }
    }

    // ---- 11. hlx.ultratechalteredcarbon (Altered Carbon 2: ReSleeved, 2196278117) ----
    [MpCompatFor("hlx.ultratechalteredcarbon")]
    internal class FieldV2AlteredCarbonPresetIds
    {
        private const string Tag = "[MPCompat - AlteredCarbon Presets] ";

        private struct LocalIdRandState
        {
            public bool Active;
            public bool HasLocalOverride;
            public bool PrevLocalOverride;
        }

        private static FieldInfo fUseLocalIdsOverride;
        private static FieldInfo fPresets;
        private static FieldInfo fPresetSleeve;

        public FieldV2AlteredCarbonPresetIds(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2AlteredCarbonPresetIds);
                var tAcUtils = AccessTools.TypeByName("AlteredCarbon.AC_Utils");
                var tPreset = AccessTools.TypeByName("AlteredCarbon.SleevePreset");
                var tUniqueIdsPatch = AccessTools.TypeByName("Multiplayer.Client.Patches.UniqueIdsPatch");

                fUseLocalIdsOverride = tUniqueIdsPatch == null ? null : AccessTools.Field(tUniqueIdsPatch, "useLocalIdsOverride");
                fPresets = tAcUtils == null ? null : AccessTools.DeclaredField(tAcUtils, "presets");
                fPresetSleeve = tPreset == null ? null : AccessTools.DeclaredField(tPreset, "sleeve");
                var mLoadPresets = tAcUtils == null ? null : AccessTools.DeclaredMethod(tAcUtils, "LoadPresets", Type.EmptyTypes);

                int patched = 0;
                if (mLoadPresets != null && fPresets != null && fPresetSleeve != null)
                {
                    if (Track2SMF.Patch(mLoadPresets, me,
                        prefix: nameof(PreLoadPresets),
                        postfix: nameof(PostLoadPresets),
                        finalizer: nameof(FinLoadPresets),
                        prefixPriority: Priority.First,
                        label: "AlteredCarbon AC_Utils.LoadPresets"))
                        patched++;
                }

                Log.Message($"{Tag}patched {patched}/1 target (AC_Utils.LoadPresets local ID isolation + nested Gene/Hediff/Ability/Thing ID reassignment).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreLoadPresets(out LocalIdRandState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer)
                return;

            bool hasOverride = fUseLocalIdsOverride != null;
            bool prevOverride = false;
            if (hasOverride)
            {
                prevOverride = (bool)fUseLocalIdsOverride.GetValue(null);
                fUseLocalIdsOverride.SetValue(null, true);
            }

            Rand.PushState();
            __state = new LocalIdRandState
            {
                Active = true,
                HasLocalOverride = hasOverride,
                PrevLocalOverride = prevOverride
            };
        }

        private static void PostLoadPresets(LocalIdRandState __state)
        {
            if (!__state.Active || Find.UniqueIDsManager == null)
                return;

            if (fPresets?.GetValue(null) is not IDictionary presets || presets.Count == 0)
                return;

            var uid = Find.UniqueIDsManager;
            var seenGenes = new HashSet<Gene>();
            var seenHediffs = new HashSet<Hediff>();
            var seenAbilities = new HashSet<Ability>();
            var seenThings = new HashSet<Thing>();
            var tmpThings = new List<Thing>();

            foreach (var presetObj in presets.Values)
            {
                if (presetObj == null)
                    continue;
                if (fPresetSleeve.GetValue(presetObj) is not Pawn sleeve)
                    continue;

                if (seenThings.Add(sleeve))
                    sleeve.thingIDNumber = uid.GetNextThingID();

                if (sleeve.genes != null)
                {
                    ReassignGenes(sleeve.genes.Endogenes, seenGenes, uid);
                    ReassignGenes(sleeve.genes.Xenogenes, seenGenes, uid);
                }

                var hediffs = sleeve.health?.hediffSet?.hediffs;
                if (hediffs != null)
                {
                    for (int i = 0; i < hediffs.Count; i++)
                    {
                        var h = hediffs[i];
                        if (h == null)
                            continue;
                        if (seenHediffs.Add(h))
                            h.loadID = uid.GetNextHediffID();
                        ReassignAbilities(h.AllAbilitiesForReading, seenAbilities, uid);
                    }
                }

                if (sleeve.abilities != null)
                {
                    ReassignAbilities(sleeve.abilities.abilities, seenAbilities, uid);
                    ReassignAbilities(sleeve.abilities.AllAbilitiesForReading, seenAbilities, uid);
                }

                tmpThings.Clear();
                ThingOwnerUtility.GetAllThingsRecursively(sleeve, tmpThings, allowUnreal: true);
                for (int i = 0; i < tmpThings.Count; i++)
                {
                    var t = tmpThings[i];
                    if (t == null)
                        continue;
                    if (seenThings.Add(t))
                        t.thingIDNumber = uid.GetNextThingID();

                    var eqAbility = t.TryGetComp<CompEquippableAbility>()?.AbilityForReading;
                    if (eqAbility != null && seenAbilities.Add(eqAbility))
                        eqAbility.Id = uid.GetNextAbilityID();
                }
            }
        }

        private static void ReassignGenes(List<Gene> genes, HashSet<Gene> seen, UniqueIDsManager uid)
        {
            if (genes == null)
                return;
            for (int i = 0; i < genes.Count; i++)
            {
                var g = genes[i];
                if (g != null && seen.Add(g))
                    g.loadID = uid.GetNextGeneID();
            }
        }

        private static void ReassignAbilities(List<Ability> abilities, HashSet<Ability> seen, UniqueIDsManager uid)
        {
            if (abilities == null)
                return;
            for (int i = 0; i < abilities.Count; i++)
            {
                var ab = abilities[i];
                if (ab != null && seen.Add(ab))
                    ab.Id = uid.GetNextAbilityID();
            }
        }

        private static Exception FinLoadPresets(Exception __exception, LocalIdRandState __state)
        {
            if (!__state.Active)
                return __exception;

            try
            {
                if (__state.HasLocalOverride && fUseLocalIdsOverride != null)
                    fUseLocalIdsOverride.SetValue(null, __state.PrevLocalOverride);
            }
            finally
            {
                Rand.PopState();
            }
            return __exception;
        }
    }

    // ---- 12. woolstrand.realruins (Real Ruins, 1552146295) ----
    [MpCompatFor("woolstrand.realruins")]
    internal class FieldV2RealRuinsScribeGuards
    {
        private const string Tag = "[MPCompat - RealRuins ScribeGuards] ";

        private static AccessTools.FieldRef<bool> loadGameMarkerLoadingRef;

        public FieldV2RealRuinsScribeGuards(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2RealRuinsScribeGuards);

                var tLoadGameMarker = AccessTools.TypeByName("Multiplayer.Client.LoadGameMarker");
                var fLoading = tLoadGameMarker == null ? null : AccessTools.Field(tLoadGameMarker, "loading");
                if (fLoading != null && fLoading.FieldType == typeof(bool) && fLoading.IsStatic)
                    loadGameMarkerLoadingRef = AccessTools.StaticFieldRefAccess<bool>(fLoading);

                int dupPatched = 0;
                int healthPatched = 0;

                foreach (var asm in mod.assemblies.loadedAssemblies)
                {
                    var tDup = asm.GetType("RealRuins.DuplicateLoadIds", false);
                    var tNested = tDup?.GetNestedType("Hediff_ExposeData_Patch", BindingFlags.Public | BindingFlags.NonPublic);
                    var mDupPost = tNested == null ? null : AccessTools.DeclaredMethod(tNested, "Postfix");
                    if (mDupPost != null && Track2SMF.Patch(mDupPost, me,
                        prefix: nameof(PreHediffExposeDataPostfix),
                        prefixPriority: Priority.First,
                        label: "RealRuins DuplicateLoadIds+Hediff_ExposeData_Patch.Postfix"))
                        dupPatched++;

                    var tRestore = asm.GetType("RealRuins.PawnRestoreUtility", false);
                    var mRestoreHealth = tRestore == null ? null : AccessTools.DeclaredMethod(tRestore, "RestorePawnHealth", new[] { typeof(XmlNode), typeof(Pawn) });
                    if (mRestoreHealth != null && Track2SMF.Patch(mRestoreHealth, me,
                        prefix: nameof(PreRestorePawnHealth),
                        finalizer: nameof(FinRestorePawnHealth),
                        label: "RealRuins PawnRestoreUtility.RestorePawnHealth"))
                        healthPatched++;
                }

                Log.Message($"{Tag}patched {dupPatched + healthPatched} targets (DuplicateLoadIds={dupPatched}, RestorePawnHealth={healthPatched}, LoadGameMarker={loadGameMarkerLoadingRef != null}).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreHediffExposeDataPostfix()
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (loadGameMarkerLoadingRef != null)
                return loadGameMarkerLoadingRef();
            return Current.ProgramState != ProgramState.Playing;
        }

        private struct RestorePawnHealthState
        {
            public bool Active;
            public int CrossRefCount;
            public HashSet<IExposable> PreExistingPostLoads;
        }

        private static void PreRestorePawnHealth(out RestorePawnHealthState __state)
        {
            bool active = MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Inactive;
            HashSet<IExposable> prePostLoads = null;
            if (active && Scribe.loader?.initer?.saveablesToPostLoad is { Count: > 0 } existing)
                prePostLoads = new HashSet<IExposable>(existing);
            __state = new RestorePawnHealthState
            {
                Active = active,
                CrossRefCount = active ? (Scribe.loader?.crossRefs?.crossReferencingExposables?.Count ?? 0) : 0,
                PreExistingPostLoads = prePostLoads,
            };
        }

        private static Exception FinRestorePawnHealth(Exception __exception, RestorePawnHealthState __state)
        {
            if (__state.Active && Scribe.mode == LoadSaveMode.Inactive)
            {
                Scribe.loader?.crossRefs?.loadIDs?.Clear();
                var crossRefs = Scribe.loader?.crossRefs?.crossReferencingExposables;
                if (crossRefs != null && crossRefs.Count > __state.CrossRefCount)
                    crossRefs.RemoveRange(__state.CrossRefCount, crossRefs.Count - __state.CrossRefCount);
                var postLoads = Scribe.loader?.initer?.saveablesToPostLoad;
                if (postLoads != null)
                {
                    if (__state.PreExistingPostLoads == null)
                        postLoads.Clear();
                    else
                        postLoads.RemoveWhere(x => !__state.PreExistingPostLoads.Contains(x));
                }
            }
            return __exception;
        }
    }

    // ---- 13. mlie.flickablestorage (Flickable Storage, 2497907804) ----
    [MpCompatFor("mlie.flickablestorage")]
    internal class FieldV2FlickableStorageCullGuard
    {
        private const string Tag = "[MPCompat - FlickableStorage] ";

        private static FieldInfo fHaulDestinations;

        public FieldV2FlickableStorageCullGuard(ModContentPack mod)
        {
            try
            {
                var tTracker = AccessTools.TypeByName("FlickableStorage.GlobalStorageTracker");
                fHaulDestinations = tTracker == null ? null : AccessTools.DeclaredField(tTracker, "haulDestinations");
                var mCull = tTracker == null ? null : AccessTools.DeclaredMethod(tTracker, "cull", Type.EmptyTypes);

                int patched = 0;
                if (Track2SMF.Patch(mCull, typeof(FieldV2FlickableStorageCullGuard),
                    prefix: nameof(PreCull),
                    prefixPriority: Priority.First,
                    label: "FlickableStorage GlobalStorageTracker.cull"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/1 target (GlobalStorageTracker.cull skipped on MP save + null-guarded destination?.Map).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreCull(object __instance)
        {
            if (__instance == null || fHaulDestinations == null)
                return true;
            if (fHaulDestinations.GetValue(__instance) is not Dictionary<IHaulDestination, int> dict)
                return true;

            bool savingInMp = MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving;
            var keys = new List<IHaulDestination>(dict.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                var destination = keys[i];
                if (destination == null)
                    continue;

                if (destination is Thing th && th.Destroyed)
                {
                    dict.Remove(destination);
                    continue;
                }

                if (destination is Zone z && (z.Map == null || z.cells == null || z.cells.Count == 0 || z.Map.zoneManager?.AllZones?.Contains(z) != true))
                {
                    dict.Remove(destination);
                    continue;
                }

                if (savingInMp)
                    continue;

                if (dict.TryGetValue(destination, out int status) && status == 0)
                {
                    dict.Remove(destination);
                    continue;
                }

                var all = destination.Map?.haulDestinationManager?.AllHaulDestinations;
                if (all == null)
                    continue;

                if (all.FirstOrDefault(d => d != null && d.Position == destination.Position) != destination)
                    dict.Remove(destination);
            }

            return false;
        }
    }

    // ---- 14. kaitorisenkou.modularweapons2 (ModularWeapons 2, 3497834944) ----
    [MpCompatFor("kaitorisenkou.modularweapons2")]
    internal class FieldV2ModularWeapons2LoadPreset
    {
        private const string Tag = "[MPCompat - ModularWeapons2 LoadPreset] ";

        private static Type tDialogGunsmith;
        private static FieldInfo fDialogWeaponComp;
        private static MethodInfo mDialogOnPartsChanged;

        public FieldV2ModularWeapons2LoadPreset(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2ModularWeapons2LoadPreset);
                var tComp = AccessTools.TypeByName("ModularWeapons2.CompModularWeapon");
                var tExposer = AccessTools.TypeByName("ModularWeapons2.CMW_Exposer");
                tDialogGunsmith = AccessTools.TypeByName("ModularWeapons2.Dialog_Gunsmith");
                fDialogWeaponComp = tDialogGunsmith == null ? null : AccessTools.Field(tDialogGunsmith, "weaponComp");
                mDialogOnPartsChanged = tDialogGunsmith == null ? null : AccessTools.DeclaredMethod(tDialogGunsmith, "OnPartsChanged", Type.EmptyTypes);

                var mUnpack = (tComp == null || tExposer == null)
                    ? null
                    : AccessTools.DeclaredMethod(tComp, "UnpackExposer", new[] { tExposer });

                int patched = 0;
                if (mUnpack != null)
                {
                    MP.RegisterSyncMethod(mUnpack).ExposeParameter(0).CancelIfAnyArgNull();
                    patched++;

                    if (Track2SMF.Patch(mUnpack, me,
                        prefix: nameof(PreUnpackExposerSessionGuard),
                        postfix: nameof(PostUnpackExposer),
                        label: "ModularWeapons2 CompModularWeapon.UnpackExposer session guard + UI refresh"))
                        patched++;
                }

                Log.Message($"{Tag}patched {patched}/2 targets (CompModularWeapon.UnpackExposer synced via ExposeParameter(0) + gunsmith session lock + Dialog_Gunsmith refresh).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreUnpackExposerSessionGuard(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;
            if (!ModularWeapons2.GunsmithTrackingActive)
                return true;
            return ModularWeapons2.HasOpenUnresolvedGunsmith(__instance);
        }

        private static void PostUnpackExposer(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || __instance == null)
                return;
            if (tDialogGunsmith == null || fDialogWeaponComp == null || mDialogOnPartsChanged == null)
                return;

            var windows = Find.WindowStack?.Windows;
            if (windows == null)
                return;

            for (int i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                if (w != null && tDialogGunsmith.IsInstanceOfType(w) && ReferenceEquals(fDialogWeaponComp.GetValue(w), __instance))
                    mDialogOnPartsChanged.Invoke(w, null);
            }
        }
    }

    // ---- 15. chaotic.rvinterior (Vehicle Interior Framework, 3184281714) ----
    [MpCompatFor("chaotic.rvinterior")]
    internal class FieldV2RvInteriorContinuationJobId
    {
        private const string Tag = "[MPCompat - RVInterior ContinuationJobId] ";

        private static MethodInfo mJobMapContextTryGet;
        private static FieldInfo fContextContinuation;

        public FieldV2RvInteriorContinuationJobId(ModContentPack mod)
        {
            try
            {
                var tJobMapContext = AccessTools.TypeByName("VehicleInteriorFramework.ConnectedMaps.JobMapContext");
                if (tJobMapContext == null)
                {
                    Log.Warning(Tag + "JobMapContext not found; skipped.");
                    return;
                }

                mJobMapContextTryGet = AccessTools.DeclaredMethod(tJobMapContext, "TryGet", new[] { typeof(Job), tJobMapContext.MakeByRefType() });
                fContextContinuation = AccessTools.DeclaredField(tJobMapContext, "continuation");
                var mTryTake = AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob),
                    new[] { typeof(Job), typeof(JobTag?), typeof(bool) });

                int patched = 0;
                if (mJobMapContextTryGet != null && fContextContinuation != null)
                {
                    if (Track2SMF.Patch(mTryTake, typeof(FieldV2RvInteriorContinuationJobId),
                        prefix: nameof(PreTryTakeOrderedJob),
                        label: "RVInterior Pawn_JobTracker.TryTakeOrderedJob continuation job ID"))
                        patched++;
                }

                Log.Message($"{Tag}patched {patched}/1 target (assign synced GetNextJobID to JobMapContext.continuation on TryTakeOrderedJob replay).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreTryTakeOrderedJob(Job job)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || job == null)
                return;
            if (mJobMapContextTryGet == null || fContextContinuation == null || Find.UniqueIDsManager == null)
                return;

            var current = job;
            int guard = 0;
            while (current != null && guard++ < 8)
            {
                object[] args = { current, null };
                if (!(bool)mJobMapContextTryGet.Invoke(null, args) || args[1] == null)
                    break;

                var next = fContextContinuation.GetValue(args[1]) as Job;
                if (next == null)
                    break;

                if (next.loadID < 0)
                    next.loadID = Find.UniqueIDsManager.GetNextJobID();

                current = next;
            }
        }
    }

    // ---- 16. ninagoblin.visitsettlements (Visit Settlements, 3535955435) ----
    // Live Desync-24075 root cause (28 Dec 2026): VS_WorldComponent_SettlementEvents initializes
    // `raidDaysCount = Randomize(raidDayMin, raidDayMax)` in its constructor (consuming Rand on LoadGame)
    // and never scribes `raidDaysCount` in ExposeData(). Once a save passes raidDayMin days, a joining
    // client rolls a different raidDaysCount and immediately splits the World Rand stream on the first tick.
    [MpCompatFor("ninagoblin.visitsettlements")]
    internal class FieldV2VisitSettlementsRaidDays
    {
        private const string Tag = "[MPCompat - VisitSettlements RaidDays] ";
        private const int CtorRandSeed = 0x56535244; // "VSRD"
        private static FieldInfo fRaidDaysCount;

        public FieldV2VisitSettlementsRaidDays(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2VisitSettlementsRaidDays);
                var tEvents = AccessTools.TypeByName("VS_WorldComponent_SettlementEvents");
                if (tEvents == null)
                {
                    Log.Warning(Tag + "VS_WorldComponent_SettlementEvents not found; skipped.");
                    return;
                }

                fRaidDaysCount = AccessTools.DeclaredField(tEvents, "raidDaysCount");
                var ctor = AccessTools.DeclaredConstructor(tEvents, new[] { typeof(RimWorld.Planet.World) });
                var mExpose = AccessTools.DeclaredMethod(tEvents, "ExposeData", Type.EmptyTypes);
                int patched = 0;

                if (ctor != null && Track2SMF.Patch(ctor, me,
                    prefix: nameof(PreCtorPushRand),
                    finalizer: nameof(FinCtorPopRand),
                    prefixPriority: Priority.First,
                    label: "VisitSettlements VS_WorldComponent_SettlementEvents..ctor"))
                    patched++;

                if (fRaidDaysCount != null && mExpose != null && Track2SMF.Patch(mExpose, me,
                    postfix: nameof(PostExposeData),
                    label: "VisitSettlements VS_WorldComponent_SettlementEvents.ExposeData"))
                    patched++;

                Log.Message($"{Tag}patched {patched}/2 targets (isolated ctor Rand + scribed raidDaysCount in ExposeData).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreCtorPushRand(out bool __state)
        {
            if (!MP.IsInMultiplayer)
            {
                __state = false;
                return;
            }
            Rand.PushState(CtorRandSeed);
            __state = true;
        }

        private static Exception FinCtorPopRand(Exception __exception, bool __state)
        {
            if (__state && (UnityData.IsInMainThread || MP.IsInMultiplayer))
                Rand.PopState();
            return __exception;
        }

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fRaidDaysCount == null)
                return;

            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.LoadingVars)
            {
                int val = (int)fRaidDaysCount.GetValue(__instance);
                Scribe_Values.Look(ref val, "mp_vsRaidDaysCount", -1);
                if (Scribe.mode == LoadSaveMode.LoadingVars && val >= 0)
                    fRaidDaysCount.SetValue(__instance, val);
            }
        }
    }

    // ---- 17. OskarPotocki.VanillaFactionsExpanded.Core — CompBuildingCalls ambient sound RNG isolation ----
    // Preemptive unsaved-state audit (28 Dec 2026): CompBuildingCalls.Initialize & CompTick roll nextTick and
    // ambient soundDefs via Verse.Rand without saving tickCounter/nextTick in PostExposeData(). Sound-only:
    // isolate both methods so they can never shift the shared map/load Rand stream.
    [MpCompatFor("OskarPotocki.VanillaFactionsExpanded.Core")]
    internal class FieldV2VefBuildingCalls
    {
        private const string Tag = "[MPCompat - VEF CompBuildingCalls] ";

        public FieldV2VefBuildingCalls(ModContentPack mod)
        {
            try
            {
                var tCalls = AccessTools.TypeByName("VEF.Buildings.CompBuildingCalls");
                if (tCalls == null)
                    return;

                int patched = 0;
                var mInit = AccessTools.DeclaredMethod(tCalls, "Initialize", new[] { typeof(CompProperties) });
                var mTick = AccessTools.DeclaredMethod(tCalls, "CompTick", Type.EmptyTypes);
                if (mInit != null && Track2SMF.PatchPushPopRandMp(mInit, "VEF CompBuildingCalls.Initialize"))
                    patched++;
                if (mTick != null && Track2SMF.PatchPushPopRandMp(mTick, "VEF CompBuildingCalls.CompTick"))
                    patched++;

                Log.Message($"{Tag}isolated Rand on {patched}/2 methods (Initialize + CompTick).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // ---- 18. OskarPotocki.VFE.Insectoid2 — CompInsectCalls ambient sound RNG isolation ----
    // Same unsaved nextTick/soundDefs pattern as VEF CompBuildingCalls.
    [MpCompatFor("OskarPotocki.VFE.Insectoid2")]
    internal class FieldV2InsectCalls
    {
        private const string Tag = "[MPCompat - VFEI2 CompInsectCalls] ";

        public FieldV2InsectCalls(ModContentPack mod)
        {
            try
            {
                var tCalls = AccessTools.TypeByName("VFEInsectoids.CompInsectCalls");
                if (tCalls == null)
                    return;

                int patched = 0;
                var mInit = AccessTools.DeclaredMethod(tCalls, "Initialize", new[] { typeof(CompProperties) });
                var mTick = AccessTools.DeclaredMethod(tCalls, "CompTick", Type.EmptyTypes);
                if (mInit != null && Track2SMF.PatchPushPopRandMp(mInit, "VFEI2 CompInsectCalls.Initialize"))
                    patched++;
                if (mTick != null && Track2SMF.PatchPushPopRandMp(mTick, "VFEI2 CompInsectCalls.CompTick"))
                    patched++;

                Log.Message($"{Tag}isolated Rand on {patched}/2 methods (Initialize + CompTick).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // ---- 19. sarg.alphagenes — HediffComp_Teratogenesis unsaved tickInterval ----
    // Preemptive unsaved-state audit (28 Dec 2026): CompExposeData scribes tickCounter but omits tickInterval,
    // resetting tickInterval to 0 on every join/reload and granting a free Carcinoma on the very next tick.
    [MpCompatFor("sarg.alphagenes")]
    internal class FieldV2AlphaGenesTeratogenesis
    {
        private const string Tag = "[MPCompat - AlphaGenes Teratogenesis] ";
        private static FieldInfo fTickInterval;

        public FieldV2AlphaGenesTeratogenesis(ModContentPack mod)
        {
            try
            {
                var tTerato = AccessTools.TypeByName("AlphaGenes.HediffComp_Teratogenesis");
                if (tTerato == null)
                    return;

                fTickInterval = AccessTools.DeclaredField(tTerato, "tickInterval");
                var mExpose = AccessTools.DeclaredMethod(tTerato, "CompExposeData", Type.EmptyTypes);
                if (fTickInterval != null && mExpose != null && Track2SMF.Patch(mExpose, typeof(FieldV2AlphaGenesTeratogenesis),
                    postfix: nameof(PostCompExposeData),
                    label: "AlphaGenes HediffComp_Teratogenesis.CompExposeData"))
                {
                    Log.Message(Tag + "scribed tickInterval in CompExposeData.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PostCompExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fTickInterval == null)
                return;

            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.LoadingVars)
            {
                int val = (int)fTickInterval.GetValue(__instance);
                Scribe_Values.Look(ref val, "mp_teratoTickInterval", -1);
                if (Scribe.mode == LoadSaveMode.LoadingVars && val >= 0)
                    fTickInterval.SetValue(__instance, val);
            }
        }
    }
}
