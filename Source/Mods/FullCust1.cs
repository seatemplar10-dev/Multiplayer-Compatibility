using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Gravship Fleet (asunib.gravshipfleet). FleetLauncher.AdvanceAirborne (Postfix after the map draw, once per frame) does
    /// launch.timeLeft -= Time.deltaTime, so the cutscene timer that decides when Depart() runs (a sim change) follows each PC's frame
    /// rate. In multiplayer the per-frame subtraction is replaced by one fixed step per game tick (TickManager.DoSingleTick postfix).
    /// Depart() and SetStage() calls inside AdvanceAirborne are no-ops in multiplayer (frame path draws only); the same stage decision
    /// (no gravship -> Failed, resumed or timeLeft &lt;= 0 -> Depart) runs in the DoSingleTick postfix, so every PC launches at the same tick.</summary>
    [MpCompatFor("asunib.gravshipfleet")]
    public class GravshipFleetCust1
    {
        private const float Step = 1f / 60f;
        private static MethodInfo liveGetter, advanceAllM;
        public static int replaced;

        public GravshipFleetCust1(ModContentPack mod)
        {
            var launcher = AccessTools.TypeByName("GravshipFleet.FleetLauncher");
            liveGetter = AccessTools.DeclaredPropertyGetter(launcher, "Live");
            advanceAllM = AccessTools.DeclaredMethod(launcher, "AdvanceAll", Type.EmptyTypes);

            // Drive all fleet launch advancement (AdvanceQueued -> LiftUnwatched, AdvanceAirborne, Retire) strictly
            // from TickManager.DoSingleTick instead of World.WorldUpdate render frames, using fixed 1/60s deltaTime.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(launcher, "AdvanceAirborne"),
                transpiler: new HarmonyMethod(typeof(GravshipFleetCust1), nameof(Transpile)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(TickManager), nameof(TickManager.DoSingleTick)),
                postfix: new HarmonyMethod(typeof(GravshipFleetCust1), nameof(TickPostfix)));

            var skip = new HarmonyMethod(typeof(GravshipFleetCust1), nameof(SkipInMp));
            foreach (var n in new[]
            {
                "GravshipFleet.Patch_FleetAdvancesBeforeTheMapIsDrawn",
                "GravshipFleet.CutsceneSpeed.Patch_VanillaClock",
                "GravshipFleet.CutsceneSpeed.Patch_FleetClock"
            })
            {
                var mPost = AccessTools.DeclaredMethod(AccessTools.TypeByName(n), "Postfix");
                if (mPost != null) MpCompat.harmony.Patch(mPost, prefix: skip);
            }

            // FleetRegistry.NoteLanded: replace viewer-dependent Map.IsPlayerHome with real player faction check.
            var regT = AccessTools.TypeByName("GravshipFleet.FleetRegistry");
            var mNoteLanded = regT == null ? null : AccessTools.DeclaredMethod(regT, "NoteLanded");
            if (mNoteLanded != null)
            {
                MpCompat.harmony.Patch(mNoteLanded,
                    transpiler: new HarmonyMethod(typeof(GravshipFleetCust1), nameof(TranspileNoteLanded)));
            }

            Log.Message("[MPCompat - FULL1127 CU] Gravship Fleet: full tick-driven AdvanceAll + NoteLanded multifaction registered (deltaTime x" + replaced + ")");
        }

        public static bool SkipInMp() => !MP.IsInMultiplayer;
        public static float FrameDelta() => MP.IsInMultiplayer ? Step : Time.deltaTime;

        public static bool IsRealPlayerHomeMap(Map map)
        {
            if (map == null) return false;
            if (!MP.IsInMultiplayer) return map.IsPlayerHome;
            if (map.wasSpawnedViaGravShipLanding) return true;
            var parent = map.Parent;
            if (parent?.def == null || !parent.def.canBePlayerHome) return false;
            var pf = map.ParentFaction;
            return pf != null && pf.IsPlayer && !FullCust3.IsSpectator(pf);
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var dt = AccessTools.PropertyGetter(typeof(Time), nameof(Time.deltaTime));
            foreach (var ins in instructions)
            {
                if (ins.Calls(dt))
                {
                    replaced++;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(GravshipFleetCust1), nameof(FrameDelta))) { labels = ins.labels, blocks = ins.blocks };
                }
                else yield return ins;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileNoteLanded(IEnumerable<CodeInstruction> instructions)
        {
            var isHome = AccessTools.PropertyGetter(typeof(Map), nameof(Map.IsPlayerHome));
            var helper = AccessTools.Method(typeof(GravshipFleetCust1), nameof(IsRealPlayerHomeMap));
            foreach (var ins in instructions)
            {
                if (ins.Calls(isHome))
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ins.labels, blocks = ins.blocks };
                else
                    yield return ins;
            }
        }

        private static void TickPostfix()
        {
            if (!MP.IsInMultiplayer || liveGetter == null || advanceAllM == null) return;
            var live = liveGetter.Invoke(null, null);
            if (live != null) advanceAllM.Invoke(live, null);
        }
    }
}

