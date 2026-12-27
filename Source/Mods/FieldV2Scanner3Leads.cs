using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Vlad Scanner 3 load_dice.csv leads:
    /// - ferny.MojaveMask: reset static MojaveMask.State on world clear / load so prior-session storyteller state cannot leak.
    /// - ferny.RominaReady: reset static RominaReady.State on world clear / load.
    /// - emitbreaker.mim.wh40k.core: sort HashSet&lt;Pawn&gt; recipients by thingIDNumber in MapComponent_ColonyAuras.MapComponentTick
    ///   so AddHediff/RemoveHediff runs in deterministic ID order across peers.
    /// </summary>
    [MpCompatFor("ferny.MojaveMask")]
    public class FieldV2Scanner3MojaveMask
    {
        public FieldV2Scanner3MojaveMask(ModContentPack mod)
        {
            if (Wave2ResetUtil.RegisterClearMethod("MojaveMask", "MojaveMask.State", "Clear"))
                Log.Message("[MPCompat - Scanner3] MojaveMask: registered State.Clear reset.");
            else
                Log.Warning("[MPCompat - Scanner3] MojaveMask: MojaveMask.State.Clear not found.");
        }
    }

    [MpCompatFor("ferny.RominaReady")]
    public class FieldV2Scanner3RominaReady
    {
        public FieldV2Scanner3RominaReady(ModContentPack mod)
        {
            if (Wave2ResetUtil.RegisterClearMethod("RominaReady", "RominaReady.State", "Clear"))
                Log.Message("[MPCompat - Scanner3] RominaReady: registered State.Clear reset.");
            else
                Log.Warning("[MPCompat - Scanner3] RominaReady: RominaReady.State.Clear not found.");
        }
    }

    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    public class FieldV2Scanner3MimColonyAuras
    {
        private static AccessTools.FieldRef<object, HashSet<Pawn>> recipientsField;
        private static AccessTools.FieldRef<object, List<Pawn>> pendingField;
        private static FastInvokeHandler reconcileMethod;

        public FieldV2Scanner3MimColonyAuras(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("MIM40kFactions.Colony.MapComponent_ColonyAuras");
            if (t == null)
                return;
            var fRec = AccessTools.DeclaredField(t, "recipients");
            var fPend = AccessTools.DeclaredField(t, "pending");
            var mReconcile = AccessTools.DeclaredMethod(t, "Reconcile", new[] { typeof(Pawn), t, typeof(bool) });
            var mTick = AccessTools.DeclaredMethod(t, "MapComponentTick", Type.EmptyTypes);
            if (fRec == null || fPend == null || mReconcile == null || mTick == null)
            {
                Log.Warning("[MPCompat - Scanner3] MIM MapComponent_ColonyAuras: expected members not found.");
                return;
            }
            recipientsField = AccessTools.FieldRefAccess<HashSet<Pawn>>(t, "recipients");
            pendingField = AccessTools.FieldRefAccess<List<Pawn>>(t, "pending");
            reconcileMethod = MethodInvoker.GetHandler(mReconcile);
            Track2SMF.Patch(mTick, typeof(FieldV2Scanner3MimColonyAuras), prefix: nameof(PreMapComponentTick), label: "MIM MapComponent_ColonyAuras.MapComponentTick");
        }

        private static bool PreMapComponentTick(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || recipientsField == null || pendingField == null || reconcileMethod == null)
                return true;
            var map = __instance.map;
            var recipients = recipientsField(__instance);
            if (map == null || recipients == null || recipients.Count == 0 || (Find.TickManager.TicksGame + map.uniqueID) % 250 != 0)
                return false;

            var pending = pendingField(__instance);
            pending.Clear();
            foreach (var p in recipients)
            {
                if (p != null)
                    pending.Add(p);
            }
            pending.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            try
            {
                for (int i = 0; i < pending.Count; i++)
                {
                    var pawn = pending[i];
                    if (pawn.Map != map || pawn.health?.hediffSet == null)
                        recipients.Remove(pawn);
                    else
                        reconcileMethod(null, pawn, __instance, true);
                }
            }
            finally
            {
                pending.Clear();
            }
            return false;
        }
    }
}
