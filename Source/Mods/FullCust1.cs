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
        private static Type shapeDes, planDes, colorDes, shapeBase;
        private static FieldInfo fCenter, fSkip, fModifier, fPick, fColor, fShape;
        private static MethodInfo mSelectShape, mCellsSrc;
        [ThreadStatic] private static bool replaying;
        [ThreadStatic] private static IntVec3 replayMouse;
        public static int replaced;

        public PlanningExtendedCust1(ModContentPack mod)
        {
            shapeDes = AccessTools.TypeByName("PlanningExtended.Designators.BaseShapePlanDesignator");
            planDes = AccessTools.TypeByName("PlanningExtended.Designators.BasePlanDesignator");
            colorDes = AccessTools.TypeByName("PlanningExtended.Designators.BaseColorPlanDesignator");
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
            Log.Message("[MPCompat - FULL1127 CU] Planning Extended: designate cells + state synced registered (mouse reads x" + replaced + ")");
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
            Replay(__instance.GetType().FullName, new List<IntVec3>(cells), mouse,
                colorDes.IsInstanceOfType(__instance) ? (ColorDef)fColor.GetValue(__instance) : null,
                shapeId, variantId,
                ((bool)fCenter.GetValue(__instance) ? 1 : 0) | ((bool)fSkip.GetValue(__instance) ? 2 : 0) | ((bool)fModifier.GetValue(__instance) ? 4 : 0)
                | (colorDes.IsInstanceOfType(__instance) && (bool)fPick.GetValue(__instance) ? 8 : 0));
            return false;
        }

        // Runs on every PC (MP SyncMethod). All arguments come from the PC that issued the command.
        public static void Replay(string designatorType, List<IntVec3> cells, IntVec3 mouse, ColorDef color, int shapeId, int variantId, int flags)
        {
            // flags: 1 centre mode, 2 skip existing, 4 modifier key, 8 colour pick mode (fewer than 8 parameters: Harmony's MethodInvoker cannot emit more)
            bool center = (flags & 1) != 0, skip = (flags & 2) != 0, modifier = (flags & 4) != 0, pick = (flags & 8) != 0;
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
            replaying = true; replayMouse = mouse;
            try { des.DesignateMultiCell(cells); }
            finally { replaying = false; }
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
