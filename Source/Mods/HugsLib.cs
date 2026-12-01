using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>HugsLib by UnlimitedHugs</summary>
/// <see href="https://github.com/UnlimitedHugs/RimworldHugsLib"/>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=818773962"/>
[MpCompatFor("UnlimitedHugs.HugsLib")]
public class HugsLib
{
    public HugsLib(ModContentPack mod)
    {
        // Stop HugsLibController.OnMapInitFinalized (e.g. AllowToolController.MapLoaded calling synced SetPriority)
        // symmetrically on both Host and Client whenever MP loads/rejoins or runs in multiplayer.
        PatchingUtilities.CancelCallIfLongEventsAreUnsafe("HugsLib.HugsLibController:OnMapInitFinalized");

        var onMapInitFinalized = AccessTools.Method("HugsLib.HugsLibController:OnMapInitFinalized");
        if (onMapInitFinalized != null)
        {
            MpCompat.harmony.Patch(
                onMapInitFinalized,
                prefix: new HarmonyMethod(typeof(HugsLib), nameof(SuppressInMultiplayer)) { priority = Priority.First });
        }
    }

    private static bool SuppressInMultiplayer() => !MP.IsInMultiplayer;
}