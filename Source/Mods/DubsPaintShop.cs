using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Dubs Paint Shop by Dubwise</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1579516669"/>
    [MpCompatFor("dubwise.dubspaintshop")]
    internal class DubsPaintShop
    {
        private static AccessTools.FieldRef<bool> paintToolJobmode;
        private static Type pixelEyedropperType;

        public DubsPaintShop(ModContentPack mod) => LongEventHandler.ExecuteWhenFinished(() =>
        {
            DubsMintMenu.Patch("DubRoss.MP_Util");

            // Vlad List 2 Row 88: Designator_PaintApparelTool.CanDesignateThing reads local Settings.JobMode
            // instead of synced PaintTool.Jobmode during command replay.
            try
            {
                var fJobmode = AccessTools.DeclaredField("DubRoss.PaintTool:Jobmode");
                var mCanDesig = AccessTools.DeclaredMethod("DubRoss.Designator_PaintApparelTool:CanDesignateThing", new[] { typeof(Thing) });
                if (fJobmode != null && mCanDesig != null)
                {
                    paintToolJobmode = AccessTools.StaticFieldRefAccess<bool>(fJobmode);
                    MpCompat.harmony.Patch(mCanDesig, prefix: new HarmonyMethod(typeof(DubsPaintShop), nameof(PreCanDesignateApparel)));
                }

                // V4 P1-5: Designator_EyedropperTool_Pixel reads local screen pixels into Dialog_BobRoss UI;
                // bypass MP17 DesignatorPatches so it runs strictly locally on the clicking client.
                pixelEyedropperType = AccessTools.TypeByName("DubRoss.Designator_EyedropperTool_Pixel");
                var mPixelSingle = pixelEyedropperType == null ? null : AccessTools.DeclaredMethod(pixelEyedropperType, "DesignateSingleCell", new[] { typeof(IntVec3) });
                var mCapture = AccessTools.Method("DubRoss.Dialog_BobRoss:CapturePixel");
                if (mPixelSingle != null && mCapture != null)
                {
                    capturePixelMethod = mCapture;
                    MpCompat.harmony.Patch(mPixelSingle, prefix: new HarmonyMethod(typeof(DubsPaintShop), nameof(PrePixelEyedropperLocal)) { priority = Priority.First + 2 });
                }
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Dubs Paint Shop] PaintApparelTool/Eyedropper patch failed: " + ex);
            }
        });

        private static System.Reflection.MethodInfo capturePixelMethod;

        private static bool PrePixelEyedropperLocal(Designator __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            capturePixelMethod?.Invoke(null, null);
            __instance.Finalize(true);
            return false;
        }

        private static bool PreCanDesignateApparel(Thing t, ref AcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || paintToolJobmode == null)
                return true;
            __result = (t is Pawn && !paintToolJobmode()) || (t?.def?.apparel != null);
            return false;
        }
    }
}