namespace Multiplayer.Compat
{
    /// <summary>Planning Extended (scherub.planningextended). BaseShapePlanDesignator.DesignateMultiCell reads UI.MouseMapPosition(),
    /// key-held flags, the picked colour and the selected shape/variant, all per PC, and the designators are not synced by MP (the
    /// override is not the Designator base method). In multiplayer the local call is turned into one synced call that carries the drag
    /// cells, the mouse cell, the colour, the shape, the variant and the key flags; every PC then forces that state on its own designator
    /// instance and replays the original DesignateMultiCell (mouse read replaced by the carried cell).</summary>
    [MpCompatFor("Scherub.PlanningExtended")]
    public class PlanningExtendedCust1
    {
        private static Type shapeDes, planDes, colorDes, shapeBase, undoRedoDes, colorPickerDes, pasteDes, planLayoutT, planCellT, planDesigEnumT;
        private static FieldInfo fCenter, fSkip, fModifier, fPick, fColor, fShape;
        private static FieldInfo fPickerCallback, fPickerReject, fPasteLayout;
        private static PropertyInfo pOverwrite, pGrabPos, pModSettings, pLayoutCells;
        private static PropertyInfo pCellPos, pCellDesig, pCellColor, pCellRot, pCellVariant;
        private static MethodInfo mSelectShape, mCellsSrc, mGetGrabOffset, mLayoutDesignate, mPickerGetColor;
        private static ConstructorInfo cPlanCell, cPlanLayoutList;
        [ThreadStatic] private static bool replaying;
        [ThreadStatic] private static IntVec3 replayMouse;
        [ThreadStatic] private static bool? replayOverwrite;
        public static int replaced;

