using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Designator Shapes (merthsoft.designatorshapes / 1235181370)
    //
    // UI Input Bug Fixed Here:
    //   Designator Shapes binds Q / E to RotateLeft() / RotateRight() inside
    //   MapInterface.MapInterfaceOnGUI_AfterMainTabs (UIRoot_Play.cs:36), which
    //   runs BEFORE vanilla Designator_Place.SelectedProcessInput (UIRoot_Play.cs:50)
    //   and calls Event.current.Use() whenever CurrentTool.numRotations != 0.
    //   Because DesignatorManager_Select leaves CurrentTool on CachedTool (e.g.
    //   Rectangle / RectangleFilled, numRotations = 2) even when DrawStyleCategory
    //   is null or a rotatable building is selected, pressing Q / E swallows the
    //   keypress before buildings, blueprints, reinstall, or paste plans can rotate.
    //
    //   Fix: yield Q / E rotation back to RimWorld whenever the selected designator
    //   is placing a rotatable ThingDef OR has no DrawStyleCategory (not a shape
    //   tool). Non-rotatable shape tools (walls, floors, zones, mine) keep normal
    //   Designator Shapes rotation. Pure client-side UI; zero simulation impact.
    // =========================================================================
    [MpCompatFor("merthsoft.designatorshapes")]
    internal class FieldV2DesignatorShapesFix
    {
        private const string Tag = "[MPCompat - DesignatorShapes] ";

        public FieldV2DesignatorShapesFix(ModContentPack mod)
        {
            try
            {
                var self = typeof(FieldV2DesignatorShapesFix);
                var dsType = AccessTools.TypeByName("Merthsoft.DesignatorShapes.DesignatorShapes");
                if (dsType == null)
                {
                    Log.Warning(Tag + "Merthsoft.DesignatorShapes.DesignatorShapes not found; skipped.");
                    return;
                }

                int patched = 0;
                var rotLeft = AccessTools.DeclaredMethod(dsType, "RotateLeft", Type.EmptyTypes);
                if (rotLeft != null && Track2SMF.Patch(rotLeft, self, prefix: nameof(PreAllowShapeRotate),
                    label: "DesignatorShapes.RotateLeft yield Q/E to rotatable designators"))
                    patched++;

                var rotRight = AccessTools.DeclaredMethod(dsType, "RotateRight", Type.EmptyTypes);
                if (rotRight != null && Track2SMF.Patch(rotRight, self, prefix: nameof(PreAllowShapeRotate),
                    label: "DesignatorShapes.RotateRight yield Q/E to rotatable designators"))
                    patched++;

                if (patched == 2)
                    Log.Message(Tag + "Installed 2 Q/E rotation yield patches (buildings/blueprints keep Q/E; shapes keep Q/E on non-rotatable tools).");
                else
                    Log.Warning($"{Tag}Only patched {patched}/2 RotateLeft/RotateRight methods.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreAllowShapeRotate(ref bool __result)
        {
            // When the AuditPackFixes two-way bridge is routing dragging through vanilla DrawStyles,
            // DesignatorShapes is inactive — always yield Q/E back to vanilla rotation & style cycling.
            if (AuditPackFixes.PreferVanillaDrawStyle)
            {
                __result = false;
                return false;
            }

            var des = Find.DesignatorManager?.SelectedDesignator;
            if (des == null)
                return true;

            // Yield Q/E to any rotatable building placement (matches Designator_Place.SelectedProcessInput).
            if (des is Designator_Place place && place.PlacingDef is ThingDef { rotatable: true })
            {
                __result = false;
                return false;
            }

            // Yield Q/E to any designator with no DrawStyleCategory (blueprints, reinstall, paste plans, single-item tools).
            if (des.DrawStyleCategory == null)
            {
                __result = false;
                return false;
            }

            return true;
        }
    }
}
