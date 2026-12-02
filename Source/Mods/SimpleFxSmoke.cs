using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Simple FX: Smoke by Owlchemist</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3261314247"/>
    /// <remarks>
    /// Row 590 (Desync #2 197551): Flecker.CompFlecker.ThrowFleck is camera-gated and draws Verse.Rand on the
    /// viewing PC only. Uses a Prefix/Finalizer pair (not PatchPushPopRand's Prefix/Postfix) so Rand.stateStack
    /// cannot leak if ThrowFleck throws.
    /// </remarks>
    [MpCompatFor("Owlchemist.SimpleFX.Smoke2")]
    internal class SimpleFxSmoke
    {
        public SimpleFxSmoke(ModContentPack mod)
        {
            try
            {
                var target = AccessTools.DeclaredMethod("Flecker.CompFlecker:ThrowFleck");
                if (target == null)
                {
                    Log.Warning("[MPCompat - SimpleFX Smoke] row 590: Flecker.CompFlecker:ThrowFleck not found; Rand guard not installed.");
                    return;
                }

                MpCompat.harmony.Patch(
                    target,
                    prefix: new HarmonyMethod(typeof(SimpleFxSmoke), nameof(PreThrowFleck)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(SimpleFxSmoke), nameof(FinThrowFleck)) { priority = Priority.Last });
            }
            catch (Exception e)
            {
                Log.Error($"[MPCompat - SimpleFX Smoke] row 590: failed to install ThrowFleck Rand guard: {e}");
            }
        }

        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        private static void PreThrowFleck(ref bool __state)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(590))
                return;

            Rand.PushState();
            __state = true;
        }

        [HarmonyFinalizer, HarmonyPriority(Priority.Last)]
        private static void FinThrowFleck(bool __state)
        {
            if (__state)
                Rand.PopState();
        }
    }
}