        public PlanningExtendedCust1(ModContentPack mod)
        {
            shapeDes = AccessTools.TypeByName("PlanningExtended.Designators.BaseShapePlanDesignator");
            planDes = AccessTools.TypeByName("PlanningExtended.Designators.BasePlanDesignator");
            colorDes = AccessTools.TypeByName("PlanningExtended.Designators.BaseColorPlanDesignator");
            undoRedoDes = AccessTools.TypeByName("PlanningExtended.Designators.BaseUndoRedoPlanDesignator");
            shapeBase = AccessTools.TypeByName("PlanningExtended.Shapes.BaseShape");
            fCenter = AccessTools.DeclaredField(planDes, "<IsCenterModeKeyPressed>k__BackingField");
            fSkip = AccessTools.DeclaredField(planDes, "<IsSkipExistingDesignationsKeyPressed>k__BackingField");
            fModifier = AccessTools.DeclaredField(planDes, "<IsModifierKeyPressed>k__BackingField");
            fPick = AccessTools.DeclaredField(colorDes, "<IsColorPickModeEnabled>k__BackingField");
            fColor = AccessTools.DeclaredField(colorDes, "colorDef");
            fShape = AccessTools.DeclaredField(shapeDes, "<SelectedShape>k__BackingField");
            mSelectShape = AccessTools.DeclaredMethod(shapeDes, "SelectShape");
            var dmc = AccessTools.DeclaredMethod(shapeDes, "DesignateMultiCell");
            MpCompat.harmony.Patch(dmc,
                prefix: new HarmonyMethod(typeof(PlanningExtendedCust1), nameof(Prefix)) { priority = Priority.First, before = new[] { "multiplayer" } },
                transpiler: new HarmonyMethod(typeof(PlanningExtendedCust1), nameof(Transpile)));
            MP.RegisterSyncMethod(typeof(PlanningExtendedCust1), nameof(Replay));

            // V4 P0-8: Sync resolved OverwriteDesignation (incorporates local Settings.useSkipInsteadOfReplaceAsDefault)
            // and keep UndoRedoManager.Add / PlanManager.SetCachedPlanLayout strictly on the issuing client.
            if (undoRedoDes != null)
            {
                pOverwrite = AccessTools.Property(undoRedoDes, "OverwriteDesignation");
                var mGetOverwrite = pOverwrite?.GetGetMethod(true);
                if (mGetOverwrite != null)
                    MpCompat.harmony.Patch(mGetOverwrite, prefix: new HarmonyMethod(typeof(PlanningExtendedCust1), nameof(PreOverwriteDesignation)));
            }
            var mUndoAdd = AccessTools.Method("PlanningExtended.UndoRedo.UndoRedoManager:Add");
            if (mUndoAdd != null)
                MpCompat.harmony.Patch(mUndoAdd, prefix: new HarmonyMethod(typeof(PlanningExtendedCust1), nameof(PreIssuerOnlyUiState)));
            var mSetCachedPlan = AccessTools.Method("PlanningExtended.Plans.PlanManager:SetCachedPlanLayout");
            if (mSetCachedPlan != null)
                MpCompat.harmony.Patch(mSetCachedPlan, prefix: new HarmonyMethod(typeof(PlanningExtendedCust1), nameof(PreIssuerOnlyUiState)));

            // V4 P0-5: ColorPickerDesignator has no parameterless ctor and is pure local UI eyedropper ->
            // bypass MP17 DesignatorPatches at Priority.First + 2 so picking works locally without MissingMethodException.
            colorPickerDes = AccessTools.TypeByName("PlanningExtended.Designators.ColorPickerDesignator");
            if (colorPickerDes != null)
            {
                fPickerCallback = AccessTools.Field(colorPickerDes, "_colorPicked");
                fPickerReject = AccessTools.Field(colorPickerDes, "_rejectMessage");
                mPickerGetColor = AccessTools.DeclaredMethod(colorPickerDes, "GetColorDefAt", new[] { typeof(IntVec3) });
                var mPickerSingle = AccessTools.DeclaredMethod(colorPickerDes, "DesignateSingleCell", new[] { typeof(IntVec3) });
                if (mPickerSingle != null && mPickerGetColor != null)
                    MpCompat.harmony.Patch(mPickerSingle, prefix: new HarmonyMethod(typeof(PlanningExtendedCust1), nameof(PreColorPickerLocal)) { priority = Priority.First + 2 });
            }

            // V4 P0-9: PastePlanDesignator reads client-local _selectedPlanLayout, planGrabbingPosition & OverwriteDesignation ->
            // serialize the issuer's resolved PlanLayout primitives + origin + overwrite over a SyncMethod.
            pasteDes = AccessTools.TypeByName("PlanningExtended.Designators.PastePlanDesignator");
            planLayoutT = AccessTools.TypeByName("PlanningExtended.Plans.PlanLayout");
            planCellT = AccessTools.TypeByName("PlanningExtended.Plans.PlanCell");
            planDesigEnumT = AccessTools.TypeByName("PlanningExtended.PlanDesignationType");
            var planUtilsT = AccessTools.TypeByName("PlanningExtended.Plans.PlanLayoutUtilities");
            var planModT = AccessTools.TypeByName("PlanningExtended.PlanningMod");
            if (pasteDes != null && planLayoutT != null && planCellT != null && planDesigEnumT != null && planUtilsT != null && planModT != null)
            {
                fPasteLayout = AccessTools.Field(pasteDes, "_selectedPlanLayout");
                pModSettings = AccessTools.Property(planModT, "Settings");
                var settingsT = pModSettings?.PropertyType;
                pGrabPos = settingsT == null ? null : AccessTools.Property(settingsT, "planGrabbingPosition");
                if (pGrabPos == null && settingsT != null)
                {
                    var fGrab = AccessTools.Field(settingsT, "planGrabbingPosition");
                    fGrabPos = fGrab;
                }
                pLayoutCells = AccessTools.Property(planLayoutT, "Cells");
                pCellPos = AccessTools.Property(planCellT, "Position");
                pCellDesig = AccessTools.Property(planCellT, "Designation");
                pCellColor = AccessTools.Property(planCellT, "Color");
                pCellRot = AccessTools.Property(planCellT, "Rotation");
                pCellVariant = AccessTools.Property(planCellT, "Variant");
                cPlanCell = AccessTools.DeclaredConstructor(planCellT, new[] { typeof(IntVec2), planDesigEnumT, typeof(string), typeof(RotationDirection), typeof(byte) });
                var listPlanCellT = typeof(List<>).MakeGenericType(planCellT);
                cPlanLayoutList = AccessTools.DeclaredConstructor(planLayoutT, new[] { listPlanCellT });
                mGetGrabOffset = AccessTools.Method(planUtilsT, "GetGrabOffset");
                mLayoutDesignate = AccessTools.Method(planUtilsT, "Designate", new[] { typeof(Map), planLayoutT, typeof(IntVec3), typeof(bool) });
                var mPasteSingle = AccessTools.DeclaredMethod(pasteDes, "DesignateSingleCell", new[] { typeof(IntVec3) });
                if (fPasteLayout != null && pLayoutCells != null && cPlanCell != null && cPlanLayoutList != null && mGetGrabOffset != null && mLayoutDesignate != null && mPasteSingle != null)
                {
                    MP.RegisterSyncMethod(typeof(PlanningExtendedCust1), nameof(SyncedPastePlan))
                        .SetContext(SyncContext.CurrentMap);
                    MpCompat.harmony.Patch(mPasteSingle, prefix: new HarmonyMethod(typeof(PlanningExtendedCust1), nameof(PrePastePlanSingleCell)) { priority = Priority.First + 2 });
                }
            }

            Log.Message("[MPCompat - FULL1127 CU] Planning Extended: shape, overwrite, color picker & paste plan sync registered (mouse reads x" + replaced + ")");
        }

