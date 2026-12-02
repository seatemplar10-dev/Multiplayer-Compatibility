using System;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Storytellers Expanded - Oskar Obnoxious (B21/F8: hide in MP picker, revert before sync watch, disable live patch-note Def mutation in MP)</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3360164489"/>
    [MpCompatFor("zal.vseoskarobnoxious")]
    internal class OskarObnoxiousCompat
    {
        private const string LogPrefix = "[MPCompat - OskarObnoxious] ";
        private const string OskarDefName = "VSE_OskarObnoxious";
        private static long lastRejectTicks = -2000;
        private static bool loggedLoadedSaveWarning;

        private struct PickerState
        {
            public StorytellerDef prev;
            public StorytellerDef oskarDef;
            public bool restoreVis;
            public bool oldVis;
        }

        public OskarObnoxiousCompat(ModContentPack mod)
        {
            try
            {
                var me = typeof(OskarObnoxiousCompat);
                var h = MpCompat.harmony;
                int patched = 0;

                // 1) Hide VSE_OskarObnoxious in StorytellerUI picker in MP; Priority.First postfix reverts before MP's MpLast SyncField watch; Finalizer restores listVisible.
                var drawUi = AccessTools.DeclaredMethod(typeof(StorytellerUI), nameof(StorytellerUI.DrawStorytellerSelectionInterface),
                    new[] { typeof(Rect), typeof(StorytellerDef).MakeByRefType(), typeof(DifficultyDef).MakeByRefType(), typeof(Difficulty).MakeByRefType(), typeof(Listing_Standard) });
                if (drawUi != null)
                {
                    h.Patch(drawUi,
                        prefix: new HarmonyMethod(me, nameof(PreDrawStorytellerPicker)),
                        postfix: new HarmonyMethod(me, nameof(PostDrawStorytellerPicker)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(me, nameof(FinDrawStorytellerPicker)));
                    patched++;
                }

                // 2) Defense-in-depth on direct Storyteller.Notify_DefChanged in MP.
                var notifyDefChanged = AccessTools.DeclaredMethod(typeof(Storyteller), nameof(Storyteller.Notify_DefChanged));
                if (notifyDefChanged != null)
                {
                    h.Patch(notifyDefChanged, prefix: new HarmonyMethod(me, nameof(PreNotifyDefChanged)));
                    patched++;
                }

                // 3) Disable OskarObnoxious.GameComponent_PatchNotes live Def mutation in MP (virtual GameComponentTick/LoadedGame + static InitiatePatchNotes).
                //    Note: GameComponent_PatchNotes ctor already calls DefValueTracker.RestoreOriginalValues(), so LoadedGame prefix simply skips ResetPatchNoteValues().
                var gcType = AccessTools.TypeByName("OskarObnoxious.GameComponent_PatchNotes");
                if (gcType != null)
                {
                    var mTick = AccessTools.DeclaredMethod(gcType, "GameComponentTick");
                    if (mTick != null)
                    {
                        h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(SkipInMp)));
                        patched++;
                    }

                    var mLoaded = AccessTools.DeclaredMethod(gcType, "LoadedGame");
                    if (mLoaded != null)
                    {
                        h.Patch(mLoaded, prefix: new HarmonyMethod(me, nameof(PreLoadedGame)));
                        patched++;
                    }

                    var mInit = AccessTools.DeclaredMethod(gcType, "InitiatePatchNotes");
                    if (mInit != null)
                    {
                        h.Patch(mInit, prefix: new HarmonyMethod(me, nameof(SkipInMp)));
                        patched++;
                    }
                }

                Log.Message(LogPrefix + $"Installed {patched}/5 MP safety guards (picker hide/revert + GameComponent_PatchNotes MP disable).");
            }
            catch (Exception e)
            {
                Log.Error(LogPrefix + "init failed: " + e);
            }
        }

        private static void RejectOnce(string msg)
        {
            if (Environment.TickCount64 - lastRejectTicks < 1500) return;
            lastRejectTicks = Environment.TickCount64;
            Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
        }

        private static void PreDrawStorytellerPicker(ref StorytellerDef chosenStoryteller, out PickerState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;

            __state.prev = chosenStoryteller;
            var oskar = DefDatabase<StorytellerDef>.GetNamedSilentFail(OskarDefName);
            if (oskar != null)
            {
                __state.oskarDef = oskar;
                __state.oldVis = oskar.listVisible;
                __state.restoreVis = true;
                oskar.listVisible = false;
            }
        }

        private static void PostDrawStorytellerPicker(ref StorytellerDef chosenStoryteller, PickerState __state)
        {
            if (!MP.IsInMultiplayer) return;
            if (chosenStoryteller != null && chosenStoryteller.defName == OskarDefName)
            {
                chosenStoryteller = (__state.prev != null && __state.prev.defName != OskarDefName)
                    ? __state.prev
                    : StorytellerDefOf.Cassandra;
                RejectOnce("Oskar Obnoxious is disabled in Multiplayer to prevent live Def-mutation desyncs.");
            }
        }

        private static void FinDrawStorytellerPicker(PickerState __state)
        {
            if (__state.restoreVis && __state.oskarDef != null)
                __state.oskarDef.listVisible = __state.oldVis;
        }

        private static void PreNotifyDefChanged(Storyteller __instance)
        {
            if (!MP.IsInMultiplayer || __instance?.def == null) return;
            if (__instance.def.defName == OskarDefName)
            {
                __instance.def = StorytellerDefOf.Cassandra;
                Log.Warning(LogPrefix + "Blocked VSE_OskarObnoxious selection in Multiplayer; reverted to Cassandra.");
                RejectOnce("Oskar Obnoxious is disabled in Multiplayer; reverted to Cassandra.");
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool PreLoadedGame()
        {
            if (!MP.IsInMultiplayer) return true;
            if (!loggedLoadedSaveWarning && Find.Storyteller?.def?.defName == OskarDefName)
            {
                loggedLoadedSaveWarning = true;
                Log.Warning(LogPrefix + "Loaded save uses VSE_OskarObnoxious in Multiplayer; patch-note Def mutations are disabled.");
            }
            return false;
        }
    }
}
