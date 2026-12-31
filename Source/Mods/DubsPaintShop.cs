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
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Dubs Paint Shop] PaintApparelTool patch failed: " + ex);
            }
        });

        private static bool PreCanDesignateApparel(Thing t, ref AcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || paintToolJobmode == null)
                return true;
            __result = (t is Pawn && !paintToolJobmode()) || (t?.def?.apparel != null);
            return false;
        }
    }
}