        private static FieldInfo fGrabPos;

        private static bool PreOverwriteDesignation(ref bool __result)
        {
            if (replayOverwrite.HasValue)
            {
                __result = replayOverwrite.Value;
                return false;
            }
            return true;
        }

        private static bool PreIssuerOnlyUiState()
        {
            if (MP.IsInMultiplayer && MP.IsExecutingSyncCommand && !MP.IsExecutingSyncCommandIssuedBySelf)
                return false;
            return true;
        }

        private static bool PreColorPickerLocal(Designator __instance, IntVec3 cell)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var colorDef = mPickerGetColor?.Invoke(__instance, new object[] { cell }) as ColorDef;
            if (colorDef != null)
            {
                (fPickerCallback?.GetValue(__instance) as Action<ColorDef>)?.Invoke(colorDef);
                Messages.Message("GrabbedColor".Translate() + ": " + colorDef.LabelCap, MessageTypeDefOf.NeutralEvent, historical: false);
            }
            else
            {
                var rej = fPickerReject?.GetValue(__instance) as string;
                if (!rej.NullOrEmpty())
                    Messages.Message(rej, MessageTypeDefOf.RejectInput, historical: false);
            }
            return false;
        }

        private static bool PrePastePlanSingleCell(Designator __instance, IntVec3 c)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var layout = fPasteLayout?.GetValue(__instance);
            if (layout == null) return false;
            var settings = pModSettings?.GetValue(null);
            object grabPos = pGrabPos != null ? pGrabPos.GetValue(settings) : fGrabPos?.GetValue(settings);
            var grabOffset = grabPos != null ? (IntVec3)mGetGrabOffset.Invoke(null, new[] { layout, grabPos }) : IntVec3.Zero;
            var origin = c - grabOffset;
            bool overwrite = pOverwrite != null && (bool)pOverwrite.GetValue(__instance);

