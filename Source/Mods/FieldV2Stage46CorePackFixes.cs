using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Shared Wave 3A Utilities (used by both CorePackFixes & GiantsFixes)
    // =========================================================================
    internal static class Wave3aUtil
    {
        private static readonly MethodInfo MGetCameraDriver = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CameraDriver));
        private static readonly FieldInfo FCameraShaker = AccessTools.Field(typeof(CameraDriver), nameof(CameraDriver.shaker));
        private static readonly MethodInfo MDoShake = AccessTools.Method(typeof(CameraShaker), nameof(CameraShaker.DoShake), new[] { typeof(float) });
        private static readonly MethodInfo MSafeGetShaker = AccessTools.Method(typeof(Wave3aUtil), nameof(SafeGetShaker));
        private static readonly MethodInfo MSafeDoShake = AccessTools.Method(typeof(Wave3aUtil), nameof(SafeDoShake));
        private static readonly MethodInfo MRunQueueActionInMp = AccessTools.Method(typeof(Wave3aUtil), nameof(RunQueueActionInMp));
        private static readonly MethodInfo MRunExecWhenFinishedInMp = AccessTools.Method(typeof(Wave3aUtil), nameof(RunExecWhenFinishedInMp));

        internal static bool InMpUi()
            => MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand;

        internal static CameraShaker SafeGetShaker()
            => Find.CameraDriver?.shaker;

        internal static void SafeDoShake(CameraShaker shaker, float mag)
            => shaker?.DoShake(mag);

        /// <summary>
        /// Replaces `Find.CameraDriver.shaker.DoShake(mag)` with null-safe calls so headless / Arbiter peers never NRE.
        /// </summary>
        internal static IEnumerable<CodeInstruction> TranspileNullSafeCameraShake(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            for (int i = 0; i < list.Count; i++)
            {
                if (i + 1 < list.Count
                    && MGetCameraDriver != null && FCameraShaker != null
                    && list[i].Calls(MGetCameraDriver)
                    && list[i + 1].opcode == OpCodes.Ldfld && ReferenceEquals(list[i + 1].operand, FCameraShaker))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MSafeGetShaker;
                    list[i + 1].opcode = OpCodes.Nop;
                    list[i + 1].operand = null;
                }
                else if (MDoShake != null && list[i].Calls(MDoShake))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MSafeDoShake;
                }
            }
            return list;
        }

        internal static bool PatchNullSafeCameraShake(MethodBase target, string label)
            => Track2SMF.Patch(target, typeof(Wave3aUtil), transpiler: nameof(TranspileNullSafeCameraShake), label: label);

        internal static void RunQueueActionInMp(Action action, string textKey, bool doAsynchronously, Action<Exception> exceptionHandler, bool showExtraUIInfo, bool forceHideUI, Action callback)
        {
            if (MP.IsInMultiplayer)
            {
                try { action?.Invoke(); }
                catch (Exception ex)
                {
                    if (exceptionHandler != null) exceptionHandler(ex);
                    else Log.Error("[MPCompat - Wave3A] Sync inline LongEvent failed: " + ex);
                }
                callback?.Invoke();
                return;
            }
            LongEventHandler.QueueLongEvent(action, textKey, doAsynchronously, exceptionHandler, showExtraUIInfo, forceHideUI, callback);
        }

        internal static void RunExecWhenFinishedInMp(Action action)
        {
            if (MP.IsInMultiplayer)
            {
                action?.Invoke();
                return;
            }
            LongEventHandler.ExecuteWhenFinished(action);
        }

        /// <summary>
        /// Replaces `LongEventHandler.QueueLongEvent(Action, ...)` with inline execution in MP.
        /// Supports both 4-arg and 7-arg overloads.
        /// </summary>
        internal static IEnumerable<CodeInstruction> TranspileInlineQueueLongEvent(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt)
                    && ci.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(LongEventHandler)
                    && mi.Name == nameof(LongEventHandler.QueueLongEvent))
                {
                    var ps = mi.GetParameters();
                    if (ps.Length == 7 && ps[0].ParameterType == typeof(Action))
                    {
                        ci.opcode = OpCodes.Call;
                        ci.operand = MRunQueueActionInMp;
                    }
                    else if (ps.Length == 4 && ps[0].ParameterType == typeof(Action))
                    {
                        ci.opcode = OpCodes.Call;
                        ci.operand = AccessTools.Method(typeof(Wave3aUtil), nameof(RunQueueAction4InMp));
                    }
                }
                yield return ci;
            }
        }

        internal static void RunQueueAction4InMp(Action action, string textKey, bool doAsynchronously, Action<Exception> exceptionHandler)
            => RunQueueActionInMp(action, textKey, doAsynchronously, exceptionHandler, true, false, null);

        internal static IEnumerable<CodeInstruction> TranspileInlineExecuteWhenFinished(IEnumerable<CodeInstruction> instructions)
        {
            var mExec = AccessTools.Method(typeof(LongEventHandler), nameof(LongEventHandler.ExecuteWhenFinished), new[] { typeof(Action) });
            foreach (var ci in instructions)
            {
                if (mExec != null && ci.Calls(mExec))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MRunExecWhenFinishedInMp;
                }
                yield return ci;
            }
        }

        internal static Pawn FindPawnByThingId(int thingId)
        {
            if (thingId < 0) return null;
            var all = PawnsFinder.All_AliveOrDead;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    var p = all[i];
                    if (p != null && p.thingIDNumber == thingId)
                        return p;
                }
            }
            var world = Find.WorldPawns?.AllPawnsAliveOrDead;
            if (world != null)
            {
                for (int i = 0; i < world.Count; i++)
                {
                    var p = world[i];
                    if (p != null && p.thingIDNumber == thingId)
                        return p;
                }
            }
            return null;
        }

        internal static List<DictionaryEntry> SnapshotDict(IDictionary dict)
        {
            if (dict == null) return null;
            var snap = new List<DictionaryEntry>(dict.Count);
            foreach (DictionaryEntry de in dict)
                snap.Add(de);
            return snap;
        }

        internal static void RestoreDict(IDictionary dict, List<DictionaryEntry> snap)
        {
            if (dict == null || snap == null) return;
            dict.Clear();
            for (int i = 0; i < snap.Count; i++)
                dict[snap[i].Key] = snap[i].Value;
        }

        internal static Caravan FindCaravanById(int caravanId)
        {
            var caravans = Find.WorldObjects?.Caravans;
            if (caravans == null) return null;
            for (int i = 0; i < caravans.Count; i++)
            {
                if (caravans[i] != null && caravans[i].ID == caravanId)
                    return caravans[i];
            }
            return null;
        }

        internal static Faction FindFactionByLoadId(int loadId)
        {
            var facs = Find.FactionManager?.AllFactionsListForReading;
            if (facs == null) return null;
            for (int i = 0; i < facs.Count; i++)
            {
                if (facs[i] != null && facs[i].loadID == loadId)
                    return facs[i];
            }
            return null;
        }

        internal static ThingComp FindCompOfType(Thing thing, Type compType)
        {
            if (thing is not ThingWithComps twc || compType == null) return null;
            var comps = twc.AllComps;
            if (comps == null) return null;
            for (int i = 0; i < comps.Count; i++)
            {
                if (compType.IsInstanceOfType(comps[i]))
                    return comps[i];
            }
            return null;
        }
    }

    // =========================================================================
    // 1. asunib.theseareourlands (TheseAreOurLands.dll)
    // =========================================================================
    [MpCompatFor("asunib.theseareourlands")]
    internal class FieldV2Wave3aTaol
    {
        private const string Tag = "[MPCompat - Wave3A TAOL] ";

        private sealed class DeserterDialogEntry
        {
            public Game game;
            public int caravanId;
            public int seq;
            public object closure;
            public bool resolved;
        }

        private static readonly List<DeserterDialogEntry> deserterEntries = new List<DeserterDialogEntry>();
        private static int nextDeserterSeq;
        private static readonly Dictionary<long, int> resolvedTollTick = new Dictionary<long, int>();

        private static MethodInfo mDeserterAccept, mDeserterReject;
        private static FieldInfo fDeserterCaravan, fDeserterFaction, fDeserterPawn;

        private static MethodInfo mTollPay, mTollRefuse, mTollLeave, mTollClosedTurnBack, mTollClosedForce;
        private static FieldInfo fTollCaravan, fTollFaction, fTollToll, fTollSpeaker;
        private static FieldInfo fClosedCaravan, fClosedFaction;
        private static MethodInfo mTollRollCaravan, mTollTurnBack, mClaimTakeSilver, mClaimSilver, mClaimHostile, mClaimFire;
        private static MethodInfo mPassageGrant, mPassageHas, mPassagePrice, mWaveThrough;
        private static FieldInfo fDefRefusedToll, fDefClaimAmbush;

        private sealed class TaolExposeScratch
        {
            public List<int> lastOwnerKeys;
            public List<int> lastOwnerFacIds;
            public List<int> wavedKeys;
            public List<int> wavedFacIds;
        }

        private static readonly ConditionalWeakTable<object, TaolExposeScratch> taolExposeTable = new ConditionalWeakTable<object, TaolExposeScratch>();

        private static Type tollStopType, borderBattleType, joinBattleArrivalType;
        private static FieldInfo fTollStopCaptain, fBattleStarted, fBattleSide, fBattleOpponent, fBattleFirst, fBattleSecond;
        private static FieldInfo fJoinBattleBattle, fJoinBattleSide;
        private static MethodInfo mTollStopOf, mTollStopBegin, mBattleJoinable, mBattleStart;
        private static FieldInfo fBuyPassageCaravan, fBuyPassageFaction;

        private static FieldInfo fTeLastOwner, fTeWavedThrough, fTerritoryRefused;
        private static FieldInfo fTerritoryInstance;

        public FieldV2Wave3aTaol(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aTaol);
            var h = MpCompat.harmony;

            // 1. IncidentWorker_Deserter dialog sync (idempotent, handles unspawned freshly generated pawn)
            try
            {
                var desT = AccessTools.TypeByName("TheseAreOurLands.IncidentWorker_Deserter");
                if (desT != null)
                {
                    mDeserterAccept = MpMethodUtil.GetLambda(desT, "TryExecuteWorker", lambdaOrdinal: 0);
                    mDeserterReject = MpMethodUtil.GetLambda(desT, "TryExecuteWorker", lambdaOrdinal: 1);
                    if (mDeserterAccept != null && mDeserterReject != null)
                    {
                        var dc = mDeserterAccept.DeclaringType;
                        fDeserterCaravan = AccessTools.Field(dc, "caravan");
                        fDeserterFaction = AccessTools.Field(dc, "faction");
                        fDeserterPawn = AccessTools.Field(dc, "pawn");
                        MP.RegisterSyncMethod(me, nameof(SyncDeserterChoice));
                        h.Patch(mDeserterAccept, prefix: new HarmonyMethod(me, nameof(PreDeserterAccept)));
                        h.Patch(mDeserterReject, prefix: new HarmonyMethod(me, nameof(PreDeserterReject)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Deserter dialog sync failed: " + ex); }

            // 2. IncidentWorker_TollBooth dialog sync
            try
            {
                var tollT = AccessTools.TypeByName("TheseAreOurLands.IncidentWorker_TollBooth");
                var claimT = AccessTools.TypeByName("TheseAreOurLands.ClaimUtility");
                var passT = AccessTools.TypeByName("TheseAreOurLands.Passage");
                var teT = AccessTools.TypeByName("TheseAreOurLands.TerritoryEvents");
                var defOfT = AccessTools.TypeByName("TheseAreOurLands.TAOLDefOf");

                mClaimTakeSilver = claimT == null ? null : AccessTools.DeclaredMethod(claimT, "TakeSilver");
                mClaimSilver = claimT == null ? null : AccessTools.DeclaredMethod(claimT, "Silver");
                mClaimHostile = claimT == null ? null : AccessTools.DeclaredMethod(claimT, "Hostile");
                mClaimFire = claimT == null ? null : AccessTools.DeclaredMethod(claimT, "Fire");
                mPassageGrant = passT == null ? null : AccessTools.DeclaredMethod(passT, "Grant");
                mPassageHas = passT == null ? null : AccessTools.DeclaredMethod(passT, "Has");
                mPassagePrice = passT == null ? null : AccessTools.DeclaredMethod(passT, "Price");
                mWaveThrough = teT == null ? null : AccessTools.DeclaredMethod(teT, "WaveThrough");
                fDefRefusedToll = defOfT == null ? null : AccessTools.Field(defOfT, "TAOL_RefusedToll");
                fDefClaimAmbush = defOfT == null ? null : AccessTools.Field(defOfT, "TAOL_ClaimAmbush");

                if (tollT != null)
                {
                    mTollRollCaravan = AccessTools.DeclaredMethod(tollT, "Roll", new[] { typeof(Caravan), typeof(Faction), typeof(Pawn) });
                    mTollTurnBack = AccessTools.DeclaredMethod(tollT, "TurnBack", new[] { typeof(Caravan), typeof(Faction) });
                    mTollPay = MpMethodUtil.GetLambda(tollT, "TryExecuteWorker", lambdaOrdinal: 0);
                    mTollRefuse = MpMethodUtil.GetLambda(tollT, "TryExecuteWorker", lambdaOrdinal: 1);
                    mTollLeave = MpMethodUtil.GetLambda(tollT, "TryExecuteWorker", lambdaOrdinal: 3);
                    mTollClosedTurnBack = MpMethodUtil.GetLambda(tollT, "Closed", lambdaOrdinal: 0);
                    mTollClosedForce = MpMethodUtil.GetLambda(tollT, "Closed", lambdaOrdinal: 1);

                    if (mTollPay != null && mTollRefuse != null && mTollLeave != null && mTollClosedTurnBack != null && mTollClosedForce != null)
                    {
                        var dcMain = mTollPay.DeclaringType;
                        fTollCaravan = AccessTools.Field(dcMain, "caravan");
                        fTollFaction = AccessTools.Field(dcMain, "faction");
                        fTollToll = AccessTools.Field(dcMain, "toll");
                        fTollSpeaker = AccessTools.Field(dcMain, "speaker");
                        var dcClosed = mTollClosedTurnBack.DeclaringType;
                        fClosedCaravan = AccessTools.Field(dcClosed, "caravan");
                        fClosedFaction = AccessTools.Field(dcClosed, "faction");

                        MP.RegisterSyncMethod(me, nameof(SyncTollBoothChoice));
                        h.Patch(mTollPay, prefix: new HarmonyMethod(me, nameof(PreTollPay)));
                        h.Patch(mTollRefuse, prefix: new HarmonyMethod(me, nameof(PreTollRefuse)));
                        h.Patch(mTollLeave, prefix: new HarmonyMethod(me, nameof(PreTollLeave)));
                        h.Patch(mTollClosedTurnBack, prefix: new HarmonyMethod(me, nameof(PreTollClosedTurnBack)));
                        h.Patch(mTollClosedForce, prefix: new HarmonyMethod(me, nameof(PreTollClosedForce)));
                        patched++;
                    }
                }

                // Hook Dialog_NodeTreeWithFactionInfo ctor once to register both Deserter and TollBooth dialogs and disarm linkLateBind on Refuse
                foreach (var ctor in AccessTools.GetDeclaredConstructors(typeof(Dialog_NodeTreeWithFactionInfo)))
                {
                    if (!ctor.IsStatic && ctor.GetParameters().Length > 0 && ctor.GetParameters()[0].ParameterType == typeof(DiaNode))
                    {
                        h.Patch(ctor, postfix: new HarmonyMethod(me, nameof(PostTaolNodeTreeCtor)));
                        patched++;
                        break;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "TollBooth dialog sync failed: " + ex); }

            // 3. TollStopUtility.Begin(TollStop, Pawn, string) -> pass captain thingIDNumber
            try
            {
                var utilT = AccessTools.TypeByName("TheseAreOurLands.TollStopUtility");
                tollStopType = AccessTools.TypeByName("TheseAreOurLands.TollStop");
                fTollStopCaptain = tollStopType == null ? null : AccessTools.Field(tollStopType, "captain");
                mTollStopOf = utilT == null ? null : AccessTools.DeclaredMethod(utilT, "Of", new[] { typeof(Pawn) });
                mTollStopBegin = utilT == null ? null : AccessTools.DeclaredMethod(utilT, "Begin");
                if (mTollStopBegin != null && mTollStopOf != null && fTollStopCaptain != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncTollStopBegin));
                    h.Patch(mTollStopBegin, prefix: new HarmonyMethod(me, nameof(PreTollStopBegin)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "TollStopUtility.Begin sync failed: " + ex); }

            // 4. BorderBattle.Join (sync + inline Start without QueueLongEvent) + CaravanArrivalAction_JoinBattle SyncWorker
            try
            {
                borderBattleType = AccessTools.TypeByName("TheseAreOurLands.BorderBattle");
                if (borderBattleType != null)
                {
                    fBattleStarted = AccessTools.Field(borderBattleType, "started");
                    fBattleSide = AccessTools.Field(borderBattleType, "side");
                    fBattleOpponent = AccessTools.Field(borderBattleType, "opponent");
                    fBattleFirst = AccessTools.Field(borderBattleType, "first");
                    fBattleSecond = AccessTools.Field(borderBattleType, "second");
                    mBattleJoinable = AccessTools.DeclaredMethod(borderBattleType, "Joinable", new[] { typeof(Faction) });
                    mBattleStart = AccessTools.DeclaredMethod(borderBattleType, "Start", new[] { typeof(Caravan) });
                    var mJoin = AccessTools.DeclaredMethod(borderBattleType, "Join", new[] { typeof(Caravan), typeof(Faction) });
                    if (mJoin != null && mBattleStart != null && fBattleStarted != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncBorderBattleJoin));
                        h.Patch(mJoin, prefix: new HarmonyMethod(me, nameof(PreBorderBattleJoin)) { priority = Priority.First });
                        patched++;
                    }
                }
                joinBattleArrivalType = AccessTools.TypeByName("TheseAreOurLands.CaravanArrivalAction_JoinBattle");
                if (joinBattleArrivalType != null)
                {
                    fJoinBattleBattle = AccessTools.Field(joinBattleArrivalType, "battle");
                    fJoinBattleSide = AccessTools.Field(joinBattleArrivalType, "side");
                    if (fJoinBattleBattle != null && fJoinBattleSide != null)
                    {
                        MP.RegisterSyncWorker<CaravanArrivalAction>(SyncCaravanArrivalJoinBattle, joinBattleArrivalType, shouldConstruct: true);
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "BorderBattle sync failed: " + ex); }

            // 5. AvoidTerritories.Set + Patch_Settlement_GetCaravanGizmos Buy Passage
            try
            {
                var avoidT = AccessTools.TypeByName("TheseAreOurLands.AvoidTerritories");
                var mAvoidSet = avoidT == null ? null : AccessTools.DeclaredMethod(avoidT, "Set", new[] { typeof(Caravan), typeof(bool) });
                if (mAvoidSet != null)
                {
                    MP.RegisterSyncMethod(mAvoidSet);
                    patched++;
                }

                var buyPatchT = AccessTools.TypeByName("TheseAreOurLands.Patch_Settlement_GetCaravanGizmos");
                if (buyPatchT != null)
                {
                    var buyLm = MpMethodUtil.GetLambda(buyPatchT, "Appended", lambdaOrdinal: 0);
                    if (buyLm != null)
                    {
                        fBuyPassageCaravan = AccessTools.Field(buyLm.DeclaringType, "caravan");
                        fBuyPassageFaction = AccessTools.Field(buyLm.DeclaringType, "faction");
                        MP.RegisterSyncMethod(me, nameof(SyncBuyPassage));
                        h.Patch(buyLm, prefix: new HarmonyMethod(me, nameof(PreBuyPassage)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "AvoidTerritories / BuyPassage sync failed: " + ex); }

            // 6. Save-time prunes (Passage, AvoidTerritories), TerritoryEvents.ExposeData, Territory.Eligible Time.frameCount
            try
            {
                if (FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod("TheseAreOurLands.Passage:ExposeData", Type.EmptyTypes), "TAOL Passage.ExposeData"))
                    patched++;
                if (FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod("TheseAreOurLands.AvoidTerritories:ExposeData", Type.EmptyTypes), "TAOL AvoidTerritories.ExposeData"))
                    patched++;

                var teT = AccessTools.TypeByName("TheseAreOurLands.TerritoryEvents");
                if (teT != null)
                {
                    fTeLastOwner = AccessTools.DeclaredField(teT, "lastOwner");
                    fTeWavedThrough = AccessTools.DeclaredField(teT, "wavedThrough");
                    var mTeExpose = AccessTools.DeclaredMethod(teT, "ExposeData", Type.EmptyTypes);
                    if (mTeExpose != null && fTeLastOwner != null && fTeWavedThrough != null)
                    {
                        h.Patch(mTeExpose, postfix: new HarmonyMethod(me, nameof(PostTerritoryEventsExposeData)));
                        patched++;
                    }
                }

                var terrT = AccessTools.TypeByName("TheseAreOurLands.Territory");
                if (terrT != null)
                {
                    fTerritoryInstance = AccessTools.Field(terrT, "Instance");
                    fTerritoryRefused = AccessTools.DeclaredField(terrT, "refused");
                    var mEligible = AccessTools.DeclaredMethod(terrT, "Eligible", new[] { typeof(PlanetLayer) });
                    if (mEligible != null)
                    {
                        h.Patch(mEligible, transpiler: new HarmonyMethod(me, nameof(TranspileFrameCountToTicks)));
                        patched++;
                    }
                }

                Track2SMF.RegisterReset(() =>
                {
                    deserterEntries.Clear();
                    nextDeserterSeq = 0;
                    resolvedTollTick.Clear();
                    try
                    {
                        var inst = fTerritoryInstance?.GetValue(null);
                        if (inst != null) Track2SMF.ClearFieldCollection(fTerritoryRefused, inst);
                    }
                    catch { }
                });
            }
            catch (Exception ex) { Log.Error(Tag + "Save-prune / TerritoryEvents / Territory.Eligible failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static void PostTaolNodeTreeCtor(Dialog_NodeTreeWithFactionInfo __instance, DiaNode __0)
        {
            if (!MP.IsInMultiplayer || __0?.options == null) return;
            var game = Current.Game;
            for (int i = 0; i < __0.options.Count; i++)
            {
                var opt = __0.options[i];
                var act = opt?.action;
                if (act == null) continue;

                if (mDeserterAccept != null && act.Method == mDeserterAccept && act.Target != null)
                {
                    deserterEntries.RemoveAll(e => !ReferenceEquals(e.game, game) || e.resolved);
                    if (!deserterEntries.Exists(e => ReferenceEquals(e.closure, act.Target)))
                    {
                        var c = fDeserterCaravan?.GetValue(act.Target) as Caravan;
                        int cid = c?.ID ?? -1;
                        int seq = ++nextDeserterSeq;
                        deserterEntries.Add(new DeserterDialogEntry { game = game, caravanId = cid, seq = seq, closure = act.Target });
                        if (deserterEntries.Count > 64) deserterEntries.RemoveAt(0);
                    }
                    break;
                }

                if (mTollPay != null && act.Method == mTollPay && act.Target != null)
                {
                    // Disarm linkLateBind on Refuse option so clicking Refuse does not open an unsynced local ResultNode
                    for (int j = 0; j < __0.options.Count; j++)
                    {
                        if (__0.options[j]?.action?.Method == mTollRefuse)
                        {
                            __0.options[j].linkLateBind = null;
                            __0.options[j].resolveTree = true;
                        }
                    }
                    break;
                }
            }
        }

        private static bool PreDeserterAccept(object __instance) => OnDeserterClick(__instance, true);
        private static bool PreDeserterReject(object __instance) => OnDeserterClick(__instance, false);

        private static bool OnDeserterClick(object closure, bool accept)
        {
            if (!Wave3aUtil.InMpUi() || closure == null) return true;
            var entry = deserterEntries.Find(e => ReferenceEquals(e.closure, closure) && ReferenceEquals(e.game, Current.Game));
            if (entry == null) return false;
            if (!entry.resolved) SyncDeserterChoice(entry.caravanId, entry.seq, accept);
            return false;
        }

        private static void SyncDeserterChoice(int caravanId, int seq, bool accept)
        {
            var entry = deserterEntries.Find(e => e.caravanId == caravanId && e.seq == seq && ReferenceEquals(e.game, Current.Game));
            if (entry == null || entry.resolved || entry.closure == null) return;
            entry.resolved = true;
            deserterEntries.Remove(entry);

            var caravan = fDeserterCaravan?.GetValue(entry.closure) as Caravan;
            var pawn = fDeserterPawn?.GetValue(entry.closure) as Pawn;
            if (caravan != null && !caravan.Destroyed && pawn != null && !pawn.Destroyed)
            {
                bool pushed = FieldV2NewModsUtil.TryPushOwner(caravan.Faction, null, out var pm);
                try { (accept ? mDeserterAccept : mDeserterReject).Invoke(entry.closure, null); }
                finally { FieldV2NewModsUtil.SafePop(pushed, pm); }
            }
            CloseMatchingNodeTrees(entry.closure);
        }

        private static bool PreTollPay(object __instance) => OnTollClick(__instance, 0);
        private static bool PreTollRefuse(object __instance) => OnTollClick(__instance, 1);
        private static bool PreTollLeave(object __instance) => OnTollClick(__instance, 2);
        private static bool PreTollClosedTurnBack(object __instance) => OnTollClick(__instance, 3);
        private static bool PreTollClosedForce(object __instance) => OnTollClick(__instance, 4);

        private static bool OnTollClick(object closure, int actionKind)
        {
            if (!Wave3aUtil.InMpUi() || closure == null) return true;
            bool closedMode = actionKind >= 3;
            var caravan = (closedMode ? fClosedCaravan : fTollCaravan)?.GetValue(closure) as Caravan;
            var faction = (closedMode ? fClosedFaction : fTollFaction)?.GetValue(closure) as Faction;
            if (caravan == null || faction == null) return false;
            int toll = (!closedMode && fTollToll != null) ? (int)fTollToll.GetValue(closure) : 0;
            var speaker = !closedMode ? (fTollSpeaker?.GetValue(closure) as Pawn) : null;
            SyncTollBoothChoice(caravan, faction, toll, speaker, actionKind);
            return false;
        }

        private static void SyncTollBoothChoice(Caravan caravan, Faction faction, int toll, Pawn speaker, int actionKind)
        {
            if (caravan != null && !caravan.Destroyed && faction != null)
            {
                long tollKey = ((long)caravan.ID << 32) | (uint)faction.loadID;
                int now = Find.TickManager?.TicksGame ?? 0;
                if (resolvedTollTick.TryGetValue(tollKey, out int lastTick) && now >= lastTick && now - lastTick <= 60)
                {
                    CloseMatchingTollTrees(caravan, faction);
                    return;
                }
                resolvedTollTick[tollKey] = now;

                bool pushed = FieldV2NewModsUtil.TryPushOwner(caravan.Faction, null, out var pm);
                try
                {
                    if (actionKind == 0)
                    {
                        if (mPassageHas == null || !(bool)mPassageHas.Invoke(null, new object[] { faction }))
                        {
                            int price = toll > 0 ? toll : (mPassagePrice != null ? (int)mPassagePrice.Invoke(null, new object[] { faction }) : 0);
                            int have = mClaimSilver != null ? (int)mClaimSilver.Invoke(null, new object[] { caravan }) : 0;
                            if (have >= price)
                            {
                                mClaimTakeSilver?.Invoke(null, new object[] { caravan, price });
                                mPassageGrant?.Invoke(null, new object[] { faction });
                            }
                        }
                    }
                    else if (actionKind == 1)
                    {
                        var outcomeObj = mTollRollCaravan?.Invoke(null, new object[] { caravan, faction, speaker });
                        int outcomeInt = outcomeObj != null ? Convert.ToInt32(outcomeObj) : 0;
                        if (outcomeInt == 0) // BackDown
                        {
                            mWaveThrough?.Invoke(null, new object[] { caravan, faction });
                            Messages.Message("TAOL_Toll_BackDown".Translate(caravan.Name.Named("CARAVAN")), caravan, MessageTypeDefOf.NeutralEvent, historical: false);
                        }
                        else if (outcomeInt == 1) // Grudge
                        {
                            mWaveThrough?.Invoke(null, new object[] { caravan, faction });
                            var reason = fDefRefusedToll?.GetValue(null) as HistoryEventDef;
                            (caravan.Faction ?? Faction.OfPlayer).TryAffectGoodwillWith(faction, -12, true, true, reason, caravan);
                            Messages.Message("TAOL_Toll_Grudge".Translate(caravan.Name.Named("CARAVAN"), faction.NameColored.Named("FACTION")), caravan, MessageTypeDefOf.NegativeEvent, historical: false);
                        }
                        else // Fight
                        {
                            var reason = fDefRefusedToll?.GetValue(null) as HistoryEventDef;
                            var pf = caravan.Faction ?? Faction.OfPlayer;
                            pf.TryAffectGoodwillWith(faction, pf.GoodwillToMakeHostile(faction), true, false, reason, caravan);
                            if (mClaimHostile != null && (bool)mClaimHostile.Invoke(null, new object[] { faction }))
                            {
                                var ambushDef = fDefClaimAmbush?.GetValue(null);
                                if (ambushDef != null) mClaimFire?.Invoke(null, new[] { ambushDef, (object)caravan, faction });
                            }
                        }
                    }
                    else if (actionKind == 2 || actionKind == 3)
                    {
                        mTollTurnBack?.Invoke(null, new object[] { caravan, faction });
                    }
                    else if (actionKind == 4)
                    {
                        var reason = fDefRefusedToll?.GetValue(null) as HistoryEventDef;
                        var pf = caravan.Faction ?? Faction.OfPlayer;
                        pf.TryAffectGoodwillWith(faction, pf.GoodwillToMakeHostile(faction), true, false, reason, caravan);
                        if (mClaimHostile != null && (bool)mClaimHostile.Invoke(null, new object[] { faction }))
                        {
                            var ambushDef = fDefClaimAmbush?.GetValue(null);
                            if (ambushDef != null) mClaimFire?.Invoke(null, new[] { ambushDef, (object)caravan, faction });
                        }
                    }
                }
                finally { FieldV2NewModsUtil.SafePop(pushed, pm); }
            }
            CloseMatchingTollTrees(caravan, faction);
        }

        private static void CloseMatchingTollTrees(Caravan caravan, Faction faction)
        {
            var windows = Current.Root?.uiRoot?.windows?.Windows;
            if (windows == null) return;
            foreach (var w in new List<Window>(windows))
            {
                if (w is Dialog_NodeTree nt && nt.curNode?.options != null)
                {
                    for (int i = 0; i < nt.curNode.options.Count; i++)
                    {
                        var act = nt.curNode.options[i]?.action;
                        if (act?.Target == null) continue;
                        if (act.Method == mTollPay && ReferenceEquals(fTollCaravan?.GetValue(act.Target), caravan) && ReferenceEquals(fTollFaction?.GetValue(act.Target), faction))
                        {
                            nt.Close(false);
                            break;
                        }
                        if (act.Method == mTollClosedTurnBack && ReferenceEquals(fClosedCaravan?.GetValue(act.Target), caravan) && ReferenceEquals(fClosedFaction?.GetValue(act.Target), faction))
                        {
                            nt.Close(false);
                            break;
                        }
                    }
                }
            }
        }

        private static void CloseMatchingNodeTrees(object closure)
        {
            var windows = Current.Root?.uiRoot?.windows?.Windows;
            if (windows == null) return;
            foreach (var w in new List<Window>(windows))
            {
                if (w is Dialog_NodeTree nt && nt.curNode?.options != null)
                {
                    for (int i = 0; i < nt.curNode.options.Count; i++)
                    {
                        if (ReferenceEquals(nt.curNode.options[i]?.action?.Target, closure))
                        {
                            nt.Close(false);
                            break;
                        }
                    }
                }
            }
        }

        private static bool PreTollStopBegin(object s, Pawn by, string option)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            var captain = s == null ? null : fTollStopCaptain?.GetValue(s) as Pawn;
            if (captain != null && by != null)
                SyncTollStopBegin(captain.thingIDNumber, by, option ?? "");
            return false;
        }

        private static void SyncTollStopBegin(int captainThingId, Pawn by, string option)
        {
            if (by == null || by.Destroyed || mTollStopOf == null || mTollStopBegin == null) return;
            var captain = Wave3aUtil.FindPawnByThingId(captainThingId);
            if (captain == null) return;
            var stop = mTollStopOf.Invoke(null, new object[] { captain });
            if (stop == null) return;
            mTollStopBegin.Invoke(null, new[] { stop, (object)by, option });
        }

        private static bool PreBorderBattleJoin(WorldObject __instance, Caravan caravan, Faction chosen)
        {
            if (!MP.IsInMultiplayer || __instance == null || caravan == null || chosen == null)
                return true;
            if (Wave3aUtil.InMpUi())
            {
                SyncBorderBattleJoin(__instance, caravan, chosen);
                return false;
            }
            // In sim/sync context: run Start(caravan) inline without QueueLongEvent
            if ((bool)fBattleStarted.GetValue(__instance))
                return false;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caravan.Faction, null, out var pm);
            try
            {
                if (mBattleJoinable != null && !(bool)mBattleJoinable.Invoke(null, new object[] { chosen }))
                    return false;
                fBattleStarted.SetValue(__instance, true);
                fBattleSide?.SetValue(__instance, chosen);
                var first = fBattleFirst?.GetValue(__instance) as Faction;
                var second = fBattleSecond?.GetValue(__instance) as Faction;
                fBattleOpponent?.SetValue(__instance, chosen == first ? second : first);
                mBattleStart.Invoke(__instance, new object[] { caravan });
            }
            finally { FieldV2NewModsUtil.SafePop(pushed, pm); }
            return false;
        }

        private static void SyncBorderBattleJoin(WorldObject battle, Caravan caravan, Faction chosen)
        {
            if (battle == null || battle.Destroyed || caravan == null || caravan.Destroyed || chosen == null) return;
            if (borderBattleType == null || !borderBattleType.IsInstanceOfType(battle)) return;
            PreBorderBattleJoin(battle, caravan, chosen);
        }

        private static void SyncCaravanArrivalJoinBattle(SyncWorker sync, ref CaravanArrivalAction action)
        {
            if (sync.isWriting)
            {
                bool hasValue = action != null;
                sync.Write(hasValue);
                if (!hasValue) return;
                sync.Write(fJoinBattleBattle.GetValue(action) as WorldObject);
                sync.Write(fJoinBattleSide.GetValue(action) as Faction);
            }
            else
            {
                bool hasValue = sync.Read<bool>();
                if (!hasValue) { action = null; return; }
                var battle = sync.Read<WorldObject>();
                var side = sync.Read<Faction>();
                if (action != null)
                {
                    fJoinBattleBattle.SetValue(action, battle);
                    fJoinBattleSide.SetValue(action, side);
                }
            }
        }

        private static bool PreBuyPassage(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var caravan = fBuyPassageCaravan?.GetValue(__instance) as Caravan;
            var faction = fBuyPassageFaction?.GetValue(__instance) as Faction;
            if (caravan != null && faction != null)
                SyncBuyPassage(caravan, faction);
            return false;
        }

        private static void SyncBuyPassage(Caravan caravan, Faction faction)
        {
            if (caravan == null || caravan.Destroyed || faction == null) return;
            if (mPassageHas != null && (bool)mPassageHas.Invoke(null, new object[] { faction })) return;
            int price = mPassagePrice != null ? (int)mPassagePrice.Invoke(null, new object[] { faction }) : 0;
            int have = mClaimSilver != null ? (int)mClaimSilver.Invoke(null, new object[] { caravan }) : 0;
            if (have < price) return;
            mClaimTakeSilver?.Invoke(null, new object[] { caravan, price });
            mPassageGrant?.Invoke(null, new object[] { faction });
        }

        private static void PostTerritoryEventsExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var scratch = taolExposeTable.GetOrCreateValue(__instance);
            var lastOwner = fTeLastOwner?.GetValue(__instance) as Dictionary<int, Faction>;
            var waved = fTeWavedThrough?.GetValue(__instance) as Dictionary<int, Faction>;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                PackIntFactionDict(lastOwner, out scratch.lastOwnerKeys, out scratch.lastOwnerFacIds);
                PackIntFactionDict(waved, out scratch.wavedKeys, out scratch.wavedFacIds);
            }

            Scribe_Collections.Look(ref scratch.lastOwnerKeys, "mp_taolLastOwnerKeys", LookMode.Value);
            Scribe_Collections.Look(ref scratch.lastOwnerFacIds, "mp_taolLastOwnerFacIds", LookMode.Value);
            Scribe_Collections.Look(ref scratch.wavedKeys, "mp_taolWavedKeys", LookMode.Value);
            Scribe_Collections.Look(ref scratch.wavedFacIds, "mp_taolWavedFacIds", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                UnpackIntFactionDict(lastOwner, scratch.lastOwnerKeys, scratch.lastOwnerFacIds, preserveNulls: true);
                UnpackIntFactionDict(waved, scratch.wavedKeys, scratch.wavedFacIds, preserveNulls: false);
                scratch.lastOwnerKeys?.Clear();
                scratch.lastOwnerFacIds?.Clear();
                scratch.wavedKeys?.Clear();
                scratch.wavedFacIds?.Clear();
                taolExposeTable.Remove(__instance);
            }
        }

        private static void PackIntFactionDict(Dictionary<int, Faction> live, out List<int> keys, out List<int> facIds)
        {
            keys = new List<int>();
            facIds = new List<int>();
            if (live == null) return;
            foreach (var kv in live)
            {
                keys.Add(kv.Key);
                facIds.Add(kv.Value != null ? kv.Value.loadID : -1);
            }
        }

        private static void UnpackIntFactionDict(Dictionary<int, Faction> live, List<int> keys, List<int> facIds, bool preserveNulls)
        {
            if (live == null || keys == null || facIds == null) return;
            live.Clear();
            int n = Math.Min(keys.Count, facIds.Count);
            for (int i = 0; i < n; i++)
            {
                int fid = facIds[i];
                if (fid < 0)
                {
                    if (preserveNulls) live[keys[i]] = null;
                    continue;
                }
                var fac = Wave3aUtil.FindFactionByLoadId(fid);
                if (fac != null) live[keys[i]] = fac;
            }
        }

        private static readonly MethodInfo MTimeFrameCount = AccessTools.PropertyGetter(typeof(Time), nameof(Time.frameCount));
        private static readonly MethodInfo MTicksInMp = AccessTools.Method(typeof(FieldV2Wave3aTaol), nameof(FrameCountOrTicks));

        private static int FrameCountOrTicks()
            => MP.IsInMultiplayer ? (Find.TickManager?.TicksGame ?? 0) : Time.frameCount;

        private static IEnumerable<CodeInstruction> TranspileFrameCountToTicks(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MTimeFrameCount != null && ci.Calls(MTimeFrameCount))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MTicksInMp;
                }
                yield return ci;
            }
        }
    }

    // =========================================================================
    // 2. memegoddess.giddyup (GiddyUpCore.dll)
    // =========================================================================
    [MpCompatFor("memegoddess.giddyup")]
    internal class FieldV2Wave3aGiddyUp
    {
        private const string Tag = "[MPCompat - Wave3A GiddyUp] ";

        private static Type extDataType, desigGuType, areaGuType, remountFixType, coordType;
        private static MethodInfo mGetExtData, mSelectMountRider, mClearMountRider;
        private static FieldInfo fExtCanRide, fExtSelectedForCaravan, fDesAreaLabel, fDesSelectedArea;
        private static PropertyInfo pExtReservedMount, pExtReservedBy;
        private static FieldInfo fHandle0AnimalData, fHandle0Animal, fHandle0Trad, fHandle1Rider, fHandle1Locals;
        private static readonly Dictionary<int, (bool sel, int mountId, int byId, int frame)> pendingCaravanSync = new Dictionary<int, (bool, int, int, int)>();
        private static Designator pendingAreaDesignator;
        private static Map pendingAreaMap;
        private static string pendingAreaLabel;
        private static MethodInfo mColColonistsSet, mColSlavesSet, mColAllowedSet;
        private static object colColonistsInst, colSlavesInst, colAllowedInst;
        private static FieldInfo fRemountShould;
        private static readonly ConditionalWeakTable<object, StrongBox<bool>> remountLoadedValue = new ConditionalWeakTable<object, StrongBox<bool>>();
        private static MethodInfo mCoordMountPawn;
        private static PropertyInfo pExtMount;
        private static FieldInfo fMechRider, fMechTarget;
        private static MethodInfo mMechDismount, mMechForceMount;
        private static readonly MethodInfo MTogglePaused = AccessTools.Method(typeof(TickManager), nameof(TickManager.TogglePaused));
        private static readonly MethodInfo MSkipTogglePausedInMp = AccessTools.Method(typeof(FieldV2Wave3aGiddyUp), nameof(TogglePausedUnlessMp));
        private static readonly MethodInfo MGetDrawPos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        private static readonly MethodInfo MDetDrawPos = AccessTools.Method(typeof(FieldV2Wave3aGiddyUp), nameof(DeterministicPosInMp));

        public FieldV2Wave3aGiddyUp(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aGiddyUp);
            var h = MpCompat.harmony;

            extDataType = AccessTools.TypeByName("GiddyUp.ExtendedPawnData");
            var storageUtilT = AccessTools.TypeByName("GiddyUp.StorageUtility");
            mGetExtData = storageUtilT == null ? null : AccessTools.Method(storageUtilT, "GetExtendedPawnData", new[] { typeof(Pawn) });
            if (extDataType != null)
            {
                fExtCanRide = AccessTools.Field(extDataType, "canRide");
                fExtSelectedForCaravan = AccessTools.Field(extDataType, "selectedForCaravan");
                pExtReservedMount = AccessTools.Property(extDataType, "ReservedMount");
                pExtReservedBy = AccessTools.Property(extDataType, "ReservedBy");
                pExtMount = AccessTools.Property(extDataType, "Mount");
            }

            // 1. Caravan rider widget (Patch_TransferableOneWayWidget)
            try
            {
                var widgetPatchT = AccessTools.TypeByName("GiddyUpCaravan.Harmony.Patch_TransferableOneWayWidget");
                if (widgetPatchT != null && mGetExtData != null)
                {
                    mSelectMountRider = AccessTools.DeclaredMethod(widgetPatchT, "SelectMountRider");
                    mClearMountRider = AccessTools.DeclaredMethod(widgetPatchT, "ClearMountRider");
                    var mSetSel = AccessTools.DeclaredMethod(widgetPatchT, "SetSelectedForCaravan");
                    if (mSetSel != null && fExtSelectedForCaravan != null && pExtReservedMount != null && pExtReservedBy != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCaravanMountState));
                        h.Patch(mSetSel,
                            prefix: new HarmonyMethod(me, nameof(PreSetSelectedForCaravan)),
                            postfix: new HarmonyMethod(me, nameof(PostSetSelectedForCaravan)));
                        patched++;
                    }

                    var lmClear = MpMethodUtil.GetLambda(widgetPatchT, "HandleAnimal", lambdaOrdinal: 0);
                    var lmSelect = MpMethodUtil.GetLambda(widgetPatchT, "HandleAnimal", lambdaOrdinal: 1);
                    if (lmClear != null && lmSelect != null)
                    {
                        fHandle0AnimalData = AccessTools.Field(lmClear.DeclaringType, "animalData");
                        fHandle0Animal = AccessTools.Field(lmClear.DeclaringType, "animal");
                        fHandle0Trad = AccessTools.Field(lmClear.DeclaringType, "trad");
                        fHandle1Rider = AccessTools.Field(lmSelect.DeclaringType, "rider");
                        fHandle1Locals = AccessTools.Field(lmSelect.DeclaringType, "CS$<>8__locals1");
                        MP.RegisterSyncMethod(me, nameof(SyncHandleAnimalRider));
                        h.Patch(lmClear, prefix: new HarmonyMethod(me, nameof(PreHandleAnimalClear)));
                        h.Patch(lmSelect, prefix: new HarmonyMethod(me, nameof(PreHandleAnimalSelect)));
                        patched++;
                    }
                    Track2SMF.RegisterReset(() =>
                    {
                        pendingCaravanSync.Clear();
                        pendingAreaDesignator = null;
                        pendingAreaMap = null;
                        pendingAreaLabel = null;
                    });
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Caravan rider widget sync failed: " + ex); }

            // 2. 3 PawnColumnWorker SetValue + ExtendedPawnData.ExposeData canRide
            try
            {
                var cColT = AccessTools.TypeByName("GiddyUpRideAndRoll.PawnColumnWorker_Mountable_Colonists");
                var cSlvT = AccessTools.TypeByName("GiddyUpRideAndRoll.PawnColumnWorker_Mountable_Slaves");
                var cAllT = AccessTools.TypeByName("GiddyUpRideAndRoll.PawnColumnWorker_AllowedToRide");
                mColColonistsSet = cColT == null ? null : AccessTools.DeclaredMethod(cColT, "SetValue");
                mColSlavesSet = cSlvT == null ? null : AccessTools.DeclaredMethod(cSlvT, "SetValue");
                mColAllowedSet = cAllT == null ? null : AccessTools.DeclaredMethod(cAllT, "SetValue");
                if (cColT != null) colColonistsInst = Activator.CreateInstance(cColT);
                if (cSlvT != null) colSlavesInst = Activator.CreateInstance(cSlvT);
                if (cAllT != null) colAllowedInst = Activator.CreateInstance(cAllT);

                if (mColColonistsSet != null || mColSlavesSet != null || mColAllowedSet != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncGiddyUpColumnValue));
                    if (mColColonistsSet != null) { h.Patch(mColColonistsSet, prefix: new HarmonyMethod(me, nameof(PreColColonists))); patched++; }
                    if (mColSlavesSet != null) { h.Patch(mColSlavesSet, prefix: new HarmonyMethod(me, nameof(PreColSlaves))); patched++; }
                    if (mColAllowedSet != null) { h.Patch(mColAllowedSet, prefix: new HarmonyMethod(me, nameof(PreColAllowed))); patched++; }
                }

                var mExtExpose = extDataType == null ? null : AccessTools.DeclaredMethod(extDataType, "ExposeData", Type.EmptyTypes);
                if (mExtExpose != null && fExtCanRide != null)
                {
                    h.Patch(mExtExpose, postfix: new HarmonyMethod(me, nameof(PostExtendedPawnDataExposeData)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "PawnColumnWorker / ExtendedPawnData.canRide failed: " + ex); }

            // 3. Designator_GU SyncWorker + synced Area_GU creation
            try
            {
                desigGuType = AccessTools.TypeByName("GiddyUp.Designator_GU");
                areaGuType = AccessTools.TypeByName("GiddyUp.Area_GU");
                if (desigGuType != null)
                {
                    fDesAreaLabel = AccessTools.Field(desigGuType, "_areaLabel");
                    fDesSelectedArea = AccessTools.Field(desigGuType, "<SelectedArea>k__BackingField");
                    var mSetArea = AccessTools.DeclaredMethod(desigGuType, "SetSelectedArea", Type.EmptyTypes);
                    if (fDesAreaLabel != null && fDesSelectedArea != null)
                    {
                        MP.RegisterSyncWorker<Designator>(SyncDesignatorGu, desigGuType, isImplicit: true, shouldConstruct: true);
                        patched++;
                    }
                    if (mSetArea != null && areaGuType != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCreateAreaGu));
                        h.Patch(mSetArea, prefix: new HarmonyMethod(me, nameof(PreSetSelectedArea)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Designator_GU sync failed: " + ex); }

            // 4. SaddleUp gizmos + Coordinator TogglePaused / DrawPos
            try
            {
                coordType = AccessTools.TypeByName("GiddyUpCore.SaddleUp.Coordinator");
                if (coordType != null)
                {
                    mCoordMountPawn = AccessTools.DeclaredMethod(coordType, "MountPawn", new[] { typeof(Pawn) });
                    if (mCoordMountPawn != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSaddleUpMount));
                        h.Patch(mCoordMountPawn,
                            prefix: new HarmonyMethod(me, nameof(PreCoordMountPawn)),
                            transpiler: new HarmonyMethod(me, nameof(TranspileNoTogglePaused)));
                        patched++;
                    }
                    var mTick = AccessTools.DeclaredMethod(coordType, "MapComponentTick", Type.EmptyTypes);
                    if (mTick != null)
                    {
                        h.Patch(mTick, transpiler: new HarmonyMethod(me, nameof(TranspileNoTogglePaused)));
                        patched++;
                    }
                    // Replace DrawPos -> Position.ToVector3Shifted ONLY in Coordinator nested lambdas that call Thing.get_DrawPos
                    foreach (var nt in coordType.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(nt))
                        {
                            if (!m.Name.Contains("MapComponentTick")) continue;
                            var body = PatchProcessor.ReadMethodBody(m);
                            bool usesDrawPos = false;
                            if (body != null && MGetDrawPos != null)
                            {
                                foreach (var kv in body)
                                {
                                    if (kv.Value is MethodInfo mi && mi == MGetDrawPos) { usesDrawPos = true; break; }
                                }
                            }
                            if (usesDrawPos)
                                h.Patch(m, transpiler: new HarmonyMethod(me, nameof(TranspileDrawPosToCell)));
                        }
                    }
                }

                var suGizmoT = AccessTools.TypeByName("SaddleUp.Pawn_GetGizmos_SU2");
                var mDismount = suGizmoT == null ? null : AccessTools.DeclaredMethod(suGizmoT, "DismountPawn", new[] { typeof(Pawn) });
                if (mDismount != null)
                {
                    MP.RegisterSyncMethod(mDismount);
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "SaddleUp sync failed: " + ex); }

            // 5. GiddyUpMechanoids.Utility lambdas 0 & 1 (sync Pawn+Pawn+bool instead of unserializable ExtendedPawnData closure!)
            try
            {
                var mechUtilT = AccessTools.TypeByName("GiddyUpMechanoids.Utility");
                if (mechUtilT != null && mGetExtData != null)
                {
                    mMechDismount = AccessTools.DeclaredMethod(mechUtilT, "DismountMech");
                    mMechForceMount = AccessTools.DeclaredMethod(mechUtilT, "ForceMountMech");
                    var lm0 = MpMethodUtil.GetLambda(mechUtilT, "AddMountingOptionsMech", lambdaOrdinal: 0);
                    var lm1 = MpMethodUtil.GetLambda(mechUtilT, "AddMountingOptionsMech", lambdaOrdinal: 1);
                    if (lm0 != null && lm1 != null && mMechDismount != null && mMechForceMount != null)
                    {
                        var dc = lm0.DeclaringType;
                        fMechRider = AccessTools.Field(dc, "rider");
                        fMechTarget = AccessTools.Field(dc, "mech");
                        if (fMechRider != null && fMechTarget != null)
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncGiddyUpMechAction)).CancelIfAnyArgNull();
                            h.Patch(lm0, prefix: new HarmonyMethod(me, nameof(PreMechDismount)));
                            h.Patch(lm1, prefix: new HarmonyMethod(me, nameof(PreMechMount)));
                            patched++;
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "GiddyUpMechanoids sync failed: " + ex); }

            // 6. RemountFix ShouldRemount ExposeData + FinalizeInit joinpoint guard
            try
            {
                remountFixType = AccessTools.TypeByName("GiddyUpCore.RemountFix");
                if (remountFixType != null)
                {
                    fRemountShould = AccessTools.DeclaredField(remountFixType, "ShouldRemount");
                    var mFinalize = AccessTools.DeclaredMethod(remountFixType, "FinalizeInit", Type.EmptyTypes);
                    var mMapCompExpose = AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.ExposeData), Type.EmptyTypes);
                    if (fRemountShould != null && mFinalize != null && mMapCompExpose != null)
                    {
                        h.Patch(mMapCompExpose, postfix: new HarmonyMethod(me, nameof(PostRemountFixExposeData)));
                        h.Patch(mFinalize, prefix: new HarmonyMethod(me, nameof(PreRemountFixFinalizeInit)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "RemountFix ExposeData failed: " + ex); }

            // 7. MountUtility HashSet sort by defName
            try
            {
                var mountUtilT = AccessTools.TypeByName("GiddyUp.MountUtility");
                if (mountUtilT != null)
                {
                    MethodInfo mGetArrays = null;
                    foreach (var nt in mountUtilT.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(nt))
                        {
                            if (m.Name.Contains("GetAnimalArrays")) { mGetArrays = m; break; }
                        }
                        if (mGetArrays != null) break;
                    }
                    if (mGetArrays != null)
                    {
                        h.Patch(mGetArrays, postfix: new HarmonyMethod(me, nameof(PostGetAnimalArrays)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "MountUtility sort failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private struct CaravanMountSnap
        {
            public bool active;
            public bool selected;
            public Pawn reservedMount;
            public Pawn reservedBy;
        }

        private static void PreSetSelectedForCaravan(Pawn pawn, out CaravanMountSnap __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || pawn == null) return;
            var data = mGetExtData.Invoke(null, new object[] { pawn });
            if (data == null) return;
            __state = new CaravanMountSnap
            {
                active = true,
                selected = (bool)fExtSelectedForCaravan.GetValue(data),
                reservedMount = pExtReservedMount.GetValue(data) as Pawn,
                reservedBy = pExtReservedBy.GetValue(data) as Pawn,
            };
        }

        private static void PostSetSelectedForCaravan(Pawn pawn, CaravanMountSnap __state)
        {
            if (!__state.active || pawn == null) return;
            var data = mGetExtData.Invoke(null, new object[] { pawn });
            if (data == null) return;

            bool newSel = (bool)fExtSelectedForCaravan.GetValue(data);
            var newMount = pExtReservedMount.GetValue(data) as Pawn;
            var newBy = pExtReservedBy.GetValue(data) as Pawn;
            if (newSel == __state.selected && ReferenceEquals(newMount, __state.reservedMount) && ReferenceEquals(newBy, __state.reservedBy))
                return;

            // Restore local state and sync atomically
            fExtSelectedForCaravan.SetValue(data, __state.selected);
            if (!ReferenceEquals(newMount, __state.reservedMount))
            {
                if (newMount != null)
                {
                    var md = mGetExtData.Invoke(null, new object[] { newMount });
                    if (md != null && ReferenceEquals(pExtReservedBy.GetValue(md), pawn))
                        pExtReservedBy.SetValue(md, null);
                }
                pExtReservedMount.SetValue(data, __state.reservedMount);
                if (__state.reservedMount != null)
                {
                    var omd = mGetExtData.Invoke(null, new object[] { __state.reservedMount });
                    if (omd != null) pExtReservedBy.SetValue(omd, pawn);
                }
            }
            if (!ReferenceEquals(newBy, __state.reservedBy))
            {
                if (newBy != null)
                {
                    var bd = mGetExtData.Invoke(null, new object[] { newBy });
                    if (bd != null && ReferenceEquals(pExtReservedMount.GetValue(bd), pawn))
                        pExtReservedMount.SetValue(bd, null);
                }
                pExtReservedBy.SetValue(data, __state.reservedBy);
                if (__state.reservedBy != null)
                {
                    var obd = mGetExtData.Invoke(null, new object[] { __state.reservedBy });
                    if (obd != null) pExtReservedMount.SetValue(obd, pawn);
                }
            }

            int mountId = newMount?.thingIDNumber ?? -1;
            int byId = newBy?.thingIDNumber ?? -1;
            int frame = Time.frameCount;
            if (pendingCaravanSync.TryGetValue(pawn.thingIDNumber, out var prev)
                && prev.sel == newSel && prev.mountId == mountId && prev.byId == byId
                && frame - prev.frame >= 0 && frame - prev.frame < 90)
                return;
            pendingCaravanSync[pawn.thingIDNumber] = (newSel, mountId, byId, frame);

            SyncCaravanMountState(pawn, newSel, newMount, newBy);
        }

        private static void SyncCaravanMountState(Pawn pawn, bool selected, Pawn reservedMount, Pawn reservedBy)
        {
            if (pawn == null || pawn.Destroyed || mGetExtData == null) return;
            pendingCaravanSync.Remove(pawn.thingIDNumber);
            var data = mGetExtData.Invoke(null, new object[] { pawn });
            if (data == null) return;

            var oldMount = pExtReservedMount.GetValue(data) as Pawn;
            if (oldMount != null && !ReferenceEquals(oldMount, reservedMount))
            {
                var omd = mGetExtData.Invoke(null, new object[] { oldMount });
                if (omd != null && ReferenceEquals(pExtReservedBy.GetValue(omd), pawn))
                    pExtReservedBy.SetValue(omd, null);
            }
            var oldBy = pExtReservedBy.GetValue(data) as Pawn;
            if (oldBy != null && !ReferenceEquals(oldBy, reservedBy))
            {
                var obd = mGetExtData.Invoke(null, new object[] { oldBy });
                if (obd != null && ReferenceEquals(pExtReservedMount.GetValue(obd), pawn))
                    pExtReservedMount.SetValue(obd, null);
            }

            fExtSelectedForCaravan.SetValue(data, selected);
            pExtReservedMount.SetValue(data, reservedMount);
            if (reservedMount != null)
            {
                var md = mGetExtData.Invoke(null, new object[] { reservedMount });
                if (md != null) pExtReservedBy.SetValue(md, pawn);
            }
            pExtReservedBy.SetValue(data, reservedBy);
            if (reservedBy != null)
            {
                var bd = mGetExtData.Invoke(null, new object[] { reservedBy });
                if (bd != null) pExtReservedMount.SetValue(bd, pawn);
            }
        }

        private static bool PreHandleAnimalClear(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var animal = fHandle0Animal?.GetValue(__instance) as Pawn;
            if (fHandle0Trad?.GetValue(__instance) is Transferable trad)
                trad.CountToTransfer = 1;
            if (animal != null) SyncHandleAnimalRider(animal, null);
            return false;
        }

        private static bool PreHandleAnimalSelect(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var rider = fHandle1Rider?.GetValue(__instance) as Pawn;
            var loc = fHandle1Locals?.GetValue(__instance);
            var animal = loc == null ? null : fHandle0Animal?.GetValue(loc) as Pawn;
            if (loc != null && fHandle0Trad?.GetValue(loc) is Transferable trad)
                trad.CountToTransfer = 1;
            if (animal != null && rider != null) SyncHandleAnimalRider(animal, rider);
            return false;
        }

        private static void SyncHandleAnimalRider(Pawn animal, Pawn rider)
        {
            if (animal == null || animal.Destroyed || mGetExtData == null) return;
            var animalData = mGetExtData.Invoke(null, new object[] { animal });
            if (animalData == null) return;
            if (rider == null)
            {
                mClearMountRider?.Invoke(null, new[] { animalData });
            }
            else if (!rider.Destroyed)
            {
                var riderData = mGetExtData.Invoke(null, new object[] { rider });
                if (riderData != null)
                    mSelectMountRider?.Invoke(null, new[] { animalData, riderData, (object)animal, rider });
            }
        }

        private static bool PreColColonists(Pawn pawn, bool value) => InterceptCol(0, pawn, value);
        private static bool PreColSlaves(Pawn pawn, bool value) => InterceptCol(1, pawn, value);
        private static bool PreColAllowed(Pawn pawn, bool value) => InterceptCol(2, pawn, value);

        private static bool InterceptCol(int kind, Pawn pawn, bool value)
        {
            if (!Wave3aUtil.InMpUi() || pawn == null) return true;
            SyncGiddyUpColumnValue(kind, pawn, value);
            return false;
        }

        private static void SyncGiddyUpColumnValue(int kind, Pawn pawn, bool value)
        {
            if (pawn == null || pawn.Destroyed) return;
            switch (kind)
            {
                case 0: mColColonistsSet?.Invoke(colColonistsInst, new object[] { pawn, value, null }); break;
                case 1: mColSlavesSet?.Invoke(colSlavesInst, new object[] { pawn, value, null }); break;
                case 2: mColAllowedSet?.Invoke(colAllowedInst, new object[] { pawn, value, null }); break;
            }
        }

        private static void PostExtendedPawnDataExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fExtCanRide == null) return;
            bool v = (bool)fExtCanRide.GetValue(__instance);
            Scribe_Values.Look(ref v, "mp_guCanRide", true, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fExtCanRide.SetValue(__instance, v);
        }

        private static void SyncDesignatorGu(SyncWorker sync, ref Designator des)
        {
            if (des == null) return;
            if (sync.isWriting)
            {
                sync.Write(fDesAreaLabel.GetValue(des) as string ?? "");
                sync.Write(fDesSelectedArea.GetValue(des) as Area);
            }
            else
            {
                var label = sync.Read<string>();
                var area = sync.Read<Area>();
                fDesAreaLabel.SetValue(des, label);
                fDesSelectedArea.SetValue(des, area);
            }
        }

        private static bool PreSetSelectedArea(Designator __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var map = __instance.Map;
            var label = fDesAreaLabel?.GetValue(__instance) as string;
            if (map == null || string.IsNullOrEmpty(label)) return true;
            var existing = map.areaManager.GetLabeled(label);
            if (existing != null)
            {
                fDesSelectedArea?.SetValue(__instance, existing);
                return false;
            }
            pendingAreaDesignator = __instance;
            pendingAreaMap = map;
            pendingAreaLabel = label;
            SyncCreateAreaGu(map, label);
            fDesSelectedArea?.SetValue(__instance, map.areaManager.GetLabeled(label));
            return false;
        }

        private static void SyncCreateAreaGu(Map map, string label)
        {
            if (map == null || string.IsNullOrEmpty(label) || areaGuType == null) return;
            var area = map.areaManager.GetLabeled(label);
            if (area == null && Activator.CreateInstance(areaGuType, new object[] { map.areaManager, label }) is Area created)
            {
                map.areaManager.areas.Add(created);
                area = created;
            }
            if (area != null && MP.IsExecutingSyncCommandIssuedBySelf
                && pendingAreaDesignator != null && pendingAreaMap == map && pendingAreaLabel == label)
            {
                var des = pendingAreaDesignator;
                pendingAreaDesignator = null;
                pendingAreaMap = null;
                pendingAreaLabel = null;
                fDesSelectedArea?.SetValue(des, area);
                if (Find.CurrentMap == map)
                    Find.DesignatorManager?.Select(des);
            }
        }

        private static bool PreCoordMountPawn(MapComponent __instance, Pawn pawn)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || pawn == null) return true;
            SyncSaddleUpMount(__instance.map, pawn);
            return false;
        }

        private static void SyncSaddleUpMount(Map map, Pawn pawn)
        {
            if (map == null || pawn == null || pawn.Destroyed || coordType == null || mCoordMountPawn == null) return;
            var comp = map.GetComponent(coordType);
            if (comp != null)
                mCoordMountPawn.Invoke(comp, new object[] { pawn });
        }

        private static bool PreMechDismount(object __instance) => OnMechClick(__instance, false);
        private static bool PreMechMount(object __instance) => OnMechClick(__instance, true);

        private static bool OnMechClick(object closure, bool isMount)
        {
            if (!Wave3aUtil.InMpUi() || closure == null) return true;
            var rider = fMechRider?.GetValue(closure) as Pawn;
            var mech = fMechTarget?.GetValue(closure) as Pawn;
            if (rider == null || mech == null) return false;
            SyncGiddyUpMechAction(rider, mech, isMount);
            return false;
        }

        private static void SyncGiddyUpMechAction(Pawn rider, Pawn mech, bool isMount)
        {
            if (rider == null || mech == null || rider.Destroyed || mech.Destroyed || mGetExtData == null) return;
            var riderData = mGetExtData.Invoke(null, new object[] { rider });
            if (riderData == null) return;
            if (!isMount)
            {
                mMechDismount?.Invoke(null, new object[] { rider, mech, riderData });
            }
            else
            {
                var curMount = pExtMount?.GetValue(riderData) as Pawn;
                if (curMount != null)
                    mMechDismount?.Invoke(null, new object[] { rider, curMount, riderData });
                mMechForceMount?.Invoke(null, new object[] { rider, mech, riderData });
            }
        }

        private static void TogglePausedUnlessMp(TickManager tm)
        {
            if (!MP.IsInMultiplayer)
                tm?.TogglePaused();
        }

        private static IEnumerable<CodeInstruction> TranspileNoTogglePaused(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MTogglePaused != null && ci.Calls(MTogglePaused))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MSkipTogglePausedInMp;
                }
                yield return ci;
            }
        }

        private static Vector3 DeterministicPosInMp(Thing t)
            => MP.IsInMultiplayer ? t.Position.ToVector3Shifted() : t.DrawPos;

        private static IEnumerable<CodeInstruction> TranspileDrawPosToCell(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetDrawPos != null && ci.Calls(MGetDrawPos))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MDetDrawPos;
                }
                yield return ci;
            }
        }

        private static void PostRemountFixExposeData(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || remountFixType == null || !remountFixType.IsInstanceOfType(__instance))
                return;
            bool v = (bool)fRemountShould.GetValue(__instance);
            Scribe_Values.Look(ref v, "mp_guShouldRemount", true, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fRemountShould.SetValue(__instance, v);
                remountLoadedValue.GetOrCreateValue(__instance).Value = v;
            }
        }

        private static bool PreRemountFixFinalizeInit(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;
            if (remountLoadedValue.TryGetValue(__instance, out var box))
            {
                fRemountShould.SetValue(__instance, box.Value);
                return false;
            }
            return true;
        }

        private static void PostGetAnimalArrays(ref PawnKindDef[] wildAnimals, ref PawnKindDef[] domesticAnimals)
        {
            if (!MP.IsInMultiplayer) return;
            if (wildAnimals != null && wildAnimals.Length > 1)
                Array.Sort(wildAnimals, (a, b) => string.CompareOrdinal(a?.defName, b?.defName));
            if (domesticAnimals != null && domesticAnimals.Length > 1)
                Array.Sort(domesticAnimals, (a, b) => string.CompareOrdinal(a?.defName, b?.defName));
        }
    }

    // =========================================================================
    // 3. oskarpotocki.vfe.deserters (VFED.dll — gaps NOT in Source_Referenced/VanillaFactionsDeserters.cs)
    // =========================================================================
    [MpCompatFor("oskarpotocki.vfe.deserters")]
    internal class FieldV2Wave3aVfeDeserters
    {
        private const string Tag = "[MPCompat - Wave3A VFED] ";

        private static Type compInvisType;
        private static FieldInfo fInvisLastUsedTick;
        private static FieldInfo fDesertersDataForSites;
        private static Map activeServiceMap;
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MGetServiceMap = AccessTools.Method(typeof(FieldV2Wave3aVfeDeserters), nameof(GetServiceMap));

        public FieldV2Wave3aVfeDeserters(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);
        }

        private static void LatePatch()
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aVfeDeserters);
            var h = MpCompat.harmony;

            // 1. CompInvisibilityEngulfer: persist lastUsedTick in PostExposeData (and skip broken Scribe call in PostSpawnSetup)
            try
            {
                compInvisType = AccessTools.TypeByName("VFED.CompInvisibilityEngulfer");
                if (compInvisType != null)
                {
                    fInvisLastUsedTick = AccessTools.DeclaredField(compInvisType, "lastUsedTick");
                    var mPostExpose = AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.PostExposeData), Type.EmptyTypes);
                    var mPostSpawn = AccessTools.DeclaredMethod(compInvisType, "PostSpawnSetup", new[] { typeof(bool) });
                    if (fInvisLastUsedTick != null && mPostExpose != null)
                    {
                        h.Patch(mPostExpose, postfix: new HarmonyMethod(me, nameof(PostInvisExposeData)));
                        patched++;
                    }
                    if (mPostSpawn != null)
                    {
                        h.Patch(mPostSpawn, prefix: new HarmonyMethod(me, nameof(PreInvisPostSpawnSetup)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "CompInvisibilityEngulfer expose fix failed: " + ex); }

            // 2. WorldComponent_Deserters.ExposeData: snapshot/restore DataForSites around Saving so dead keys drop from XML without mutating Host live dict
            try
            {
                var wcT = AccessTools.TypeByName("VFED.WorldComponent_Deserters");
                var mWcExpose = wcT == null ? null : AccessTools.DeclaredMethod(wcT, "ExposeData", Type.EmptyTypes);
                fDesertersDataForSites = wcT == null ? null : AccessTools.Field(wcT, "DataForSites");
                if (mWcExpose != null && fDesertersDataForSites != null)
                {
                    h.Patch(mWcExpose,
                        prefix: new HarmonyMethod(me, nameof(PreDesertersExpose)),
                        finalizer: new HarmonyMethod(me, nameof(FinDesertersExpose)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "WorldComponent_Deserters save snapshot failed: " + ex); }

            // 3. DeserterServiceWorkers Find.CurrentMap -> synced comms console map from VanillaFactionsDeserters.SyncedPurchaseService
            try
            {
                var refVfed = AccessTools.TypeByName("Multiplayer.Compat.VanillaFactionsDeserters");
                var mSyncedSvc = refVfed == null ? null : AccessTools.DeclaredMethod(refVfed, "SyncedPurchaseService");
                if (mSyncedSvc != null)
                {
                    h.Patch(mSyncedSvc,
                        prefix: new HarmonyMethod(me, nameof(PreSyncedPurchaseService)),
                        finalizer: new HarmonyMethod(me, nameof(FinSyncedPurchaseService)));
                    patched++;
                }

                var workersT = AccessTools.TypeByName("VFED.DeserterServiceWorkers");
                if (workersT != null)
                {
                    var trans = new HarmonyMethod(me, nameof(TranspileServiceCurrentMap));
                    foreach (var mName in new[] { "CallShuttle", "TryTauntImperials", "ChangeCritical" })
                    {
                        var m = AccessTools.DeclaredMethod(workersT, mName, Type.EmptyTypes);
                        if (m != null) { h.Patch(m, transpiler: trans); patched++; }
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "DeserterServiceWorkers CurrentMap fix failed: " + ex); }

            // 4. IncidentWorker_ImperialPatrol multifaction owner push
            try
            {
                var patrolM = AccessTools.DeclaredMethod("VFED.IncidentWorker_ImperialPatrol:TryExecuteWorker", new[] { typeof(IncidentParms) });
                if (patrolM != null)
                {
                    h.Patch(patrolM,
                        prefix: new HarmonyMethod(me, nameof(PreImperialPatrol)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(me, nameof(FinImperialPatrol)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "IncidentWorker_ImperialPatrol multifaction push failed: " + ex); }

            Track2SMF.RegisterReset(() => activeServiceMap = null);
            Log.Message($"{Tag}installed {patched} gap hooks (referenced VanillaFactionsDeserters remains untouched).");
        }

        private static bool PreInvisPostSpawnSetup(bool respawningAfterLoad) => !MP.IsInMultiplayer;

        private static void PostInvisExposeData(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || compInvisType == null || __instance.GetType() != compInvisType)
                return;
            int v = (int)fInvisLastUsedTick.GetValue(__instance);
            Scribe_Values.Look(ref v, "mp_vfedInvisLastUsedTick", -1, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fInvisLastUsedTick.SetValue(__instance, v);
        }

        private static void PreSyncedPurchaseService(Map map, out Map __state)
        {
            __state = activeServiceMap;
            activeServiceMap = map;
        }

        private static void FinSyncedPurchaseService(Map __state)
        {
            activeServiceMap = __state;
        }

        private static Map GetServiceMap()
        {
            if (!MP.IsInMultiplayer) return Find.CurrentMap;
            if (activeServiceMap != null && Find.Maps != null && Find.Maps.Contains(activeServiceMap))
                return activeServiceMap;
            return Track2SMF.DeterministicPlayerHomeMap(Faction.OfPlayerSilentFail) ?? Find.CurrentMap;
        }

        private static IEnumerable<CodeInstruction> TranspileServiceCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MGetServiceMap;
                }
                yield return ci;
            }
        }

        private static void PreImperialPatrol(IncidentParms parms, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || parms?.target is not Caravan caravan) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caravan.Faction, null, out var pm);
            __state = (pushed, pm);
        }

        private static void FinImperialPatrol((bool pushed, Map map) __state)
            => FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);

        private static void PreDesertersExpose(object __instance, out List<DictionaryEntry> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fDesertersDataForSites == null) return;
            __state = Wave3aUtil.SnapshotDict(fDesertersDataForSites.GetValue(__instance) as IDictionary);
        }

        private static Exception FinDesertersExpose(Exception __exception, object __instance, List<DictionaryEntry> __state)
        {
            if (__state != null && __instance != null && fDesertersDataForSites != null)
                Wave3aUtil.RestoreDict(fDesertersDataForSites.GetValue(__instance) as IDictionary, __state);
            return __exception;
        }
    }

    // =========================================================================
    // 4. oskarpotocki.vfe.empire (VFEEmpire.dll — RoyalTitlePermitWorker_CallArmoredShuttle)
    // =========================================================================
    [MpCompatFor("oskarpotocki.vfe.empire")]
    internal class FieldV2Wave3aVfeEmpire
    {
        private const string Tag = "[MPCompat - Wave3A VFEE] ";

        private static Type permitType;
        private static FieldInfo fLaunchThis, fLaunchCaller, fLaunchFaction, fLaunchFree, fShipDef;
        private static MethodInfo mWrapArrival;

        public FieldV2Wave3aVfeEmpire(ModContentPack mod)
        {
            try
            {
                permitType = AccessTools.TypeByName("VFEEmpire.RoyalTitlePermitWorker_CallArmoredShuttle");
                var defOfT = AccessTools.TypeByName("VFEEmpire.VFEE_DefOf");
                var wrapT = AccessTools.TypeByName("VFEEmpire.TransportersArrivalAction_ArmoredShuttle");
                if (permitType == null || defOfT == null || wrapT == null)
                    return;

                fShipDef = AccessTools.Field(defOfT, "VFEE_Ship_ArmoredShuttle");
                mWrapArrival = AccessTools.DeclaredMethod(wrapT, "WrapIfLandingAsShuttle", new[] { typeof(TransportersArrivalAction) });

                MethodInfo mLaunch = null;
                foreach (var nt in permitType.GetNestedTypes(BindingFlags.NonPublic))
                {
                    foreach (var m in AccessTools.GetDeclaredMethods(nt))
                    {
                        var ps = m.GetParameters();
                        if (m.Name.Contains("Launch") && ps.Length == 2
                            && ps[0].ParameterType == typeof(PlanetTile)
                            && ps[1].ParameterType == typeof(TransportersArrivalAction))
                        {
                            mLaunch = m;
                            fLaunchThis = AccessTools.DeclaredField(nt, "<>4__this");
                            fLaunchCaller = AccessTools.DeclaredField(nt, "caller");
                            fLaunchFaction = AccessTools.DeclaredField(nt, "faction");
                            fLaunchFree = AccessTools.DeclaredField(nt, "free");
                            break;
                        }
                    }
                    if (mLaunch != null) break;
                }

                if (mLaunch != null && fLaunchThis != null && fLaunchCaller != null && fLaunchFaction != null && fLaunchFree != null && fShipDef != null)
                {
                    MP.RegisterSyncMethod(typeof(FieldV2Wave3aVfeEmpire), nameof(SyncCallArmoredShuttleCaravan)).ExposeParameter(5);
                    MpCompat.harmony.Patch(mLaunch, prefix: new HarmonyMethod(typeof(FieldV2Wave3aVfeEmpire), nameof(PreArmoredShuttleLaunch)));
                    Log.Message(Tag + "RoyalTitlePermitWorker_CallArmoredShuttle caravan Launch synced.");
                }
                else
                {
                    Log.Error(Tag + "Failed to bind RoyalTitlePermitWorker_CallArmoredShuttle Launch local function.");
                }
            }
            catch (Exception ex) { Log.Error(Tag + "init failed: " + ex); }
        }

        private static bool PreArmoredShuttleLaunch(object __instance, PlanetTile destinationTile, TransportersArrivalAction arrivalAction)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var worker = fLaunchThis?.GetValue(__instance) as RoyalTitlePermitWorker;
            var caller = fLaunchCaller?.GetValue(__instance) as Pawn;
            var faction = fLaunchFaction?.GetValue(__instance) as Faction;
            bool free = fLaunchFree != null && (bool)fLaunchFree.GetValue(__instance);
            if (worker == null || caller == null) return true;
            SyncCallArmoredShuttleCaravan(worker.def, caller, faction, free, destinationTile, arrivalAction);
            return false;
        }

        private static void SyncCallArmoredShuttleCaravan(RoyalTitlePermitDef permitDef, Pawn caller, Faction faction, bool free, PlanetTile destinationTile, TransportersArrivalAction arrivalAction)
        {
            if (permitDef == null || caller == null || caller.Destroyed) return;
            var caravan = CaravanUtility.GetCaravan(caller);
            if (caravan == null || caravan.Destroyed) return;
            var shipDef = fShipDef?.GetValue(null) as TransportShipDef;
            if (shipDef == null) return;

            var caravanTile = caravan.Tile;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(caller.Faction, null, out var pm);
            try
            {
                var info = new ActiveTransporterInfo();
                info.innerContainer.TryAddRangeOrTransfer(CaravanInventoryUtility.AllInventoryItems(caravan), true, false);
                info.innerContainer.TryAddRangeOrTransfer(caravan.GetDirectlyHeldThings(), true, false);
                caravan.Destroy();

                var travelling = (TravellingTransporters)WorldObjectMaker.MakeWorldObject(shipDef.worldObject);
                PlanetTile startTile = caravanTile;
                if (startTile.Layer != destinationTile.Layer)
                    startTile = destinationTile.Layer.GetClosestTile_NewTemp(startTile);
                travelling.Tile = startTile;
                travelling.SetFaction(caller.Faction ?? Faction.OfPlayer);
                travelling.destinationTile = destinationTile;
                travelling.arrivalAction = mWrapArrival != null
                    ? mWrapArrival.Invoke(null, new object[] { arrivalAction }) as TransportersArrivalAction
                    : arrivalAction;
                travelling.AddTransporter(info, true);
                Find.WorldObjects.Add(travelling);
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Find.WorldTargeter.StopTargeting();
                caller.royalty?.GetPermit(permitDef, faction)?.Notify_Used();
                if (!free)
                    caller.royalty?.TryRemoveFavor(faction, permitDef.royalAid.favorCost);
            }
            finally { FieldV2NewModsUtil.SafePop(pushed, pm); }
        }
    }

    // =========================================================================
    // 5. sarg.alphamemes (AlphaMemes.dll)
    // =========================================================================
    [MpCompatFor("sarg.alphamemes")]
    internal class FieldV2Wave3aAlphaMemes
    {
        private const string Tag = "[MPCompat - Wave3A AlphaMemes] ";

        private static FieldInfo fSingleThing, fAreaThings, fSwapThings;
        private static Type outcomeExtType, banquetTableType;
        private static FieldInfo fOutcomeSpawners, fSpawnerStuffDef, fSpawnerStuffOptions, fBanquetLabelText, fDbTickCounter;

        public FieldV2Wave3aAlphaMemes(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aAlphaMemes);
            var h = MpCompat.harmony;

            // 1. Dialog_ChangeStyles* snapshot/restore/sync
            try
            {
                var dlg1 = AccessTools.TypeByName("AlphaMemes.Dialog_ChangeStyles");
                var dlg2 = AccessTools.TypeByName("AlphaMemes.Dialog_ChangeStyles_Area");
                var dlg3 = AccessTools.TypeByName("AlphaMemes.Dialog_ChangeStyles_Swap_Second");
                fSingleThing = dlg1 == null ? null : AccessTools.Field(dlg1, "thingToChange");
                fAreaThings = dlg2 == null ? null : AccessTools.Field(dlg2, "thingsToChange");
                fSwapThings = dlg3 == null ? null : AccessTools.Field(dlg3, "thingsToChange");

                MP.RegisterSyncMethod(me, nameof(SyncApplyThingStyles));
                if (dlg1 != null && fSingleThing != null)
                {
                    var m = AccessTools.DeclaredMethod(dlg1, "DoWindowContents", new[] { typeof(Rect) });
                    if (m != null) { h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreStyleDialogSingle)), postfix: new HarmonyMethod(me, nameof(PostStyleDialogSingle))); patched++; }
                }
                if (dlg2 != null && fAreaThings != null)
                {
                    var m = AccessTools.DeclaredMethod(dlg2, "DoWindowContents", new[] { typeof(Rect) });
                    if (m != null) { h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreStyleDialogArea)), postfix: new HarmonyMethod(me, nameof(PostStyleDialogMulti))); patched++; }
                }
                if (dlg3 != null && fSwapThings != null)
                {
                    var m = AccessTools.DeclaredMethod(dlg3, "DoWindowContents", new[] { typeof(Rect) });
                    if (m != null) { h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreStyleDialogSwap)), postfix: new HarmonyMethod(me, nameof(PostStyleDialogMulti))); patched++; }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Dialog_ChangeStyles sync failed: " + ex); }

            // 2. Dialog_BeginRitual_DoWindowContents_Patch: PushPopRand + restore stuffDefToSpawn
            try
            {
                var ritPatchT = AccessTools.TypeByName("AlphaMemes.Dialog_BeginRitual_DoWindowContents_Patch");
                outcomeExtType = AccessTools.TypeByName("AlphaMemes.OutcomeEffectExtension");
                var spawnerT = AccessTools.TypeByName("AlphaMemes.FuneralFramework_ThingToSpawn");
                fOutcomeSpawners = outcomeExtType == null ? null : AccessTools.Field(outcomeExtType, "outcomeSpawners");
                fSpawnerStuffDef = spawnerT == null ? null : AccessTools.Field(spawnerT, "stuffDefToSpawn");
                fSpawnerStuffOptions = spawnerT == null ? null : AccessTools.Field(spawnerT, "stuffOptions");
                var mPost = ritPatchT == null ? null : AccessTools.DeclaredMethod(ritPatchT, "Postfix");
                if (mPost != null)
                {
                    h.Patch(mPost,
                        prefix: new HarmonyMethod(me, nameof(PreRitualDialogRand)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(me, nameof(FinRitualDialogRand)) { priority = Priority.Last });
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Dialog_BeginRitual Rand guard failed: " + ex); }

            // 3. Building_BanquetTable eager Label on SpawnSetup
            try
            {
                banquetTableType = AccessTools.TypeByName("AlphaMemes.Building_BanquetTable");
                fBanquetLabelText = banquetTableType == null ? null : AccessTools.Field(banquetTableType, "labelText");
                var mSpawn = AccessTools.DeclaredMethod(typeof(Building), nameof(Building.SpawnSetup), new[] { typeof(Map), typeof(bool) });
                if (banquetTableType != null && fBanquetLabelText != null && mSpawn != null)
                {
                    h.Patch(mSpawn, postfix: new HarmonyMethod(me, nameof(PostBanquetSpawnSetup)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Building_BanquetTable eager Label failed: " + ex); }

            // 4. StaticCollections runtime reset + Building_AnimalDatabase.tickCounter ExposeData
            try
            {
                var scT = AccessTools.TypeByName("AlphaMemes.StaticCollections");
                if (scT != null)
                {
                    var dictFields = new[]
                    {
                        "artInTheMap", "artBeautyInTheMap", "reliquariesInTheMap", "deathrestCasketsInTheMap",
                        "draincasketsInTheMap", "megalithsInTheMap", "penMarkersInMap", "bathsAndShowersInTheMap",
                        "mapAndWateriness", "animaTreesInMap", "treesInMap",
                    }.Select(n => AccessTools.Field(scT, n)).Where(f => f != null).ToArray();
                    var fAnalyzed = AccessTools.Field(scT, "analyzedAnimals");
                    var fDbComp = AccessTools.Field(scT, "databaseCompletion");
                    Track2SMF.RegisterReset(() =>
                    {
                        for (int i = 0; i < dictFields.Length; i++)
                            Track2SMF.ClearFieldCollection(dictFields[i]);
                        try { fAnalyzed?.SetValue(null, new List<PawnKindDef>()); } catch { }
                        try { fDbComp?.SetValue(null, 0f); } catch { }
                    });
                    patched++;
                }

                var dbT = AccessTools.TypeByName("AlphaMemes.Building_AnimalDatabase");
                fDbTickCounter = dbT == null ? null : AccessTools.Field(dbT, "tickCounter");
                var mDbExpose = dbT == null ? null : AccessTools.DeclaredMethod(dbT, "ExposeData", Type.EmptyTypes);
                if (mDbExpose != null && fDbTickCounter != null)
                {
                    h.Patch(mDbExpose, postfix: new HarmonyMethod(me, nameof(PostAnimalDbExposeData)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "StaticCollections / AnimalDatabase failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static void PreStyleDialogSingle(object __instance, out (Thing thing, ThingStyleDef oldStyle) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null) return;
            var t = fSingleThing?.GetValue(__instance) as Thing;
            if (t != null) __state = (t, t.StyleDef);
        }

        private static void PostStyleDialogSingle((Thing thing, ThingStyleDef oldStyle) __state)
        {
            if (__state.thing == null || ReferenceEquals(__state.thing.StyleDef, __state.oldStyle)) return;
            var chosen = __state.thing.StyleDef;
            __state.thing.StyleDef = __state.oldStyle;
            if (__state.thing.Spawned && __state.thing.Map != null)
                __state.thing.DirtyMapMesh(__state.thing.Map);
            SyncApplyThingStyles(new List<Thing> { __state.thing }, new List<ThingStyleDef> { chosen });
        }

        private static void PreStyleDialogArea(object __instance, out List<(Thing thing, ThingStyleDef oldStyle)> __state)
            => CaptureMultiStyles(__instance, fAreaThings, out __state);

        private static void PreStyleDialogSwap(object __instance, out List<(Thing thing, ThingStyleDef oldStyle)> __state)
            => CaptureMultiStyles(__instance, fSwapThings, out __state);

        private static void CaptureMultiStyles(object dlg, FieldInfo field, out List<(Thing thing, ThingStyleDef oldStyle)> snap)
        {
            snap = null;
            if (!Wave3aUtil.InMpUi() || dlg == null || field == null) return;
            if (field.GetValue(dlg) is not IEnumerable<Thing> set) return;
            snap = new List<(Thing, ThingStyleDef)>();
            foreach (var t in set)
            {
                if (t != null && !t.Destroyed)
                    snap.Add((t, t.StyleDef));
            }
        }

        private static void PostStyleDialogMulti(List<(Thing thing, ThingStyleDef oldStyle)> __state)
        {
            if (__state == null || __state.Count == 0) return;
            List<Thing> changedThings = null;
            List<ThingStyleDef> changedStyles = null;
            for (int i = 0; i < __state.Count; i++)
            {
                var (t, oldStyle) = __state[i];
                if (t == null || t.Destroyed || ReferenceEquals(t.StyleDef, oldStyle)) continue;
                var newStyle = t.StyleDef;
                t.StyleDef = oldStyle;
                if (t.Spawned && t.Map != null) t.DirtyMapMesh(t.Map);
                (changedThings ??= new List<Thing>()).Add(t);
                (changedStyles ??= new List<ThingStyleDef>()).Add(newStyle);
            }
            if (changedThings != null && changedThings.Count > 0)
                SyncApplyThingStyles(changedThings, changedStyles);
        }

        private static void SyncApplyThingStyles(List<Thing> things, List<ThingStyleDef> styles)
        {
            if (things == null || styles == null || things.Count != styles.Count) return;
            for (int i = 0; i < things.Count; i++)
            {
                var t = things[i];
                if (t == null || t.Destroyed) continue;
                t.StyleDef = styles[i];
                if (t.Spawned && t.Map != null)
                    t.DirtyMapMesh(t.Map);
            }
        }

        private static void PreRitualDialogRand(Precept_Ritual __2, out (bool pushed, List<(object spawner, ThingDef oldStuff, List<ThingDef> oldOptions)> saved) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;
            List<(object, ThingDef, List<ThingDef>)> saved = null;
            if (__2?.outcomeEffect?.def != null && outcomeExtType != null && fOutcomeSpawners != null && fSpawnerStuffDef != null)
            {
                var ext = __2.outcomeEffect.def.modExtensions?.Find(e => outcomeExtType.IsInstanceOfType(e));
                if (ext != null && fOutcomeSpawners.GetValue(ext) is IList spawners)
                {
                    saved = new List<(object, ThingDef, List<ThingDef>)>(spawners.Count);
                    for (int i = 0; i < spawners.Count; i++)
                    {
                        var sp = spawners[i];
                        if (sp == null) continue;
                        var oldDef = fSpawnerStuffDef.GetValue(sp) as ThingDef;
                        var curOpts = fSpawnerStuffOptions?.GetValue(sp) as List<ThingDef>;
                        var copyOpts = curOpts != null ? new List<ThingDef>(curOpts) : null;
                        saved.Add((sp, oldDef, copyOpts));
                    }
                }
            }
            Rand.PushState(0);
            __state = (true, saved);
        }

        private static void FinRitualDialogRand((bool pushed, List<(object spawner, ThingDef oldStuff, List<ThingDef> oldOptions)> saved) __state)
        {
            if (__state.saved != null && fSpawnerStuffDef != null)
            {
                for (int i = 0; i < __state.saved.Count; i++)
                {
                    var entry = __state.saved[i];
                    fSpawnerStuffDef.SetValue(entry.spawner, entry.oldStuff);
                    if (fSpawnerStuffOptions != null)
                    {
                        if (entry.oldOptions == null)
                        {
                            fSpawnerStuffOptions.SetValue(entry.spawner, null);
                        }
                        else if (fSpawnerStuffOptions.GetValue(entry.spawner) is List<ThingDef> liveList)
                        {
                            liveList.Clear();
                            liveList.AddRange(entry.oldOptions);
                        }
                        else
                        {
                            fSpawnerStuffOptions.SetValue(entry.spawner, new List<ThingDef>(entry.oldOptions));
                        }
                    }
                }
            }
            if (__state.pushed)
                Rand.PopState();
        }

        private static void PostBanquetSpawnSetup(Building __instance, bool respawningAfterLoad)
        {
            if (!MP.IsInMultiplayer || respawningAfterLoad || __instance == null || banquetTableType == null || !banquetTableType.IsInstanceOfType(__instance))
                return;
            if ((fBanquetLabelText.GetValue(__instance) as string) == "")
            {
                _ = __instance.Label;
            }
        }

        private static void PostAnimalDbExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fDbTickCounter == null) return;
            int v = (int)fDbTickCounter.GetValue(__instance);
            Scribe_Values.Look(ref v, "mp_amAnimalDbTickCounter", 0, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fDbTickCounter.SetValue(__instance, v);
        }
    }

    // =========================================================================
    // 6. emitbreaker.mim.wh40k.weapons (MIMWH40kWeapons.dll)
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.weapons")]
    internal class FieldV2Wave3aMimWeapons
    {
        private const string Tag = "[MPCompat - Wave3A MIMWeapons] ";

        private static FieldInfo fAttackShocks, fAttackCaster;
        private static MethodInfo mBattleShockTest;
        private static FieldInfo fLinkedFoundFrame, fLinkedFoundTick, fLinkedFoundRoot, fLinkedFoundTarget, fLinkedFoundModel;
        private static MethodInfo mTryFindLink;
        private static readonly MethodInfo MOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        private static readonly MethodInfo MHostileTo = AccessTools.Method(typeof(FactionUtility), nameof(FactionUtility.HostileTo), new[] { typeof(Faction), typeof(Faction) });
        private static readonly MethodInfo MIsHostileToAnyRealPlayer = AccessTools.Method(typeof(FieldV2Wave3aMimWeapons), nameof(IsHostileToAnyRealPlayer));

        public FieldV2Wave3aMimWeapons(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aMimWeapons);
            var h = MpCompat.harmony;

            // 1. Skip save-time prunes (snapshot/restore Reference dict on Attack.Shocks so XML drops dead keys without mutating Host live dict)
            try
            {
                foreach (var target in new[]
                {
                    "MIM40kFactions.Weapons.ExplosionDamageCharacteristics:ExposeData",
                    "MIM40kFactions.Weapons.WeaponHitManager:ExposeData",
                    "MIM40kFactions.Weapons.VolkiteDeflagrate:ExposeData",
                    "MIM40kFactions.Weapons.WeaponAttackLifecycle:ExposeData",
                })
                {
                    if (FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(target, Type.EmptyTypes), "MIMWeapons " + target))
                        patched++;
                }
                var mAttackExpose = AccessTools.DeclaredMethod("MIM40kFactions.Weapons.WeaponAttackLifecycle+Attack:ExposeData", Type.EmptyTypes);
                if (mAttackExpose != null)
                {
                    h.Patch(mAttackExpose,
                        prefix: new HarmonyMethod(me, nameof(PreAttackExpose)),
                        finalizer: new HarmonyMethod(me, nameof(FinAttackExpose)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "save-prune skips failed: " + ex); }

            // 2. Sort Attack.Shocks by thingIDNumber in ResolveBattleShock
            try
            {
                var lifecycleT = AccessTools.TypeByName("MIM40kFactions.Weapons.WeaponAttackLifecycle");
                var attackT = lifecycleT == null ? null : AccessTools.Inner(lifecycleT, "Attack");
                var bsT = AccessTools.TypeByName("MIM40kFactions.Weapons.WeaponBattleShockSelection");
                fAttackShocks = attackT == null ? null : AccessTools.Field(attackT, "Shocks");
                fAttackCaster = attackT == null ? null : AccessTools.Field(attackT, "Caster");
                mBattleShockTest = bsT == null ? null : AccessTools.DeclaredMethod(bsT, "Test", new[] { typeof(Pawn), typeof(int), typeof(Thing) });
                var mResolve = lifecycleT == null ? null : AccessTools.DeclaredMethod(lifecycleT, "ResolveBattleShock");
                if (mResolve != null && fAttackShocks != null && fAttackCaster != null && mBattleShockTest != null)
                {
                    h.Patch(mResolve, prefix: new HarmonyMethod(me, nameof(PreResolveBattleShock)) { priority = Priority.First });
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "ResolveBattleShock sort failed: " + ex); }

            // 3. AssaultFire.CanShootNow & TurretSubWeapon multifaction IsPlayer
            try
            {
                var transOfPlayer = new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks));
                var mCanShoot = AccessTools.DeclaredMethod("MIM40kFactions.Weapons.AssaultFire:CanShootNow");
                if (mCanShoot != null) { h.Patch(mCanShoot, transpiler: transOfPlayer); patched++; }

                var turretSubT = AccessTools.TypeByName("MIM40kFactions.Weapons.TurretSubWeapon");
                if (turretSubT != null)
                {
                    var mValid = AccessTools.DeclaredMethod(turretSubT, "IsValidTarget");
                    var mFind = AccessTools.DeclaredMethod(turretSubT, "TryFindNewTarget");
                    if (mValid != null) { h.Patch(mValid, transpiler: transOfPlayer); patched++; }
                    if (mFind != null) { h.Patch(mFind, transpiler: new HarmonyMethod(me, nameof(TranspileHostileToAnyRealPlayer))); patched++; }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "AssaultFire / TurretSubWeapon multifaction failed: " + ex); }

            // 4. Verb_CastAbilityLinkedFire.TryFindShownLink drop Time.frameCount
            try
            {
                var linkedT = AccessTools.TypeByName("MIM40kFactions.Weapons.Verb_CastAbilityLinkedFire");
                if (linkedT != null)
                {
                    fLinkedFoundFrame = AccessTools.DeclaredField(linkedT, "foundFrame");
                    fLinkedFoundTick = AccessTools.DeclaredField(linkedT, "foundTick");
                    fLinkedFoundRoot = AccessTools.DeclaredField(linkedT, "foundRoot");
                    fLinkedFoundTarget = AccessTools.DeclaredField(linkedT, "foundTarget");
                    fLinkedFoundModel = AccessTools.DeclaredField(linkedT, "foundModel");
                    mTryFindLink = AccessTools.DeclaredMethod(linkedT, "TryFindLink");
                    var mShown = AccessTools.DeclaredMethod(linkedT, "TryFindShownLink");
                    if (mShown != null && mTryFindLink != null && fLinkedFoundTick != null)
                    {
                        h.Patch(mShown, prefix: new HarmonyMethod(me, nameof(PreTryFindShownLink)) { priority = Priority.First });
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Verb_CastAbilityLinkedFire failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static bool PreResolveBattleShock(object attack)
        {
            if (!MP.IsInMultiplayer || attack == null) return true;
            if (fAttackShocks.GetValue(attack) is not Dictionary<Pawn, int> shocks || shocks.Count == 0)
                return false;
            var caster = fAttackCaster.GetValue(attack) as Thing;
            var list = new List<KeyValuePair<Pawn, int>>(shocks.Count);
            foreach (var kv in shocks)
            {
                if (kv.Key != null && !kv.Key.Dead && !kv.Key.Destroyed)
                    list.Add(kv);
            }
            list.Sort((a, b) => a.Key.thingIDNumber.CompareTo(b.Key.thingIDNumber));
            for (int i = 0; i < list.Count; i++)
                mBattleShockTest.Invoke(null, new object[] { list[i].Key, -list[i].Value, caster });
            shocks.Clear();
            return false;
        }

        private static bool IsHostileToAnyRealPlayer(Faction f)
        {
            if (f == null) return false;
            if (!MP.IsInMultiplayer) return f.HostileTo(Faction.OfPlayer);
            var facs = Track2SMF.RealPlayerFactions();
            for (int i = 0; i < facs.Count; i++)
            {
                if (f.HostileTo(facs[i]))
                    return true;
            }
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspileHostileToAnyRealPlayer(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            for (int i = 0; i + 1 < list.Count; i++)
            {
                if (MOfPlayer != null && MHostileTo != null && list[i].Calls(MOfPlayer) && list[i + 1].Calls(MHostileTo))
                {
                    list[i].opcode = OpCodes.Nop;
                    list[i].operand = null;
                    list[i + 1].opcode = OpCodes.Call;
                    list[i + 1].operand = MIsHostileToAnyRealPlayer;
                }
            }
            return list;
        }

        private static void PreAttackExpose(object __instance, out List<DictionaryEntry> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fAttackShocks == null) return;
            __state = Wave3aUtil.SnapshotDict(fAttackShocks.GetValue(__instance) as IDictionary);
        }

        private static Exception FinAttackExpose(Exception __exception, object __instance, List<DictionaryEntry> __state)
        {
            if (__state != null && __instance != null && fAttackShocks != null)
                Wave3aUtil.RestoreDict(fAttackShocks.GetValue(__instance) as IDictionary, __state);
            return __exception;
        }

        private static bool PreTryFindShownLink(object __instance, IntVec3 root, LocalTargetInfo target, out Pawn model, ref bool __result)
        {
            model = null;
            if (!MP.IsInMultiplayer || __instance == null)
                return true;

            if (!MP.InInterface)
            {
                // Sim path: ALWAYS bypass frame/tick cache and invoke TryFindLink directly
                var args = new object[] { root, target, null };
                __result = (bool)mTryFindLink.Invoke(__instance, args);
                model = args[2] as Pawn;
                return false;
            }

            // UI path: read-only, never mutate verb cache fields
            int oldFrame = fLinkedFoundFrame != null ? (int)fLinkedFoundFrame.GetValue(__instance) : -1;
            int oldTick = (int)fLinkedFoundTick.GetValue(__instance);
            var oldRoot = (IntVec3)fLinkedFoundRoot.GetValue(__instance);
            var oldTarget = (LocalTargetInfo)fLinkedFoundTarget.GetValue(__instance);
            var oldModel = fLinkedFoundModel.GetValue(__instance) as Pawn;
            if (oldTick == (Find.TickManager?.TicksGame ?? -1) && oldRoot == root && oldTarget == target)
            {
                model = oldModel;
                __result = model != null;
                return false;
            }
            try
            {
                var args = new object[] { root, target, null };
                __result = (bool)mTryFindLink.Invoke(__instance, args);
                model = args[2] as Pawn;
                return false;
            }
            finally
            {
                if (fLinkedFoundFrame != null) fLinkedFoundFrame.SetValue(__instance, oldFrame);
                fLinkedFoundTick.SetValue(__instance, oldTick);
                fLinkedFoundRoot.SetValue(__instance, oldRoot);
                fLinkedFoundTarget.SetValue(__instance, oldTarget);
                fLinkedFoundModel.SetValue(__instance, oldModel);
            }
        }
    }

    // =========================================================================
    // 7. vanillaexpanded.gravship (VanillaGravshipExpanded.dll)
    //    Note: GameCondition_Comet.ThrowCometGlow is ALREADY patched in FieldV2GoreClockFixes.cs!
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship")]
    internal class FieldV2Wave3aVge1
    {
        private const string Tag = "[MPCompat - Wave3A VGE1] ";

        private static Type compMaintType;
        private static FieldInfo fMaintainables, fCompMaintenance, fCompMaintenanceEnabled, fMaintSensStat, fFuelData;

        public FieldV2Wave3aVge1(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aVge1);
            var h = MpCompat.harmony;

            // 1. CompGravMaintainable maintenanceEnabled toggle (lambda 1) + PostExposeData scribe
            try
            {
                compMaintType = AccessTools.TypeByName("VanillaGravshipExpanded.CompGravMaintainable");
                if (compMaintType != null)
                {
                    fCompMaintenance = AccessTools.Field(compMaintType, "maintenance");
                    fCompMaintenanceEnabled = AccessTools.Field(compMaintType, "maintenanceEnabled");
                    MpCompat.RegisterLambdaMethod(compMaintType, "CompGetGizmosExtra", 1);
                    patched++;
                    var mPostExpose = AccessTools.DeclaredMethod(compMaintType, "PostExposeData", Type.EmptyTypes);
                    if (mPostExpose != null && fCompMaintenanceEnabled != null)
                    {
                        h.Patch(mPostExpose, postfix: new HarmonyMethod(me, nameof(PostCompMaintExposeData)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "CompGravMaintainable toggle/expose failed: " + ex); }

            // 2. MaintenanceAndDeterioration_MapComponent.ChangeGlobalMaintenance deterministic HashSet sort
            try
            {
                var compT = AccessTools.TypeByName("VanillaGravshipExpanded.MaintenanceAndDeterioration_MapComponent");
                var defOfT = AccessTools.TypeByName("VanillaGravshipExpanded.VGEDefOf");
                fMaintainables = compT == null ? null : AccessTools.Field(compT, "maintainables_InMap");
                fMaintSensStat = defOfT == null ? null : AccessTools.Field(defOfT, "VGE_MaintenanceSensitivity");
                var mChange = compT == null ? null : AccessTools.DeclaredMethod(compT, "ChangeGlobalMaintenance", new[] { typeof(float), typeof(float) });
                if (mChange != null && fMaintainables != null && fCompMaintenance != null && fMaintSensStat != null)
                {
                    h.Patch(mChange, prefix: new HarmonyMethod(me, nameof(PreChangeGlobalMaintenance)) { priority = Priority.First });
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "ChangeGlobalMaintenance sort failed: " + ex); }

            // 3. FuelSpentData.ExposeData: snapshot/restore fuelData around Saving so dead Thing keys drop from XML without mutating Host live dict
            try
            {
                var fuelT = AccessTools.TypeByName("VanillaGravshipExpanded.FuelSpentData");
                fFuelData = fuelT == null ? null : AccessTools.Field(fuelT, "fuelData");
                var mFuelExpose = fuelT == null ? null : AccessTools.DeclaredMethod(fuelT, "ExposeData", Type.EmptyTypes);
                if (mFuelExpose != null && fFuelData != null)
                {
                    h.Patch(mFuelExpose,
                        prefix: new HarmonyMethod(me, nameof(PreFuelSpentExpose)),
                        finalizer: new HarmonyMethod(me, nameof(FinFuelSpentExpose)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "FuelSpentData save snapshot failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static void PostCompMaintExposeData(object __instance)
        {
            if (__instance == null || fCompMaintenanceEnabled == null) return;
            bool enabled = (bool)fCompMaintenanceEnabled.GetValue(__instance);
            Scribe_Values.Look(ref enabled, "mpCompat_maintenanceEnabled", true, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fCompMaintenanceEnabled.SetValue(__instance, enabled);
        }

        private static void PreFuelSpentExpose(object __instance, out List<DictionaryEntry> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fFuelData == null) return;
            __state = Wave3aUtil.SnapshotDict(fFuelData.GetValue(__instance) as IDictionary);
        }

        private static Exception FinFuelSpentExpose(Exception __exception, object __instance, List<DictionaryEntry> __state)
        {
            if (__state != null && __instance != null && fFuelData != null)
                Wave3aUtil.RestoreDict(fFuelData.GetValue(__instance) as IDictionary, __state);
            return __exception;
        }

        private static bool PreChangeGlobalMaintenance(object __instance, float amount, float chance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            if (fMaintainables.GetValue(__instance) is not HashSet<Thing> set || set.Count == 0)
                return false;
            var sensStat = fMaintSensStat.GetValue(null) as StatDef;
            var ordered = new List<Thing>(set);
            ordered.Sort((a, b) => (a?.thingIDNumber ?? -1).CompareTo(b?.thingIDNumber ?? -1));
            for (int i = 0; i < ordered.Count; i++)
            {
                var item = ordered[i];
                if (item == null || item.Destroyed) continue;
                if (Rand.Chance(chance))
                {
                    var comp = Wave3aUtil.FindCompOfType(item, compMaintType);
                    if (comp != null)
                    {
                        float cur = (float)fCompMaintenance.GetValue(comp);
                        float mult = sensStat != null ? item.GetStatValue(sensStat) : 1f;
                        fCompMaintenance.SetValue(comp, cur + amount * mult);
                    }
                }
            }
            return false;
        }
    }

    // =========================================================================
    // 8. vanillaexpanded.gravship2 (VanillaGravshipExpanded2.dll)
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship2")]
    internal class FieldV2Wave3aVge2
    {
        private const string Tag = "[MPCompat - Wave3A VGE2] ";

        private static MethodInfo mApplyForcedMissBuffs;

        public FieldV2Wave3aVge2(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aVge2);
            var h = MpCompat.harmony;

            // 1. GravshipThreatWorker.SpawnWarplatform synchronous map gen in MP + null-safe CameraDriver
            try
            {
                var workerT = AccessTools.TypeByName("VanillaGravshipExpanded2.GravshipThreatWorker");
                var mSpawn = workerT == null ? null : AccessTools.DeclaredMethod(workerT, "SpawnWarplatform");
                if (mSpawn != null)
                {
                    h.Patch(mSpawn, transpiler: new HarmonyMethod(typeof(Wave3aUtil), nameof(Wave3aUtil.TranspileInlineQueueLongEvent)));
                    patched++;
                    var lm = MpMethodUtil.GetLambda(workerT, "SpawnWarplatform", lambdaOrdinal: 0);
                    if (lm != null)
                    {
                        h.Patch(lm, transpiler: new HarmonyMethod(me, nameof(TranspileSafeSetRootPosAndSize)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "GravshipThreatWorker.SpawnWarplatform failed: " + ex); }

            // 2. Building_TurretGun_SpawnSetup_Patch.Postfix inline ApplyForcedMissRadiusBuffs
            try
            {
                var helperT = AccessTools.TypeByName("VanillaGravshipExpanded2.WarcomputerHelper");
                mApplyForcedMissBuffs = helperT == null ? null : AccessTools.DeclaredMethod(helperT, "ApplyForcedMissRadiusBuffs", new[] { typeof(Building_TurretGun) });
                var patchM = AccessTools.DeclaredMethod("VanillaGravshipExpanded2.Building_TurretGun_SpawnSetup_Patch:Postfix", new[] { typeof(Building_TurretGun) });
                if (patchM != null && mApplyForcedMissBuffs != null)
                {
                    h.Patch(patchM, prefix: new HarmonyMethod(me, nameof(PreTurretSpawnSetupPostfix)) { priority = Priority.First });
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Building_TurretGun_SpawnSetup_Patch failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static readonly MethodInfo MSetRootPosAndSize = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.SetRootPosAndSize), new[] { typeof(Vector3), typeof(float) });
        private static readonly MethodInfo MSafeSetRootPosAndSize = AccessTools.Method(typeof(FieldV2Wave3aVge2), nameof(SafeSetRootPosAndSize));

        private static void SafeSetRootPosAndSize(CameraDriver driver, Vector3 rootPos, float desiredSize)
        {
            if (driver != null)
                driver.SetRootPosAndSize(rootPos, desiredSize);
        }

        private static IEnumerable<CodeInstruction> TranspileSafeSetRootPosAndSize(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MSetRootPosAndSize != null && ci.Calls(MSetRootPosAndSize))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MSafeSetRootPosAndSize;
                }
                yield return ci;
            }
        }

        private static bool PreTurretSpawnSetupPostfix(Building_TurretGun __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            if (FieldV2NewModsUtil.IsRealPlayer(__instance.Faction))
                mApplyForcedMissBuffs.Invoke(null, new object[] { __instance });
            return false;
        }
    }

    // =========================================================================
    // 9. asunib.gravshipfleet (GravshipFleet.dll)
    // =========================================================================
    [MpCompatFor("asunib.gravshipfleet")]
    internal class FieldV2Wave3aGravshipFleet
    {
        private const string Tag = "[MPCompat - Wave3A GravshipFleet] ";

        private static Type carriersCompType, carriedShipType, desigHangarType;
        private static PropertyInfo pCarriersLive, pCarriedEngine;
        private static FieldInfo fCarriedCarrier, fDesHangarCarrier, fDesHangarAdd;
        private static MethodInfo mCarriersCarriedBy, mCarriersDeploy;

        public FieldV2Wave3aGravshipFleet(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aGravshipFleet);
            var h = MpCompat.harmony;

            // 1. WorldComponent_FleetCarriers.{CancelDock, OrderDock, Deploy}
            try
            {
                carriersCompType = AccessTools.TypeByName("GravshipFleet.WorldComponent_FleetCarriers");
                carriedShipType = AccessTools.TypeByName("GravshipFleet.CarriedShip");
                if (carriersCompType != null)
                {
                    pCarriersLive = AccessTools.Property(carriersCompType, "Live");
                    mCarriersCarriedBy = AccessTools.DeclaredMethod(carriersCompType, "CarriedBy", new[] { typeof(Building_GravEngine) });
                    mCarriersDeploy = AccessTools.DeclaredMethod(carriersCompType, "Deploy");
                    var mCancel = AccessTools.DeclaredMethod(carriersCompType, "CancelDock", new[] { typeof(Building_GravEngine) });
                    var mOrder = AccessTools.DeclaredMethod(carriersCompType, "OrderDock", new[] { typeof(Building_GravEngine), typeof(Building_GravEngine) });
                    if (mCancel != null) { MP.RegisterSyncMethod(mCancel); patched++; }
                    if (mOrder != null) { MP.RegisterSyncMethod(mOrder); patched++; }
                    if (mCarriersDeploy != null && carriedShipType != null)
                    {
                        fCarriedCarrier = AccessTools.Field(carriedShipType, "carrier");
                        pCarriedEngine = AccessTools.Property(carriedShipType, "Engine");
                        if (fCarriedCarrier != null && pCarriedEngine != null && pCarriersLive != null && mCarriersCarriedBy != null)
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncDeployCarriedShip));
                            h.Patch(mCarriersDeploy, prefix: new HarmonyMethod(me, nameof(PreCarriersDeploy)));
                            patched++;
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "WorldComponent_FleetCarriers sync failed: " + ex); }

            // 2. Designator_FleetHangar SyncWorker (no parameterless ctor -> shouldConstruct: false)
            try
            {
                desigHangarType = AccessTools.TypeByName("GravshipFleet.Designator_FleetHangar");
                if (desigHangarType != null)
                {
                    fDesHangarCarrier = AccessTools.Field(desigHangarType, "carrier");
                    fDesHangarAdd = AccessTools.Field(desigHangarType, "add");
                    if (fDesHangarCarrier != null && fDesHangarAdd != null)
                    {
                        MP.RegisterSyncWorker<Designator>(SyncDesignatorFleetHangar, desigHangarType, shouldConstruct: false);
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Designator_FleetHangar SyncWorker failed: " + ex); }

            // 3. Save-time prune skips (FleetRegistry, MapComponent_FleetHangars, WorldComponent_FleetHangarTransit)
            try
            {
                foreach (var target in new[]
                {
                    "GravshipFleet.FleetRegistry:ExposeData",
                    "GravshipFleet.MapComponent_FleetHangars:ExposeData",
                    "GravshipFleet.WorldComponent_FleetHangarTransit:ExposeData",
                })
                {
                    if (FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(target, Type.EmptyTypes), "GravshipFleet " + target))
                        patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "save-prune skips failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static bool PreCarriersDeploy(object c)
        {
            if (!Wave3aUtil.InMpUi() || c == null) return true;
            var carrier = fCarriedCarrier?.GetValue(c) as Building_GravEngine;
            var engine = pCarriedEngine?.GetValue(c) as Building_GravEngine;
            if (carrier != null && engine != null)
                SyncDeployCarriedShip(carrier, engine.thingIDNumber);
            return false;
        }

        private static void SyncDeployCarriedShip(Building_GravEngine carrier, int shipEngineThingId)
        {
            if (carrier == null || carrier.Destroyed || !carrier.Spawned) return;
            var live = pCarriersLive?.GetValue(null);
            if (live == null || mCarriersCarriedBy == null || mCarriersDeploy == null) return;
            if (mCarriersCarriedBy.Invoke(live, new object[] { carrier }) is not IList list) return;
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                var eng = item == null ? null : pCarriedEngine.GetValue(item) as Building_GravEngine;
                if (eng != null && eng.thingIDNumber == shipEngineThingId)
                {
                    mCarriersDeploy.Invoke(live, new[] { item });
                    return;
                }
            }
        }

        private static void SyncDesignatorFleetHangar(SyncWorker sync, ref Designator des)
        {
            if (sync.isWriting)
            {
                sync.Write(des == null ? null : fDesHangarCarrier.GetValue(des) as Building_GravEngine);
                sync.Write(des != null && (bool)fDesHangarAdd.GetValue(des));
            }
            else
            {
                var carrier = sync.Read<Building_GravEngine>();
                bool add = sync.Read<bool>();
                des = (Designator)Activator.CreateInstance(desigHangarType, new object[] { carrier, add });
            }
        }
    }

    // =========================================================================
    // 10. chaotic.rvinterior (VehicleInteriorFramework.dll)
    // =========================================================================
    [MpCompatFor("chaotic.rvinterior")]
    internal class FieldV2Wave3aRvInterior
    {
        private const string Tag = "[MPCompat - Wave3A RVInterior] ";

        private static PropertyInfo pSeatTransporter, pSeatSelThing, pSeatContainer;
        private static MethodInfo mSeatRemoveFromLord;
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MDesigGetMap = AccessTools.PropertyGetter(typeof(Designator), nameof(Designator.Map));

        public FieldV2Wave3aRvInterior(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aRvInterior);
            var h = MpCompat.harmony;

            // 1. ITab_ContentsRemoteSeat.{OnDropToLoadThing, OnDropThing}
            try
            {
                var tabT = AccessTools.TypeByName("RVwithPD.RemoteBox.ITab_ContentsRemoteSeat");
                if (tabT != null)
                {
                    pSeatTransporter = AccessTools.Property(tabT, "Transporter");
                    pSeatSelThing = AccessTools.Property(typeof(ITab), "SelThing");
                    pSeatContainer = AccessTools.Property(tabT, "container");
                    mSeatRemoveFromLord = AccessTools.DeclaredMethod(tabT, "RemovePawnFromLoadLord", new[] { typeof(Pawn) });
                    var mDropLoad = AccessTools.DeclaredMethod(tabT, "OnDropToLoadThing", new[] { typeof(TransferableOneWay), typeof(int) });
                    var mDropThing = AccessTools.DeclaredMethod(tabT, "OnDropThing", new[] { typeof(Thing), typeof(int) });

                    if (mDropLoad != null && pSeatTransporter != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRemoteSeatDropToLoad));
                        h.Patch(mDropLoad, prefix: new HarmonyMethod(me, nameof(PreRemoteSeatDropToLoad)) { priority = Priority.First });
                        patched++;
                    }
                    if (mSeatRemoveFromLord != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRemovePawnFromLoadLord));
                        h.Patch(mSeatRemoveFromLord, prefix: new HarmonyMethod(me, nameof(PreRemovePawnFromLoadLord)) { priority = Priority.First });
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "ITab_ContentsRemoteSeat sync failed: " + ex); }

            // 2. ConnectedEntityHolders.Available guard Find.CurrentMap in sim
            try
            {
                var mAvail = AccessTools.DeclaredMethod("VehicleInteriorFramework.ConnectedMaps.ConnectedEntityHolders:Available");
                if (mAvail != null)
                {
                    h.Patch(mAvail, prefix: new HarmonyMethod(me, nameof(PreConnectedHoldersAvailable)) { priority = Priority.First });
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "ConnectedEntityHolders.Available guard failed: " + ex); }

            // 3. Designator_InstantVifFixtureReinstall.CanDesignateCell Find.CurrentMap -> this.Map
            try
            {
                var mCanDes = AccessTools.DeclaredMethod("SimplePortalLib.Designator_InstantVifFixtureReinstall:CanDesignateCell", new[] { typeof(IntVec3) });
                if (mCanDes != null && MGetCurrentMap != null && MDesigGetMap != null)
                {
                    h.Patch(mCanDes, transpiler: new HarmonyMethod(me, nameof(TranspileDesignatorCurrentMap)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Designator_InstantVifFixtureReinstall failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static bool PreRemoteSeatDropToLoad(object __instance, TransferableOneWay t, int count)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || t == null) return true;
            var transporter = pSeatTransporter?.GetValue(__instance) as CompTransporter;
            if (transporter == null) return true;
            int anyThingId = t.AnyThing?.thingIDNumber ?? -1;
            SyncRemoteSeatDropToLoad(transporter, t.ThingDef, anyThingId, count);
            return false;
        }

        private static void SyncRemoteSeatDropToLoad(CompTransporter transporter, ThingDef def, int anyThingId, int count)
        {
            if (transporter == null || transporter.parent == null || transporter.parent.Destroyed || transporter.leftToLoad == null)
                return;
            TransferableOneWay found = null;
            for (int i = 0; i < transporter.leftToLoad.Count; i++)
            {
                var cand = transporter.leftToLoad[i];
                if (cand == null) continue;
                if (anyThingId >= 0 && cand.AnyThing != null && cand.AnyThing.thingIDNumber == anyThingId)
                {
                    found = cand;
                    break;
                }
                if (found == null && def != null && cand.ThingDef == def)
                    found = cand;
            }
            if (found == null) return;

            found.ForceTo(found.CountToTransfer - count);
            var map = transporter.parent.Map;
            if (map != null)
            {
                var pawns = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                {
                    if (pawns[i].CurJobDef == JobDefOf.HaulToTransporter
                        && pawns[i].jobs.curDriver is JobDriver_HaulToTransporter drv
                        && drv.Transporter == transporter
                        && drv.ThingToCarry != null
                        && drv.ThingToCarry.def == found.ThingDef)
                    {
                        pawns[i].jobs.EndCurrentJob(JobCondition.InterruptForced);
                    }
                }
            }
            if (transporter.leftToLoad.NullOrEmpty())
                transporter.CancelLoad();
            if (found.things != null)
            {
                for (int i = 0; i < found.things.Count; i++)
                {
                    if (found.things[i] is Pawn p)
                        RemovePawnFromLoadLordDirect(p);
                }
            }
        }

        private static bool PreRemovePawnFromLoadLord(Pawn pawn)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            if (pawn != null && !pawn.Destroyed)
                SyncRemovePawnFromLoadLord(pawn.thingIDNumber);
            return false;
        }

        private static void SyncRemovePawnFromLoadLord(int pawnThingId)
        {
            var p = Wave3aUtil.FindPawnByThingId(pawnThingId);
            if (p != null) RemovePawnFromLoadLordDirect(p);
        }

        private static void RemovePawnFromLoadLordDirect(Pawn pawn)
        {
            var lord = pawn?.GetLord();
            if (lord != null && lord.LordJob is LordJob_LoadAndEnterTransporters)
                lord.Notify_PawnLost(pawn, PawnLostCondition.LeftVoluntarily);
        }

        private static bool PreConnectedHoldersAvailable()
            => !MP.IsInMultiplayer || MP.InInterface;

        private static IEnumerable<CodeInstruction> TranspileDesignatorCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (ci.Calls(MGetCurrentMap))
                {
                    var ldThis = new CodeInstruction(OpCodes.Ldarg_0);
                    ldThis.labels.AddRange(ci.labels);
                    ci.labels.Clear();
                    yield return ldThis;
                    ci.opcode = OpCodes.Call;
                    ci.operand = MDesigGetMap;
                }
                yield return ci;
            }
        }
    }

    // =========================================================================
    // 11. ebsg.framework (EBSGFramework.dll)
    //     Note: CompShieldEquipment:Draw & HediffComp_Shield:Draw are ALREADY patched in FieldV2GoreClockFixes.cs!
    // =========================================================================
    [MpCompatFor("ebsg.framework")]
    internal class FieldV2Wave3aEbsg
    {
        private const string Tag = "[MPCompat - Wave3A EBSG] ";

        private static Type resGeneType, comaGeneType;
        private static FieldInfo fResPacksAllowed, fGizmoGene, fComaAutoWake;
        private static MethodInfo mComaWake;

        public FieldV2Wave3aEbsg(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aEbsg);
            var h = MpCompat.harmony;

            // 1. GeneGizmo_ResourceGene.DrawHeader resourcePacksAllowed sync
            try
            {
                resGeneType = AccessTools.TypeByName("EBSGFramework.ResourceGene");
                var gizmoT = AccessTools.TypeByName("EBSGFramework.GeneGizmo_ResourceGene");
                fResPacksAllowed = resGeneType == null ? null : AccessTools.Field(resGeneType, "resourcePacksAllowed");
                fGizmoGene = AccessTools.Field(typeof(GeneGizmo_Resource), "gene");
                var mDrawHeader = gizmoT == null ? null : AccessTools.DeclaredMethod(gizmoT, "DrawHeader");
                if (mDrawHeader != null && fResPacksAllowed != null && fGizmoGene != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncResourcePacksAllowed));
                    h.Patch(mDrawHeader,
                        prefix: new HarmonyMethod(me, nameof(PreDrawResourceHeader)),
                        postfix: new HarmonyMethod(me, nameof(PostDrawResourceHeader)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "GeneGizmo_ResourceGene sync failed: " + ex); }

            // 2. Gene_Coma Wake + autoWake sync
            try
            {
                comaGeneType = AccessTools.TypeByName("EBSGFramework.Gene_Coma");
                if (comaGeneType != null)
                {
                    fComaAutoWake = AccessTools.Field(comaGeneType, "autoWake");
                    mComaWake = AccessTools.DeclaredMethod(comaGeneType, "Wake", Type.EmptyTypes);
                    var lmAutoWake = MpMethodUtil.GetLambda(comaGeneType, "GetGizmos", lambdaOrdinal: 2);
                    if (mComaWake != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncComaWake));
                        h.Patch(mComaWake, prefix: new HarmonyMethod(me, nameof(PreComaWake)) { priority = Priority.First });
                        patched++;
                    }
                    if (lmAutoWake != null && fComaAutoWake != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncComaAutoWake));
                        h.Patch(lmAutoWake, prefix: new HarmonyMethod(me, nameof(PreComaAutoWake)));
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Gene_Coma sync failed: " + ex); }

            // 3. CompAbilityEffect_LongDistanceTeleport.Apply synchronous map gen in MP
            try
            {
                var mApply = AccessTools.DeclaredMethod("EBSGFramework.CompAbilityEffect_LongDistanceTeleport:Apply", new[] { typeof(GlobalTargetInfo) });
                if (mApply != null)
                {
                    h.Patch(mApply, transpiler: new HarmonyMethod(typeof(Wave3aUtil), nameof(Wave3aUtil.TranspileInlineQueueLongEvent)));
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "LongDistanceTeleport Apply failed: " + ex); }

            // 4. Reset all static EBSGCache_Component cache fields across EBSGFramework assembly
            try
            {
                var cacheCompT = AccessTools.TypeByName("EBSGFramework.EBSGCache_Component");
                if (cacheCompT != null)
                {
                    var cacheFields = new List<FieldInfo>();
                    foreach (var t in cacheCompT.Assembly.GetTypes())
                    {
                        foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            if (f.FieldType == cacheCompT)
                                cacheFields.Add(f);
                        }
                    }
                    if (cacheFields.Count > 0)
                    {
                        Track2SMF.RegisterReset(() =>
                        {
                            for (int i = 0; i < cacheFields.Count; i++)
                            {
                                try { cacheFields[i].SetValue(null, null); } catch { }
                            }
                        });
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "EBSGCache_Component reset registration failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static void PreDrawResourceHeader(object __instance, out (Gene gene, bool oldVal) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null) return;
            if (fGizmoGene.GetValue(__instance) is Gene g && resGeneType.IsInstanceOfType(g))
                __state = (g, (bool)fResPacksAllowed.GetValue(g));
        }

        private static void PostDrawResourceHeader((Gene gene, bool oldVal) __state)
        {
            if (__state.gene == null) return;
            bool cur = (bool)fResPacksAllowed.GetValue(__state.gene);
            if (cur == __state.oldVal) return;
            fResPacksAllowed.SetValue(__state.gene, __state.oldVal);
            if (__state.gene.pawn != null && __state.gene.def != null)
                SyncResourcePacksAllowed(__state.gene.pawn, __state.gene.def, cur);
        }

        private static void SyncResourcePacksAllowed(Pawn pawn, GeneDef geneDef, bool allowed)
        {
            if (pawn?.genes == null || geneDef == null || resGeneType == null) return;
            var g = pawn.genes.GetGene(geneDef);
            if (g != null && resGeneType.IsInstanceOfType(g))
                fResPacksAllowed.SetValue(g, allowed);
        }

        private static bool PreComaWake(Gene __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.pawn == null || __instance.def == null) return true;
            SyncComaWake(__instance.pawn, __instance.def);
            return false;
        }

        private static void SyncComaWake(Pawn pawn, GeneDef geneDef)
        {
            if (pawn?.genes == null || geneDef == null || comaGeneType == null || mComaWake == null) return;
            var g = pawn.genes.GetGene(geneDef);
            if (g != null && comaGeneType.IsInstanceOfType(g))
                mComaWake.Invoke(g, null);
        }

        private static bool PreComaAutoWake(Gene __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.pawn == null || __instance.def == null) return true;
            bool cur = (bool)fComaAutoWake.GetValue(__instance);
            SyncComaAutoWake(__instance.pawn, __instance.def, !cur);
            return false;
        }

        private static void SyncComaAutoWake(Pawn pawn, GeneDef geneDef, bool autoWake)
        {
            if (pawn?.genes == null || geneDef == null || comaGeneType == null) return;
            var g = pawn.genes.GetGene(geneDef);
            if (g != null && comaGeneType.IsInstanceOfType(g))
                fComaAutoWake.SetValue(g, autoWake);
        }
    }

    // =========================================================================
    // 12. lee4733.tyranid (TyrannocyteRaid + BossFightRules + Subterranean + BossSave)
    // =========================================================================
    [MpCompatFor("lee4733.tyranid")]
    internal class FieldV2Wave3aTyranid
    {
        private const string Tag = "[MPCompat - Wave3A Tyranid] ";

        private static MethodInfo mIgnoreWealth;

        public FieldV2Wave3aTyranid(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2Wave3aTyranid);
            var h = MpCompat.harmony;

            // 1. TyrannocyteRaidUtility.GetEffectivePlayerHomeWealth deterministic fallback (drop Find.CurrentMap)
            try
            {
                var raidUtilT = AccessTools.TypeByName("Tyranid_TyrannocyteRaid.TyrannocyteRaidUtility");
                if (raidUtilT != null)
                {
                    mIgnoreWealth = AccessTools.DeclaredMethod(raidUtilT, "IgnoreTyranidWealthRequirements", Type.EmptyTypes);
                    var mWealth = AccessTools.DeclaredMethod(raidUtilT, "GetEffectivePlayerHomeWealth", new[] { typeof(Map) });
                    if (mWealth != null)
                    {
                        h.Patch(mWealth, prefix: new HarmonyMethod(me, nameof(PreGetEffectivePlayerHomeWealth)) { priority = Priority.First });
                        patched++;
                    }
                }
            }
            catch (Exception ex) { Log.Error(Tag + "TyrannocyteRaidUtility wealth fallback failed: " + ex); }

            // 2. Reset TyranidBossFightRulesRuntime (3 sets) & TyranidSubterraneanRegistry.MoversByMap
            try
            {
                var rulesT = AccessTools.TypeByName("Tyranid_BossFightRules.TyranidBossFightRulesRuntime");
                var fCascade = rulesT == null ? null : AccessTools.Field(rulesT, "activeCascadeMapIds");
                var fCapMaps = rulesT == null ? null : AccessTools.Field(rulesT, "activeMoveSpeedCapMaps");
                var fCapPawns = rulesT == null ? null : AccessTools.Field(rulesT, "moveSpeedCappedPawns");

                var subT = AccessTools.TypeByName("Tyranid_Subterranean.TyranidSubterraneanRegistry");
                var fMovers = subT == null ? null : AccessTools.Field(subT, "MoversByMap");

                if (fCascade != null || fCapMaps != null || fCapPawns != null || fMovers != null)
                {
                    Track2SMF.RegisterReset(() =>
                    {
                        Track2SMF.ClearFieldCollection(fCascade);
                        Track2SMF.ClearFieldCollection(fCapMaps);
                        Track2SMF.ClearFieldCollection(fCapPawns);
                        Track2SMF.ClearFieldCollection(fMovers);
                    });
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "Static cache resets failed: " + ex); }

            // 3. Skip TyranidChaosSaveFlow.StartBossSession in MP
            try
            {
                var mStart = AccessTools.DeclaredMethod("TyranidChaosBoss.TyranidChaosSaveFlow:StartBossSession", new[] { typeof(Quest) });
                if (mStart != null)
                {
                    h.Patch(mStart, prefix: new HarmonyMethod(me, nameof(SkipInMp)) { priority = Priority.First });
                    patched++;
                }
            }
            catch (Exception ex) { Log.Error(Tag + "TyranidChaosSaveFlow.StartBossSession skip failed: " + ex); }

            Log.Message($"{Tag}installed {patched} hooks.");
        }

        private static bool PreGetEffectivePlayerHomeWealth(Map targetMap, ref float __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (mIgnoreWealth != null && (bool)mIgnoreWealth.Invoke(null, null))
            {
                __result = float.MaxValue;
                return false;
            }
            if (targetMap != null && targetMap.IsPlayerHome && targetMap.wealthWatcher != null)
            {
                __result = targetMap.wealthWatcher.WealthTotal;
                return false;
            }
            float maxWealth = 0f;
            var maps = Find.Maps;
            if (maps != null)
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m != null && m.IsPlayerHome && m.wealthWatcher != null)
                    {
                        float w = m.wealthWatcher.WealthTotal;
                        if (w > maxWealth) maxWealth = w;
                    }
                }
            }
            __result = maxWealth;
            return false;
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }
}
