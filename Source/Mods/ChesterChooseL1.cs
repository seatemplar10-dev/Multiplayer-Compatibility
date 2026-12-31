using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using System;
using System.Collections;
using System.Reflection;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Chester Choose by Ferny. The card deck is a per-client view (UI Rand, PushState isolated); the player's pick is the synced thing.
    /// Design choice: the pick is replayed on every PC as (IncidentDef, points, target map) with default parms, so all PCs fire the same incident.</summary>
    [MpCompatFor("ferny.ChesterChoose")]
    internal class ChesterChooseL1
    {
        static Type stateType, dialogType;
        static FieldInfo executing, fDeckPos;

        public ChesterChooseL1(ModContentPack mod)
        {
            stateType = AccessTools.TypeByName("ChesterChoose.State");
            dialogType = AccessTools.TypeByName("ChesterChoose.Dialog_ChesterCards");
            executing = AccessTools.Field(stateType, "executingEvents");
            fDeckPos = AccessTools.Field(stateType, "deckWindowPosition");
            if (executing == null) throw new Exception("ChesterChoose: State.executingEvents not found");

            // deck generation + dialog header use Rand (and mutate then restore storyteller state) from UI code
            PatchingUtilities.PatchPushPopRand(new MethodBase[]
            {
                AccessTools.Method(stateType, "GenerateRedrawCards"),
                AccessTools.Method(stateType, "GenerateBlindCards"),
                AccessTools.Constructor(dialogType, new[] { typeof(System.Collections.Generic.List<FiringIncident>), typeof(bool), typeof(int), typeof(int), AccessTools.TypeByName("ChesterChoose.CardPool") }),
            });

            MP.RegisterSyncMethod(typeof(ChesterChooseL1), nameof(SyncedFire));
            MpCompat.harmony.Patch(AccessTools.Method(typeof(Storyteller), nameof(Storyteller.TryFire)),
                prefix: new HarmonyMethod(typeof(ChesterChooseL1), nameof(PreTryFire)) { priority = Priority.First });
            if (dialogType != null)
            {
                var mDraw = AccessTools.DeclaredMethod(dialogType, "DoWindowContents");
                if (mDraw != null)
                    MpCompat.harmony.Patch(mDraw, prefix: new HarmonyMethod(typeof(ChesterChooseL1), nameof(PreCardsDraw)) { priority = Priority.First });
            }
            var mExpose = AccessTools.DeclaredMethod(stateType, "ExposeData");
            if (mExpose != null && fDeckPos != null)
                MpCompat.harmony.Patch(mExpose, prefix: new HarmonyMethod(typeof(ChesterChooseL1), nameof(PreExposeResetDeckPos)));
            Log.Message("[MPCompat - FULL1127 L1] ChesterChoose: card pick fire + host-only cards + deck Rand isolation registered");
        }

        static bool PreCardsDraw(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsHosting) return true;
            __instance?.Close(false);
            return false;
        }

        static void PreExposeResetDeckPos()
        {
            if (MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving)
                fDeckPos.SetValue(null, UnityEngine.Vector2.zero);
        }

        static bool PreTryFire(FiringIncident fi, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var set = (IEnumerable)executing.GetValue(null);
            bool fromCard = false;
            foreach (var x in set) if (ReferenceEquals(x, fi)) { fromCard = true; break; }
            if (!fromCard) return true;
            executing.FieldType.GetMethod("Remove").Invoke(set, new object[] { fi });
            SyncedFire(fi.def, fi.parms.points, fi.parms.target as Map);
            __result = true;
            return false;
        }

        static void SyncedFire(IncidentDef def, float points, Map map)
        {
            if (def == null) return;
            IIncidentTarget target = (IIncidentTarget)map ?? Find.World;
            var parms = StorytellerUtility.DefaultParmsNow(def.category, target);
            parms.points = points;
            var fi = new FiringIncident(def, null, parms);
            var set = executing.GetValue(null);
            executing.FieldType.GetMethod("Add").Invoke(set, new object[] { fi });
            Find.Storyteller.TryFire(fi);
        }
    }
}