            var posList = new List<IntVec3>();
            var desigList = new List<int>();
            var colorList = new List<string>();
            var rotVarList = new List<int>();
            if (pLayoutCells.GetValue(layout) is IEnumerable cellsEnum)
            {
                foreach (var cellObj in cellsEnum)
                {
                    var p2 = (IntVec2)pCellPos.GetValue(cellObj);
                    posList.Add(new IntVec3(p2.x, 0, p2.z));
                    desigList.Add(Convert.ToInt32(pCellDesig.GetValue(cellObj)));
                    colorList.Add(pCellColor.GetValue(cellObj) as string ?? string.Empty);
                    int rot = Convert.ToInt32(pCellRot.GetValue(cellObj));
                    byte variant = (byte)pCellVariant.GetValue(cellObj);
                    rotVarList.Add((rot << 8) | variant);
                }
            }
            SyncedPastePlan(origin, overwrite, posList.ToArray(), desigList.ToArray(), colorList.ToArray(), rotVarList.ToArray());
            return false;
        }

        public static void SyncedPastePlan(IntVec3 origin, bool overwrite, IntVec3[] positions, int[] desigTypes, string[] colors, int[] rotAndVar)
        {
            var map = Find.CurrentMap;
            if (map == null || positions == null || desigTypes == null || colors == null || rotAndVar == null) return;
            int n = positions.Length;
            if (desigTypes.Length != n || colors.Length != n || rotAndVar.Length != n) return;
            var listObj = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(planCellT), n);
            for (int i = 0; i < n; i++)
            {
                var p2 = new IntVec2(positions[i].x, positions[i].z);
                var dEnum = Enum.ToObject(planDesigEnumT, desigTypes[i]);
                var col = string.IsNullOrEmpty(colors[i]) ? null : colors[i];
                var rot = (RotationDirection)(rotAndVar[i] >> 8);
                byte variant = (byte)(rotAndVar[i] & 0xFF);
                listObj.Add(cPlanCell.Invoke(new object[] { p2, dEnum, col, rot, variant }));
            }
            var layout = cPlanLayoutList.Invoke(new object[] { listObj });
            mLayoutDesignate.Invoke(null, new object[] { map, layout, origin, overwrite });
        }

        public static Vector3 MouseVec()
            => replaying ? new Vector3(replayMouse.x, 0f, replayMouse.z) : UI.MouseMapPosition();

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var mouse = AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition));
            foreach (var ins in instructions)
            {
                if (ins.Calls(mouse))
                {
                    replaced++;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PlanningExtendedCust1), nameof(MouseVec))) { labels = ins.labels, blocks = ins.blocks };
                }
                else yield return ins;
            }
        }

        private static bool Prefix(Designator __instance, IEnumerable<IntVec3> cells)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || replaying) return true;
            var shape = fShape.GetValue(__instance);
            var shapeId = (int)shapeBase.GetProperty("Shape").GetValue(shape);
            var variantObj = shapeBase.GetProperty("SelectedShapeVariant").GetValue(shape);
            var variantId = (int)variantObj.GetType().GetProperty("ShapeVariant").GetValue(variantObj);
            var mouse = new IntVec3(UI.MouseMapPosition());
            bool overwrite = pOverwrite != null ? (bool)pOverwrite.GetValue(__instance) : !(bool)fSkip.GetValue(__instance);
            Replay(__instance.GetType().FullName, new List<IntVec3>(cells), mouse,
                colorDes.IsInstanceOfType(__instance) ? (ColorDef)fColor.GetValue(__instance) : null,
                shapeId, variantId,
                ((bool)fCenter.GetValue(__instance) ? 1 : 0) | ((bool)fSkip.GetValue(__instance) ? 2 : 0) | ((bool)fModifier.GetValue(__instance) ? 4 : 0)
                | (colorDes.IsInstanceOfType(__instance) && (bool)fPick.GetValue(__instance) ? 8 : 0)
                | (overwrite ? 16 : 0));
            return false;
        }

        // Runs on every PC (MP SyncMethod). All arguments come from the PC that issued the command.
        public static void Replay(string designatorType, List<IntVec3> cells, IntVec3 mouse, ColorDef color, int shapeId, int variantId, int flags)
        {
            // flags: 1 centre mode, 2 skip existing, 4 modifier key, 8 colour pick mode, 16 resolved OverwriteDesignation
            bool center = (flags & 1) != 0, skip = (flags & 2) != 0, modifier = (flags & 4) != 0, pick = (flags & 8) != 0, overwrite = (flags & 16) != 0;
            Designator des = FindDesignator(designatorType);
            if (des == null) { Log.Warning("[MPCompat - FULL1127 CU] Planning Extended: designator " + designatorType + " not found"); return; }
            fCenter.SetValue(des, center); fSkip.SetValue(des, skip); fModifier.SetValue(des, modifier);
            if (colorDes.IsInstanceOfType(des)) { fColor.SetValue(des, color); fPick.SetValue(des, pick); }
            var shape = fShape.GetValue(des);
            if ((int)shapeBase.GetProperty("Shape").GetValue(shape) != shapeId)
            {
                mSelectShape.Invoke(des, new object[] { Enum.ToObject(AccessTools.TypeByName("PlanningExtended.Shape"), shapeId) });
                shape = fShape.GetValue(des);
            }
            shapeBase.GetMethod("SelectShapeVariant").Invoke(shape, new object[] { Enum.ToObject(AccessTools.TypeByName("PlanningExtended.ShapeVariant"), variantId) });
            replaying = true; replayMouse = mouse; replayOverwrite = overwrite;
            try { des.DesignateMultiCell(cells); }
            finally { replaying = false; replayOverwrite = null; }
        }

        private static Designator FindDesignator(string typeName)
        {
            foreach (var cat in DefDatabase<DesignationCategoryDef>.AllDefsListForReading)
                foreach (var d in cat.ResolvedAllowedDesignators)
                    if (d.GetType().FullName == typeName) return d;
            return null;
        }
    }
}
