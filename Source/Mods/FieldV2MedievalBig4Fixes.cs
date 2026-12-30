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
    // Shared Wave 2B helper: skip live-collection/field mutations inside
    // `if (Scribe.mode == LoadSaveMode.Saving)` blocks during MP saving.
    // Only replaces `ldsfld Scribe.mode` immediately followed by `ldc.i4.1`
    // (LoadSaveMode.Saving) + branch/ceq, leaving LoadingVars / PostLoadInit
    // and inner Scribe_*.Look calls completely untouched.
    // =========================================================================
    internal static class FieldV2SavePruneUtil
    {
        private static readonly FieldInfo ScribeModeField = AccessTools.Field(typeof(Scribe), nameof(Scribe.mode));
        private static readonly MethodInfo SkipSavingHelper = AccessTools.Method(typeof(FieldV2SavePruneUtil), nameof(ScribeModeSkipSavingInMp));

        internal static LoadSaveMode ScribeModeSkipSavingInMp()
            => (MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving) ? LoadSaveMode.Inactive : Scribe.mode;

        internal static IEnumerable<CodeInstruction> SkipSavingPruneTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 0; i + 2 < list.Count; i++)
            {
                if (list[i].opcode == OpCodes.Ldsfld && ReferenceEquals(list[i].operand, ScribeModeField)
                    && IsLoadInt1(list[i + 1])
                    && IsSavingCompare(list[i + 2].opcode))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = SkipSavingHelper;
                    replaced++;
                }
            }
            if (replaced == 0)
                Log.Warning($"[MPCompat - Wave2B] SkipSavingPruneTranspiler matched 0 sites in {original?.FullDescription()}");
            return list;
        }

        private static bool IsLoadInt1(CodeInstruction ci)
        {
            if (ci.opcode == OpCodes.Ldc_I4_1) return true;
            if ((ci.opcode == OpCodes.Ldc_I4 || ci.opcode == OpCodes.Ldc_I4_S) && ci.operand != null)
            {
                try { return Convert.ToInt32(ci.operand) == (int)LoadSaveMode.Saving; }
                catch { return false; }
            }
            return false;
        }

        private static bool IsSavingCompare(OpCode op)
            => op == OpCodes.Bne_Un || op == OpCodes.Bne_Un_S || op == OpCodes.Beq || op == OpCodes.Beq_S || op == OpCodes.Ceq;

        internal static bool PatchSkipSavingPrune(MethodBase exposeData, string label)
        {
            if (exposeData == null)
            {
                Log.Warning($"[MPCompat - Wave2B] SkipSavingPrune target missing: {label}");
                return false;
            }
            return Track2SMF.Patch(exposeData, typeof(FieldV2SavePruneUtil),
                transpiler: nameof(SkipSavingPruneTranspiler), label: label);
        }

        internal static ChoiceLetter FindChoiceLetterById(int letterId, Type expectedType)
        {
            var letters = Find.LetterStack?.LettersListForReading;
            if (letters == null) return null;
            for (int i = 0; i < letters.Count; i++)
            {
                if (letters[i] is ChoiceLetter cl && cl.ID == letterId
                    && (expectedType == null || expectedType.IsInstanceOfType(cl)))
                    return cl;
            }
            return null;
        }
    }

    // =========================================================================
    // 1. forti.rimmarket (RimMarket.dll)
    // =========================================================================
    [MpCompatFor("forti.rimmarket")]
    internal class FieldV2RimMarket
    {
        private const string Tag = "[MPCompat - RimMarket] ";

        private static Type marketMgrType, stallType, markerType, spotType, compStallType,
            compQuarterType, designatorType, stallVisitType, slaveAuctionType, awayStallType,
            greatFairType, wantedOfferType, stallOrderType, dialogColonyStallType,
            dialogAwayGoodsType, choiceConvoyType, convoyType;

        private static MethodInfo mMgrInstance, mVisitById, mAuctionFor, mAwayStallFor,
            mFairOn, mNoticeGetter, mOrderFor, mPasteOrders, mWantedPost, mNextFeeMode,
            mConvoyArriveNow;

        private static FieldInfo fNextRep, fNextAway, fNextFair, fNextPatrol,
            fCooldowns, fWaitingSince, fWaitingReason, fMgrNewsSeen, fModSettingsNewsSeen,
            fDesQuarter, fDesAdd, fVisitId, fAuctionVisitId, fAwayCaravan, fFairMap, fOfferId,
            fNoticeOffers, fOrderDef, fOrderToSell, fOrderPriceFactor, fOrderSold,
            fOrderQuality, fOrderRefill, fOrderReserve,
            fColonyDialogStall, fRowDef, fRowRefill, fRowReserve, fRowPrice,
            fAwayDialogStall, fAwayStallKeep,
            fMarkerHidden, fMarkerOpen, fMarkerFeeMode, fMarkerDispThis,
            fConvoyLetterConvoy, fConvoyWaitingSince, fConvoyLetIn;

        private static Type rimMarketModType;
        private static PropertyInfo pConvoyWaiting, pRimMarketSettings;

        public FieldV2RimMarket(ModContentPack mod)
        {
            try
            {
                marketMgrType         = AccessTools.TypeByName("RimMarket.Market.MarketManager");
                stallType             = AccessTools.TypeByName("RimMarket.Buildings.Building_MarketStall");
                markerType            = AccessTools.TypeByName("RimMarket.Buildings.Building_MarketMarker");
                spotType              = AccessTools.TypeByName("RimMarket.Buildings.Building_MarketSpot");
                compStallType         = AccessTools.TypeByName("RimMarket.Buildings.CompMarketStall");
                compQuarterType       = AccessTools.TypeByName("RimMarket.Buildings.CompMarketQuarter");
                designatorType        = AccessTools.TypeByName("RimMarket.Buildings.Designator_MarketArea");
                stallVisitType        = AccessTools.TypeByName("RimMarket.Market.StallVisit");
                slaveAuctionType      = AccessTools.TypeByName("RimMarket.Auction.SlaveAuction");
                awayStallType         = AccessTools.TypeByName("RimMarket.Away.AwayStall");
                greatFairType         = AccessTools.TypeByName("RimMarket.Fair.GreatFair");
                wantedOfferType       = AccessTools.TypeByName("RimMarket.Orders.WantedOffer");
                stallOrderType        = AccessTools.TypeByName("RimMarket.Buildings.StallOrder");
                dialogColonyStallType = AccessTools.TypeByName("RimMarket.UI.Dialog_ColonyStall");
                dialogAwayGoodsType   = AccessTools.TypeByName("RimMarket.UI.Dialog_AwayStallGoods");
                choiceConvoyType      = AccessTools.TypeByName("RimMarket.Routes.ChoiceLetter_ConvoyBlocked");
                convoyType            = AccessTools.TypeByName("RimMarket.Routes.TradeConvoy");

                if (marketMgrType == null)
                {
                    Log.Warning(Tag + "RimMarket.Market.MarketManager not found; skipped.");
                    return;
                }

                var me = typeof(FieldV2RimMarket);

                mMgrInstance     = AccessTools.PropertyGetter(marketMgrType, "Instance");
                mVisitById       = AccessTools.DeclaredMethod(marketMgrType, "VisitById", new[] { typeof(int) });
                mAuctionFor      = AccessTools.DeclaredMethod(marketMgrType, "AuctionFor", new[] { typeof(int) });
                mAwayStallFor    = AccessTools.DeclaredMethod(marketMgrType, "AwayStallFor", new[] { typeof(Caravan) });
                mNoticeGetter    = AccessTools.PropertyGetter(marketMgrType, "Notice");
                mFairOn          = AccessTools.DeclaredMethod("RimMarket.Fair.FairUtility:On", new[] { typeof(Map) });
                mOrderFor        = stallType == null ? null : AccessTools.DeclaredMethod(stallType, "OrderFor", new[] { typeof(ThingDef) });
                mPasteOrders     = stallType == null ? null : AccessTools.DeclaredMethod(stallType, "PasteOrders");
                mWantedPost      = AccessTools.DeclaredMethod("RimMarket.Orders.WantedUtility:Post");
                mNextFeeMode     = markerType == null ? null : AccessTools.DeclaredMethod(markerType, "NextFeeMode", new[] { typeof(int) });
                mConvoyArriveNow = convoyType == null ? null : AccessTools.DeclaredMethod(convoyType, "ArriveNow", Type.EmptyTypes);

                fNextRep       = AccessTools.Field(marketMgrType, "nextReputationTick");
                fNextAway      = AccessTools.Field(marketMgrType, "nextAwayTick");
                fNextFair      = AccessTools.Field(marketMgrType, "nextFairTick");
                fNextPatrol    = AccessTools.Field(marketMgrType, "nextPatrolTick");
                fCooldowns     = AccessTools.Field(marketMgrType, "cooldowns");
                fWaitingSince  = AccessTools.Field(marketMgrType, "waitingSince");
                fWaitingReason = AccessTools.Field(marketMgrType, "waitingReason");
                fMgrNewsSeen   = AccessTools.Field(marketMgrType, "newsSeen");
                rimMarketModType   = AccessTools.TypeByName("RimMarket.RimMarketMod");
                pRimMarketSettings = rimMarketModType == null ? null : AccessTools.Property(rimMarketModType, "Settings");
                var rmSettingsType = AccessTools.TypeByName("RimMarket.RimMarketSettings");
                fModSettingsNewsSeen = rmSettingsType == null ? null : AccessTools.Field(rmSettingsType, "newsSeen");

                fDesQuarter     = designatorType == null ? null : AccessTools.Field(designatorType, "quarter");
                fDesAdd         = designatorType == null ? null : AccessTools.Field(designatorType, "add");
                fVisitId        = stallVisitType == null ? null : AccessTools.Field(stallVisitType, "id");
                fAuctionVisitId = slaveAuctionType == null ? null : AccessTools.Field(slaveAuctionType, "visitId");
                fAwayCaravan    = awayStallType == null ? null : AccessTools.Field(awayStallType, "caravan");
                fFairMap        = greatFairType == null ? null : AccessTools.Field(greatFairType, "map");
                fOfferId        = wantedOfferType == null ? null : AccessTools.Field(wantedOfferType, "id");
                var noticeType  = AccessTools.TypeByName("RimMarket.Orders.WantedNotice");
                fNoticeOffers   = noticeType == null ? null : AccessTools.Field(noticeType, "offers");

                if (stallOrderType != null)
                {
                    fOrderDef         = AccessTools.Field(stallOrderType, "def");
                    fOrderToSell      = AccessTools.Field(stallOrderType, "toSell");
                    fOrderPriceFactor = AccessTools.Field(stallOrderType, "priceFactor");
                    fOrderSold        = AccessTools.Field(stallOrderType, "sold");
                    fOrderQuality     = AccessTools.Field(stallOrderType, "quality");
                    fOrderRefill      = AccessTools.Field(stallOrderType, "refill");
                    fOrderReserve     = AccessTools.Field(stallOrderType, "reserve");
                }

                if (dialogColonyStallType != null)
                {
                    fColonyDialogStall = AccessTools.Field(dialogColonyStallType, "stall");
                    var rowType = AccessTools.Inner(dialogColonyStallType, "Row");
                    if (rowType != null)
                    {
                        fRowDef     = AccessTools.Field(rowType, "def");
                        fRowRefill  = AccessTools.Field(rowType, "refill");
                        fRowReserve = AccessTools.Field(rowType, "reserve");
                        fRowPrice   = AccessTools.Field(rowType, "price");
                    }
                }

                fAwayDialogStall = dialogAwayGoodsType == null ? null : AccessTools.Field(dialogAwayGoodsType, "stall");
                fAwayStallKeep   = awayStallType == null ? null : AccessTools.Field(awayStallType, "keep");

                if (markerType != null)
                {
                    fMarkerHidden  = AccessTools.Field(markerType, "markerHidden");
                    fMarkerOpen    = AccessTools.Field(markerType, "open");
                    fMarkerFeeMode = AccessTools.Field(markerType, "feeMode");
                }

                if (choiceConvoyType != null)
                    fConvoyLetterConvoy = AccessTools.Field(choiceConvoyType, "convoy");
                if (convoyType != null)
                {
                    fConvoyWaitingSince = AccessTools.Field(convoyType, "waitingSince");
                    fConvoyLetIn        = AccessTools.Field(convoyType, "letIn");
                    pConvoyWaiting      = AccessTools.Property(convoyType, "Waiting");
                }

                // 1. Rand isolation for view-gated ticks & UI
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod("RimMarket.Fair.MapComponent_MarketShow:Petals", new[] { typeof(int) }), "RimMarket Petals");
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod("RimMarket.Fair.MapComponent_MarketShow:Fire", new[] { typeof(int) }), "RimMarket Fire");
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod("RimMarket.UI.Dialog_StallAwning:DrawButtons", new[] { typeof(Rect) }), "RimMarket DrawButtons");
                var criesType = AccessTools.TypeByName("RimMarket.Market.MerchantCries");
                if (criesType != null)
                {
                    if (stallVisitType != null)
                        Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(criesType, "TryCry", new[] { stallVisitType }), "RimMarket MerchantCries.TryCry(StallVisit)");
                    if (stallType != null)
                        Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(criesType, "TryCry", new[] { stallType, typeof(Pawn) }), "RimMarket MerchantCries.TryCry(Stall,Pawn)");
                }

                // 2. SyncWorkers
                if (designatorType != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorMarketArea, designatorType, shouldConstruct: false);
                if (stallVisitType != null)
                    MP.RegisterSyncWorker<object>(SyncStallVisit, stallVisitType, shouldConstruct: false);
                if (slaveAuctionType != null)
                    MP.RegisterSyncWorker<object>(SyncSlaveAuction, slaveAuctionType, shouldConstruct: false);
                if (awayStallType != null)
                    MP.RegisterSyncWorker<object>(SyncAwayStall, awayStallType, shouldConstruct: false);
                if (greatFairType != null)
                    MP.RegisterSyncWorker<object>(SyncGreatFair, greatFairType, shouldConstruct: false);
                if (wantedOfferType != null)
                    MP.RegisterSyncWorker<object>(SyncWantedOffer, wantedOfferType, shouldConstruct: false);
                if (stallOrderType != null)
                    MP.RegisterSyncWorker<object>(SyncStallOrder, stallOrderType, shouldConstruct: true);

                // 3. Direct SyncMethod registrations
                RegIfFound(marketMgrType, "TryHaggle");
                RegIfFound(marketMgrType, "CloseMarket");
                RegIfFound(marketMgrType, "PlayerBid");
                RegIfFound(marketMgrType, "ConsignAll");
                RegIfFound(marketMgrType, "SetFairInvited");
                RegIfFound(marketMgrType, "SetInnPrice");
                RegIfFound(marketMgrType, "EndAwayStall");
                RegIfFound(marketMgrType, "RememberAwayKeep");
                RegIfFound(stallType, "SetColonyStall");
                RegIfFound(stallType, "SetRoof");
                RegIfFound(stallType, "SetOrder");
                RegIfFound(compStallType, "SwapSide");
                RegIfFound(AccessTools.TypeByName("RimMarket.Inn.CompInnBed"), "SetInn");
                RegIfFound(AccessTools.TypeByName("RimMarket.Fair.FairUtility"), "Announce");
                RegIfFound(AccessTools.TypeByName("RimMarket.Fair.FairUtility"), "Cancel");
                RegIfFound(AccessTools.TypeByName("RimMarket.Away.AwayStallUtility"), "SetKept");
                var wantedUtil = AccessTools.TypeByName("RimMarket.Orders.WantedUtility");
                RegIfFound(wantedUtil, "Withdraw");
                RegIfFound(wantedUtil, "Haggle");
                RegIfFound(wantedUtil, "Accept");
                var marketUtil = AccessTools.TypeByName("RimMarket.Market.MarketUtility");
                RegIfFound(marketUtil, "StartTradeJob");
                RegIfFound(marketUtil, "MakeRounds");

                // PasteOrders (IReadOnlyList<StallOrder> -> native parallel lists) & WantedUtility.Post (List<ThingDefCountClass> -> parallel lists)
                if (mPasteOrders != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncPasteOrders));
                    Track2SMF.Patch(mPasteOrders, me, prefix: nameof(PrePasteOrders), prefixPriority: Priority.First, label: "RimMarket PasteOrders");
                }
                if (mWantedPost != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncWantedPost));
                    Track2SMF.Patch(mWantedPost, me, prefix: nameof(PreWantedPost), prefixPriority: Priority.First, label: "RimMarket WantedUtility.Post");
                }

                // 4. Gizmo lambdas
                // Building_MarketMarker.GetGizmos [debugId=24]: <>c__DisplayClass24_0 b__2 (markerHidden), b__4 (open), b__5 (feeMode)
                if (markerType != null)
                {
                    var dc24 = AccessTools.Inner(markerType, "<>c__DisplayClass24_0");
                    fMarkerDispThis = dc24 == null ? null : AccessTools.Field(dc24, "<>4__this");
                    var mHid  = dc24 == null ? null : AccessTools.DeclaredMethod(dc24, "<GetGizmos>b__2");
                    var mOpen = dc24 == null ? null : AccessTools.DeclaredMethod(dc24, "<GetGizmos>b__4");
                    var mFee  = dc24 == null ? null : AccessTools.DeclaredMethod(dc24, "<GetGizmos>b__5");
                    if (fMarkerDispThis != null && mHid != null && mOpen != null && mFee != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncMarkerGizmo));
                        Track2SMF.Patch(mHid,  me, prefix: nameof(PreMarkerToggleHidden), prefixPriority: Priority.First, label: "RimMarket Marker.Hidden");
                        Track2SMF.Patch(mOpen, me, prefix: nameof(PreMarkerToggleOpen),   prefixPriority: Priority.First, label: "RimMarket Marker.Open");
                        Track2SMF.Patch(mFee,  me, prefix: nameof(PreMarkerCycleFee),     prefixPriority: Priority.First, label: "RimMarket Marker.FeeMode");
                    }
                    else
                    {
                        Log.Error(Tag + "Building_MarketMarker.<>c__DisplayClass24_0 gizmo lambdas not found.");
                    }
                }

                // Building_MarketSpot.GetGizmos [debugId=4]: direct lambda <GetGizmos>b__4_1 (spotHidden)
                if (spotType != null)
                    MpCompat.RegisterLambdaMethod(spotType, "GetGizmos", 1);

                // ChoiceLetter_ConvoyBlocked [debugId=6]: direct lambdas b__6_0 (LetIn), b__6_1 (KeepWaiting)
                // Pass (letterId, convoy, letIn) so sim runs identically on ALL peers even if letter == null!
                if (choiceConvoyType != null)
                {
                    var mLetIn = AccessTools.DeclaredMethod(choiceConvoyType, "<get_Choices>b__6_0");
                    var mWait  = AccessTools.DeclaredMethod(choiceConvoyType, "<get_Choices>b__6_1");
                    if (mLetIn != null && mWait != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncConvoyBlockedChoice));
                        Track2SMF.Patch(mLetIn, me, prefix: nameof(PreConvoyLetIn),       prefixPriority: Priority.First, label: "RimMarket ConvoyBlocked.LetIn");
                        Track2SMF.Patch(mWait,  me, prefix: nameof(PreConvoyKeepWaiting), prefixPriority: Priority.First, label: "RimMarket ConvoyBlocked.KeepWaiting");
                    }
                    else
                    {
                        Log.Error(Tag + "ChoiceLetter_ConvoyBlocked.<get_Choices>b__6_0/1 not found.");
                    }
                }

                // 5. Dialog_ColonyStall SetRefill / SetReserve / SetPrice + Dialog_AwayStallGoods keep.Clear()
                if (dialogColonyStallType != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncColonyStallOrderField));
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dialogColonyStallType, "SetRefill"),  me, prefix: nameof(PreSetRefill),  prefixPriority: Priority.First, label: "RimMarket Dialog_ColonyStall.SetRefill");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dialogColonyStallType, "SetReserve"), me, prefix: nameof(PreSetReserve), prefixPriority: Priority.First, label: "RimMarket Dialog_ColonyStall.SetReserve");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dialogColonyStallType, "SetPrice"),   me, prefix: nameof(PreSetPrice),   prefixPriority: Priority.First, label: "RimMarket Dialog_ColonyStall.SetPrice");
                }
                if (dialogAwayGoodsType != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncClearAwayKeep));
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dialogAwayGoodsType, "DoWindowContents", new[] { typeof(Rect) }),
                        me, transpiler: nameof(TranspileAwayGoodsDoWindow), label: "RimMarket Dialog_AwayStallGoods.DoWindowContents");
                }

                // 6. Scribe missing MarketManager tick timers + skip Save-time prunes + TrimStock joinpoint guard + MarketNews guard
                var mMgrExpose = AccessTools.DeclaredMethod(marketMgrType, "ExposeData", Type.EmptyTypes);
                if (mMgrExpose != null)
                {
                    FieldV2SavePruneUtil.PatchSkipSavingPrune(mMgrExpose, "RimMarket MarketManager.ExposeData");
                    Track2SMF.Patch(mMgrExpose, me, postfix: nameof(PostMarketManagerExposeData), label: "RimMarket MarketManager.ExposeData postfix");
                }
                if (convoyType != null)
                    FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(convoyType, "ExposeData", Type.EmptyTypes), "RimMarket TradeConvoy.ExposeData");
                var battleType = AccessTools.TypeByName("RimMarket.Routes.ConvoyBattle");
                if (battleType != null)
                    FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(battleType, "ExposeData", Type.EmptyTypes), "RimMarket ConvoyBattle.ExposeData");
                if (choiceConvoyType != null)
                    FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(choiceConvoyType, "ExposeData", Type.EmptyTypes), "RimMarket ChoiceLetter_ConvoyBlocked.ExposeData");

                if (stallType != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(stallType, "TrimStock", Type.EmptyTypes),
                        me, prefix: nameof(PreTrimStockGuard), prefixPriority: Priority.First, label: "RimMarket Building_MarketStall.TrimStock");

                MP.RegisterSyncMethod(me, nameof(SyncMarkNewsSeen));
                Track2SMF.Patch(AccessTools.DeclaredMethod("RimMarket.UI.Dialog_MarketNews:PreClose", Type.EmptyTypes),
                    me, prefix: nameof(PreNewsClose), prefixPriority: Priority.First, label: "RimMarket Dialog_MarketNews.PreClose");

                // 7. Static cache resets
                Track2SMF.RegisterReset(ResetStatics);

                Log.Message(Tag + "RimMarket Wave 2B compat initialized.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void RegIfFound(Type t, string methodName)
        {
            var m = t == null ? null : AccessTools.DeclaredMethod(t, methodName);
            if (m != null) MP.RegisterSyncMethod(m);
            else Log.Warning($"{Tag}method not found for SyncMethod: {t?.FullName}.{methodName}");
        }

        // ---- SyncWorkers ----
        private static void SyncDesignatorMarketArea(SyncWorker sync, ref Designator obj)
        {
            if (sync.isWriting)
            {
                sync.Write((ThingComp)fDesQuarter.GetValue(obj));
                sync.Write((bool)fDesAdd.GetValue(obj));
            }
            else
            {
                var q = sync.Read<ThingComp>();
                var add = sync.Read<bool>();
                obj = (Designator)Activator.CreateInstance(designatorType, q, add);
            }
        }

        private static void SyncStallVisit(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
                sync.Write(obj != null ? (int)fVisitId.GetValue(obj) : -1);
            else
            {
                int id = sync.Read<int>();
                var mgr = mMgrInstance?.Invoke(null, null);
                obj = (id >= 0 && mgr != null) ? mVisitById?.Invoke(mgr, new object[] { id }) : null;
            }
        }

        private static void SyncSlaveAuction(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
                sync.Write(obj != null ? (int)fAuctionVisitId.GetValue(obj) : -1);
            else
            {
                int vid = sync.Read<int>();
                var mgr = mMgrInstance?.Invoke(null, null);
                obj = (vid >= 0 && mgr != null) ? mAuctionFor?.Invoke(mgr, new object[] { vid }) : null;
            }
        }

        private static void SyncAwayStall(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
                sync.Write(obj != null ? (Caravan)fAwayCaravan.GetValue(obj) : null);
            else
            {
                var car = sync.Read<Caravan>();
                var mgr = mMgrInstance?.Invoke(null, null);
                obj = (car != null && mgr != null) ? mAwayStallFor?.Invoke(mgr, new object[] { car }) : null;
            }
        }

        private static void SyncGreatFair(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
                sync.Write(obj != null ? (Map)fFairMap.GetValue(obj) : null);
            else
            {
                var map = sync.Read<Map>();
                obj = map != null ? mFairOn?.Invoke(null, new object[] { map }) : null;
            }
        }

        private static void SyncWantedOffer(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
                sync.Write(obj != null ? (int)fOfferId.GetValue(obj) : -1);
            else
            {
                int id = sync.Read<int>();
                obj = null;
                var mgr = mMgrInstance?.Invoke(null, null);
                var notice = mgr != null ? mNoticeGetter?.Invoke(mgr, null) : null;
                if (notice != null && fNoticeOffers?.GetValue(notice) is IList offers)
                {
                    for (int i = 0; i < offers.Count; i++)
                    {
                        var o = offers[i];
                        if (o != null && (int)fOfferId.GetValue(o) == id) { obj = o; break; }
                    }
                }
            }
        }

        private static void SyncStallOrder(SyncWorker sync, ref object obj)
        {
            if (sync.isWriting)
            {
                sync.Write(obj != null);
                if (obj == null) return;
                sync.Write((ThingDef)fOrderDef.GetValue(obj));
                sync.Write((int)fOrderToSell.GetValue(obj));
                sync.Write((float)fOrderPriceFactor.GetValue(obj));
                sync.Write((int)fOrderSold.GetValue(obj));
                sync.Write((QualityRange)fOrderQuality.GetValue(obj));
                sync.Write((bool)fOrderRefill.GetValue(obj));
                sync.Write((int)fOrderReserve.GetValue(obj));
            }
            else
            {
                if (!sync.Read<bool>()) { obj = null; return; }
                obj ??= Activator.CreateInstance(stallOrderType);
                fOrderDef.SetValue(obj, sync.Read<ThingDef>());
                fOrderToSell.SetValue(obj, sync.Read<int>());
                fOrderPriceFactor.SetValue(obj, sync.Read<float>());
                fOrderSold.SetValue(obj, sync.Read<int>());
                fOrderQuality.SetValue(obj, sync.Read<QualityRange>());
                fOrderRefill.SetValue(obj, sync.Read<bool>());
                fOrderReserve.SetValue(obj, sync.Read<int>());
            }
        }

        // ---- PasteOrders & WantedUtility.Post ----
        private static bool PrePasteOrders(Building __instance, IEnumerable source)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (__instance == null || source == null) return false;
            var defs = new List<ThingDef>();
            var ints = new List<int>();
            var prices = new List<float>();
            var refills = new List<bool>();
            foreach (var o in source)
            {
                if (o == null) continue;
                var d = fOrderDef.GetValue(o) as ThingDef;
                if (d == null) continue;
                var q = (QualityRange)fOrderQuality.GetValue(o);
                defs.Add(d);
                ints.Add((int)fOrderToSell.GetValue(o));
                ints.Add((int)q.min);
                ints.Add((int)q.max);
                ints.Add((int)fOrderReserve.GetValue(o));
                prices.Add((float)fOrderPriceFactor.GetValue(o));
                refills.Add((bool)fOrderRefill.GetValue(o));
            }
            SyncPasteOrders(__instance, defs, ints, prices, refills);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncPasteOrders(Building stall, List<ThingDef> defs, List<int> ints, List<float> prices, List<bool> refills)
        {
            if (stall == null || stall.Destroyed || defs == null || ints == null || prices == null || refills == null) return;
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(stallOrderType));
            int n = Math.Min(defs.Count, Math.Min(prices.Count, Math.Min(refills.Count, ints.Count / 4)));
            for (int i = 0; i < n; i++)
            {
                if (defs[i] == null) continue;
                var o = Activator.CreateInstance(stallOrderType);
                fOrderDef.SetValue(o, defs[i]);
                fOrderToSell.SetValue(o, ints[i * 4]);
                fOrderQuality.SetValue(o, new QualityRange((QualityCategory)ints[i * 4 + 1], (QualityCategory)ints[i * 4 + 2]));
                fOrderReserve.SetValue(o, ints[i * 4 + 3]);
                fOrderPriceFactor.SetValue(o, prices[i]);
                fOrderRefill.SetValue(o, refills[i]);
                list.Add(o);
            }
            mPasteOrders?.Invoke(stall, new object[] { list });
        }

        private static bool PreWantedPost(Map map, List<ThingDefCountClass> goods, ref int __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (map == null || goods == null || goods.Count == 0) { __result = 0; return false; }
            var defs = new List<ThingDef>(goods.Count);
            var counts = new List<int>(goods.Count);
            for (int i = 0; i < goods.Count; i++)
            {
                if (goods[i]?.thingDef == null) continue;
                defs.Add(goods[i].thingDef);
                counts.Add(goods[i].count);
            }
            if (defs.Count > 0) SyncWantedPost(map, defs, counts);
            __result = defs.Count;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncWantedPost(Map map, List<ThingDef> defs, List<int> counts)
        {
            if (map == null || defs == null || counts == null) return;
            int n = Math.Min(defs.Count, counts.Count);
            var goods = new List<ThingDefCountClass>(n);
            for (int i = 0; i < n; i++)
                if (defs[i] != null && counts[i] > 0)
                    goods.Add(new ThingDefCountClass(defs[i], counts[i]));
            if (goods.Count == 0) return;
            int posted = (int)(mWantedPost?.Invoke(null, new object[] { map, goods }) ?? 0);
            if (posted == 0)
                Messages.Message("RimMarket.WantedNobody".Translate(), MessageTypeDefOf.NegativeEvent);
        }

        // ---- Building_MarketMarker gizmos ----
        private static bool PreMarkerToggleHidden(object __instance) => InterceptMarkerGizmo(__instance, 0);
        private static bool PreMarkerToggleOpen(object __instance)   => InterceptMarkerGizmo(__instance, 1);
        private static bool PreMarkerCycleFee(object __instance)     => InterceptMarkerGizmo(__instance, 2);

        private static bool InterceptMarkerGizmo(object closure, int op)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var marker = fMarkerDispThis?.GetValue(closure) as Building;
            if (marker == null) return true;
            SyncMarkerGizmo(marker, op);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncMarkerGizmo(Building marker, int op)
        {
            if (marker == null || marker.Destroyed) return;
            if (op == 0)
            {
                bool v = !(bool)fMarkerHidden.GetValue(marker);
                fMarkerHidden.SetValue(marker, v);
                if (marker.Spawned) marker.DirtyMapMesh(marker.Map);
            }
            else if (op == 1)
            {
                bool v = !(bool)fMarkerOpen.GetValue(marker);
                fMarkerOpen.SetValue(marker, v);
            }
            else if (op == 2)
            {
                int cur = (int)fMarkerFeeMode.GetValue(marker);
                int next = (int)mNextFeeMode.Invoke(null, new object[] { cur });
                fMarkerFeeMode.SetValue(marker, next);
            }
        }

        // ---- ChoiceLetter_ConvoyBlocked (no letter-dependent early return) ----
        private static bool PreConvoyLetIn(ChoiceLetter __instance)       => InterceptConvoyChoice(__instance, true);
        private static bool PreConvoyKeepWaiting(ChoiceLetter __instance) => InterceptConvoyChoice(__instance, false);

        private static bool InterceptConvoyChoice(ChoiceLetter letter, bool letIn)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || letter == null) return true;
            var convoy = fConvoyLetterConvoy?.GetValue(letter) as WorldObject;
            SyncConvoyBlockedChoice(letter.ID, convoy, letIn);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncConvoyBlockedChoice(int letterId, WorldObject convoy, bool letIn)
        {
            var letter = FieldV2SavePruneUtil.FindChoiceLetterById(letterId, choiceConvoyType);
            if (letIn && convoy != null && !convoy.Destroyed && convoyType.IsInstanceOfType(convoy))
            {
                bool waiting = pConvoyWaiting != null && (bool)pConvoyWaiting.GetValue(convoy);
                bool alreadyLetIn = fConvoyLetIn != null && (bool)fConvoyLetIn.GetValue(convoy);
                if (waiting && !alreadyLetIn)
                {
                    fConvoyLetIn.SetValue(convoy, true);
                    if (letter != null) Find.LetterStack?.RemoveLetter(letter);
                    mConvoyArriveNow?.Invoke(convoy, null);
                    return;
                }
            }
            if (letter != null) Find.LetterStack?.RemoveLetter(letter);
        }

        // ---- Dialog_ColonyStall SetRefill / SetReserve / SetPrice ----
        private static bool PreSetRefill(object __instance, object row, bool refill)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || row == null) return true;
            fRowRefill?.SetValue(row, refill);
            var stall = fColonyDialogStall?.GetValue(__instance) as Building;
            var def = fRowDef?.GetValue(row) as ThingDef;
            if (stall != null && def != null)
                SyncColonyStallOrderField(stall, def, 0, refill, 0, 0f);
            return false;
        }

        private static bool PreSetReserve(object __instance, object row, int reserve)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || row == null) return true;
            int clamped = Mathf.Clamp(reserve, 0, 99999);
            fRowReserve?.SetValue(row, clamped);
            var stall = fColonyDialogStall?.GetValue(__instance) as Building;
            var def = fRowDef?.GetValue(row) as ThingDef;
            if (stall != null && def != null)
                SyncColonyStallOrderField(stall, def, 1, false, clamped, 0f);
            return false;
        }

        private static bool PreSetPrice(object __instance, object row, float price)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || row == null) return true;
            float clamped = Mathf.Clamp(Mathf.Round(price / 0.05f) * 0.05f, 0.5f, 3f);
            fRowPrice?.SetValue(row, clamped);
            var stall = fColonyDialogStall?.GetValue(__instance) as Building;
            var def = fRowDef?.GetValue(row) as ThingDef;
            if (stall != null && def != null)
                SyncColonyStallOrderField(stall, def, 2, false, 0, clamped);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncColonyStallOrderField(Building stall, ThingDef def, int kind, bool bVal, int iVal, float fVal)
        {
            if (stall == null || stall.Destroyed || def == null || mOrderFor == null) return;
            var order = mOrderFor.Invoke(stall, new object[] { def });
            if (order == null) return;
            if (kind == 0) fOrderRefill?.SetValue(order, bVal);
            else if (kind == 1) fOrderReserve?.SetValue(order, Mathf.Clamp(iVal, 0, 99999));
            else if (kind == 2) fOrderPriceFactor?.SetValue(order, Mathf.Clamp(fVal, 0.5f, 3f));
        }

        // ---- Dialog_AwayStallGoods stall.keep.Clear() ----
        private static IEnumerable<CodeInstruction> TranspileAwayGoodsDoWindow(IEnumerable<CodeInstruction> instr)
        {
            var clearM = AccessTools.DeclaredMethod(typeof(List<ThingDef>), nameof(List<ThingDef>.Clear));
            var helper = AccessTools.Method(typeof(FieldV2RimMarket), nameof(ClearAwayKeepHelper));
            int n = 0;
            foreach (var ci in instr)
            {
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ReferenceEquals(ci.operand, clearM))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0) { labels = new List<Label>(ci.labels) };
                    ci.labels.Clear();
                    yield return new CodeInstruction(OpCodes.Call, helper);
                    n++;
                }
                else yield return ci;
            }
            if (n != 1)
                Log.Warning($"{Tag}Dialog_AwayStallGoods.DoWindowContents replaced {n} List<ThingDef>.Clear calls (expected 1).");
        }

        private static void ClearAwayKeepHelper(List<ThingDef> list, object dialog)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
            {
                list?.Clear();
                return;
            }
            var stall = dialog == null ? null : fAwayDialogStall?.GetValue(dialog);
            var caravan = stall == null ? null : fAwayCaravan?.GetValue(stall) as Caravan;
            if (caravan != null)
                SyncClearAwayKeep(caravan);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncClearAwayKeep(Caravan caravan)
        {
            if (caravan == null) return;
            var mgr = mMgrInstance?.Invoke(null, null);
            var st = mgr == null ? null : mAwayStallFor?.Invoke(mgr, new object[] { caravan });
            if (st != null && fAwayStallKeep?.GetValue(st) is IList keep)
                keep.Clear();
        }

        // ---- ExposeData timers + TrimStock + MarketNews ----
        private static void PostMarketManagerExposeData(object __instance)
        {
            if (__instance == null) return;
            FieldV2NewModsUtil.ExposeIntField(__instance, fNextRep,    "mp_nextReputationTick", 0);
            FieldV2NewModsUtil.ExposeIntField(__instance, fNextAway,   "mp_nextAwayTick",       0);
            FieldV2NewModsUtil.ExposeIntField(__instance, fNextFair,   "mp_nextFairTick",       0);
            FieldV2NewModsUtil.ExposeIntField(__instance, fNextPatrol, "mp_nextPatrolTick",     0);
            ExposeIntIntDict(__instance, fCooldowns,    "mp_cooldowns");
            ExposeIntIntDict(__instance, fWaitingSince, "mp_waitingSince");
            ExposeIntStrDict(__instance, fWaitingReason, "mp_waitingReason");
        }

        private static void ExposeIntIntDict(object inst, FieldInfo f, string tag)
        {
            if (f == null || f.GetValue(inst) is not Dictionary<int, int> dict) return;
            var tmp = Scribe.mode == LoadSaveMode.Saving ? dict : null;
            Scribe_Collections.Look(ref tmp, tag, LookMode.Value, LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                dict.Clear();
                if (tmp != null)
                    foreach (var kv in tmp) dict[kv.Key] = kv.Value;
            }
        }

        private static void ExposeIntStrDict(object inst, FieldInfo f, string tag)
        {
            if (f == null || f.GetValue(inst) is not Dictionary<int, string> dict) return;
            var tmp = Scribe.mode == LoadSaveMode.Saving ? dict : null;
            Scribe_Collections.Look(ref tmp, tag, LookMode.Value, LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                dict.Clear();
                if (tmp != null)
                    foreach (var kv in tmp) dict[kv.Key] = kv.Value;
            }
        }

        private static bool PreTrimStockGuard() => !MP.IsInMultiplayer || MP.IsExecutingSyncCommand;

        private static bool PreNewsClose()
        {
            if (!MP.IsInMultiplayer) return true;
            SyncMarkNewsSeen();
            var settings = pRimMarketSettings?.GetValue(null) as ModSettings;
            if (settings != null && fModSettingsNewsSeen != null)
            {
                fModSettingsNewsSeen.SetValue(settings, 3);
                settings.Write();
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncMarkNewsSeen()
        {
            var mgr = mMgrInstance?.Invoke(null, null);
            if (mgr != null && fMgrNewsSeen != null)
                fMgrNewsSeen.SetValue(mgr, 3);
        }

        private static void ResetStatics()
        {
            (AccessTools.Field("RimMarket.Inn.JobGiver_SleepAtInn:noBedUntil")?.GetValue(null) as IDictionary)?.Clear();
            var cs = AccessTools.TypeByName("RimMarket.Market.ColonyStalls");
            if (cs != null)
            {
                foreach (var n in new[] { "openMap", "stockedMap", "stockedResult", "heldMap", "customerMap" })
                    AccessTools.Field(cs, n)?.SetValue(null, null);
                foreach (var n in new[] { "openTick", "stockedTick", "heldTick", "customerTick" })
                    AccessTools.Field(cs, n)?.SetValue(null, -99999);
            }
            var hb = AccessTools.TypeByName("RimMarket.Compat.HospitalityBridge");
            if (hb != null)
            {
                AccessTools.Field(hb, "feeMap")?.SetValue(null, null);
                AccessTools.Field(hb, "feeTick")?.SetValue(null, -99999);
            }
            var cb = AccessTools.TypeByName("RimMarket.Routes.ConvoyBattleUtility");
            if (cb != null)
            {
                AccessTools.Field(cb, "replay")?.SetValue(null, null);
                AccessTools.Field(cb, "replayUsed")?.SetValue(null, false);
                (AccessTools.Field(cb, "replayed")?.GetValue(null) as IList)?.Clear();
            }
            (AccessTools.Field("RimMarket.Buildings.StallSetupClipboard:copied")?.GetValue(null) as IList)?.Clear();
            AccessTools.DeclaredMethod("RimMarket.Market.MerchantCries:Clear", Type.EmptyTypes)?.Invoke(null, null);
        }
    }

    // =========================================================================
    // 2. forti.rimcourt (RimCourt.dll)
    // =========================================================================
    [MpCompatFor("forti.rimcourt")]
    internal class FieldV2RimCourt
    {
        private const string Tag = "[MPCompat - RimCourt] ";

        private static Type courtMgrType, stocksType, guardPostType, compChairType,
            courtMarkerType, designatorType, dialogPickType, dialogSheetType,
            petitionType, stampMarkType;

        private static FieldInfo fDesArea, fDesAdd, fGatherTicks, fLordTicks, fWedgeKicks,
            fCacheMap, fCacheSeat, fCacheTick, fCacheLord, fCacheAuto, fCacheOwner, fCacheReason,
            fFloggingDone, fFlogger, fExecPending, fCondemned, fLastMockTick, fMockerTicks,
            fPetitionId, fPetitionStamps, fPetitionStampedIndex, fPetitionState,
            fStampRow, fStampX, fStampAngle,
            fDisp250Condemned, fDisp247Post, fDisp247Condemned, fDisp247Hours,
            fDisp218Condemned, fDisp218Lord,
            fDisp8Captive, fDisp8Lord, fDisp8Tier, fDisp8Guard;

        private static MethodInfo mHoldAtPost, mSendFlogger, mBeginExecution, mOneLash,
            mCaptiveExec, mExecNow, mGetPetition, mResolveLord, mSeatThing, mStocksOccupant;

        private struct StampSnapshot
        {
            public bool Active;
            public int BeforeIndex;
            public List<object> BeforeStamps;
        }

        public FieldV2RimCourt(ModContentPack mod)
        {
            try
            {
                courtMgrType    = AccessTools.TypeByName("RimCourt.Court.CourtManager");
                stocksType      = AccessTools.TypeByName("RimCourt.Court.Building_Stocks");
                guardPostType   = AccessTools.TypeByName("RimCourt.UI.Building_GuardPost");
                compChairType   = AccessTools.TypeByName("RimCourt.UI.CompCourtChair");
                courtMarkerType = AccessTools.TypeByName("RimCourt.UI.Building_CourtMarker");
                designatorType  = AccessTools.TypeByName("RimCourt.UI.Designator_CourtArea");
                dialogPickType  = AccessTools.TypeByName("RimCourt.UI.Dialog_PickFlogger");
                dialogSheetType = AccessTools.TypeByName("RimCourt.UI.Dialog_PetitionSheet");
                petitionType    = AccessTools.TypeByName("RimCourt.Court.Petition");
                stampMarkType   = AccessTools.TypeByName("RimCourt.Court.VerdictStampMark");
                if (courtMgrType == null)
                {
                    Log.Warning(Tag + "RimCourt.Court.CourtManager not found; skipped.");
                    return;
                }

                var me = typeof(FieldV2RimCourt);

                fDesArea      = designatorType == null ? null : AccessTools.Field(designatorType, "area");
                fDesAdd       = designatorType == null ? null : AccessTools.Field(designatorType, "add");
                fGatherTicks  = AccessTools.Field(courtMgrType, "_gatherTicks");
                fLordTicks    = AccessTools.Field(courtMgrType, "_lordTicks");
                fWedgeKicks   = AccessTools.Field(courtMgrType, "_wedgeKicks");
                fCacheMap     = AccessTools.Field(courtMgrType, "_cacheMap");
                fCacheSeat    = AccessTools.Field(courtMgrType, "_cacheSeat");
                fCacheTick    = AccessTools.Field(courtMgrType, "_cacheTick");
                fCacheLord    = AccessTools.Field(courtMgrType, "_cacheLord");
                fCacheAuto    = AccessTools.Field(courtMgrType, "_cacheAuto");
                fCacheOwner   = AccessTools.Field(courtMgrType, "_cacheOwner");
                fCacheReason  = AccessTools.Field(courtMgrType, "_cacheReason");
                fFloggingDone = AccessTools.Field(courtMgrType, "_floggingDone");
                fFlogger      = AccessTools.Field(courtMgrType, "_flogger");
                fExecPending  = AccessTools.Field(courtMgrType, "_executionPending");
                fCondemned    = AccessTools.Field(courtMgrType, "_condemned");
                fLastMockTick = stocksType == null ? null : AccessTools.Field(stocksType, "_lastMockTick");
                fMockerTicks  = stocksType == null ? null : AccessTools.Field(stocksType, "_mockerTicks");

                if (petitionType != null)
                {
                    fPetitionId           = AccessTools.Field(petitionType, "id");
                    fPetitionStamps       = AccessTools.Field(petitionType, "stamps");
                    fPetitionStampedIndex = AccessTools.Field(petitionType, "stampedIndex");
                    fPetitionState        = AccessTools.Field(petitionType, "state");
                }
                if (stampMarkType != null)
                {
                    fStampRow   = AccessTools.Field(stampMarkType, "row");
                    fStampX     = AccessTools.Field(stampMarkType, "x");
                    fStampAngle = AccessTools.Field(stampMarkType, "angle");
                }

                mHoldAtPost     = AccessTools.DeclaredMethod(courtMgrType, "HoldAtPost");
                mSendFlogger    = AccessTools.DeclaredMethod(courtMgrType, "SendFlogger");
                mBeginExecution = AccessTools.DeclaredMethod(courtMgrType, "BeginExecution");
                mOneLash        = AccessTools.DeclaredMethod("RimCourt.Court.FlogUtility:OneLash");
                mCaptiveExec    = AccessTools.DeclaredMethod("RimCourt.Court.CaptiveUtility:Execute");
                mExecNow        = AccessTools.DeclaredMethod("RimCourt.Court.PetitionWorker_Captive:ExecuteNow");
                mGetPetition    = AccessTools.DeclaredMethod(courtMgrType, "GetPetition", new[] { typeof(int) });
                mResolveLord    = AccessTools.DeclaredMethod(courtMgrType, "ResolveLord");
                mSeatThing      = AccessTools.DeclaredMethod(courtMgrType, "SeatThing", new[] { typeof(Map) });
                mStocksOccupant = stocksType == null ? null : AccessTools.PropertyGetter(stocksType, "Occupant");

                // 1. Isolate UI Rand + sync wax stamp in Dialog_PetitionSheet.HandleStampInput
                var mHandleStamp = dialogSheetType == null ? null : AccessTools.DeclaredMethod(dialogSheetType, "HandleStampInput");
                if (mHandleStamp != null)
                {
                    Track2SMF.PatchPushPopRandMp(mHandleStamp, "RimCourt Dialog_PetitionSheet.HandleStampInput");
                    MP.RegisterSyncMethod(me, nameof(SyncStampPetition));
                    Track2SMF.Patch(mHandleStamp, me, prefix: nameof(PreHandleStamp), postfix: nameof(PostHandleStamp), label: "RimCourt HandleStampInput sync");
                }

                // 2. SyncWorker for Designator_CourtArea
                if (designatorType != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorCourtArea, designatorType, shouldConstruct: false);

                // 3. Direct SyncMethod registrations
                foreach (var name in new[] { "ChooseVerdict", "SetAppointedLord", "SetHand", "CancelCourt", "TryConvene" })
                {
                    var m = AccessTools.DeclaredMethod(courtMgrType, name);
                    if (m != null) MP.RegisterSyncMethod(m);
                }
                if (stocksType != null)    MP.RegisterSyncMethod(AccessTools.DeclaredMethod(stocksType, "Release"));
                if (guardPostType != null) MP.RegisterSyncMethod(AccessTools.DeclaredMethod(guardPostType, "Assign"));
                if (compChairType != null) MP.RegisterSyncMethod(AccessTools.DeclaredMethod(compChairType, "Assign"));

                // 4. Verified direct gizmo/unassign lambdas
                if (guardPostType != null)   MpCompat.RegisterLambdaMethod(guardPostType, "Options", 0);
                if (compChairType != null)   MpCompat.RegisterLambdaMethod(compChairType, "Options", 0);
                if (courtMarkerType != null) MpCompat.RegisterLambdaMethod(courtMarkerType, "GetGizmos", 1);

                // 5. All 4 Dialog_PickFlogger callbacks synced idempotently + closing UI on all PCs
                MP.RegisterSyncMethod(me, nameof(SyncFloggerChoice));
                MP.RegisterSyncMethod(me, nameof(SyncStocksEscortChoice));
                MP.RegisterSyncMethod(me, nameof(SyncDeathExecChoice));
                MP.RegisterSyncMethod(me, nameof(SyncCaptiveExecChoice));

                var dc250 = AccessTools.Inner(courtMgrType, "<>c__DisplayClass250_0");
                if (dc250 != null)
                {
                    fDisp250Condemned = AccessTools.Field(dc250, "condemned");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dc250, "<OpenFloggerMenu>b__0"), me,
                        prefix: nameof(PreFloggerPicked), prefixPriority: Priority.First, label: "RimCourt OpenFloggerMenu.b__0");
                }
                var dc247 = AccessTools.Inner(courtMgrType, "<>c__DisplayClass247_0");
                if (dc247 != null)
                {
                    fDisp247Post      = AccessTools.Field(dc247, "post");
                    fDisp247Condemned = AccessTools.Field(dc247, "condemned");
                    fDisp247Hours     = AccessTools.Field(dc247, "hours");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dc247, "<BeginStocks>b__0"), me,
                        prefix: nameof(PreStocksEscortPicked), prefixPriority: Priority.First, label: "RimCourt BeginStocks.b__0");
                }
                var dc218 = AccessTools.Inner(courtMgrType, "<>c__DisplayClass218_0");
                if (dc218 != null)
                {
                    fDisp218Condemned = AccessTools.Field(dc218, "condemned");
                    fDisp218Lord      = AccessTools.Field(dc218, "lord");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dc218, "<SentenceToDeath>b__0"), me,
                        prefix: nameof(PreDeathExecPicked), prefixPriority: Priority.First, label: "RimCourt SentenceToDeath.b__0");
                }
                var captiveType = AccessTools.TypeByName("RimCourt.Court.PetitionWorker_Captive");
                var dc8 = captiveType == null ? null : AccessTools.Inner(captiveType, "<>c__DisplayClass8_0");
                if (dc8 != null)
                {
                    fDisp8Captive = AccessTools.Field(dc8, "c");
                    fDisp8Lord    = AccessTools.Field(dc8, "lord");
                    fDisp8Tier    = AccessTools.Field(dc8, "tier");
                    fDisp8Guard   = AccessTools.Field(dc8, "guard");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dc8, "<ApplyVerdict>b__0"), me,
                        prefix: nameof(PreCaptiveExecPicked), prefixPriority: Priority.First, label: "RimCourt PetitionWorker_Captive.b__0");
                }

                // 6. Close Dialog_PetitionSheet on all PCs after synced ChooseVerdict
                Track2SMF.Patch(AccessTools.DeclaredMethod(courtMgrType, "ChooseVerdict"), me,
                    postfix: nameof(PostChooseVerdictCloseUi), label: "RimCourt ChooseVerdict close UI");

                // 7. Prevent UI InspectLine/gizmos from polluting CourtManager._cache* while still returning live values in UI
                Track2SMF.Patch(AccessTools.DeclaredMethod(courtMgrType, "RefreshLordCache"), me,
                    prefix: nameof(PreRefreshLordCache), prefixPriority: Priority.First, label: "RimCourt RefreshLordCache");
                Track2SMF.Patch(AccessTools.DeclaredMethod(courtMgrType, "LordFor"), me,
                    prefix: nameof(PreLordForUi), prefixPriority: Priority.First, label: "RimCourt LordFor UI");
                Track2SMF.Patch(AccessTools.DeclaredMethod(courtMgrType, "LordAutomatic"), me,
                    prefix: nameof(PreLordAutoUi), prefixPriority: Priority.First, label: "RimCourt LordAutomatic UI");
                Track2SMF.Patch(AccessTools.DeclaredMethod(courtMgrType, "SeatOwner"), me,
                    prefix: nameof(PreSeatOwnerUi), prefixPriority: Priority.First, label: "RimCourt SeatOwner UI");
                Track2SMF.Patch(AccessTools.DeclaredMethod(courtMgrType, "LordReason"), me,
                    prefix: nameof(PreLordReasonUi), prefixPriority: Priority.First, label: "RimCourt LordReason UI");

                // 8. Scribe missing runtime counters on CourtManager & Building_Stocks
                Track2SMF.Patch(AccessTools.DeclaredMethod(courtMgrType, "ExposeData", Type.EmptyTypes), me,
                    postfix: nameof(PostCourtExposeData), label: "RimCourt CourtManager.ExposeData");
                if (stocksType != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(stocksType, "ExposeData", Type.EmptyTypes), me,
                        postfix: nameof(PostStocksExposeData), label: "RimCourt Building_Stocks.ExposeData");

                Log.Message(Tag + "RimCourt Wave 2B compat initialized.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void SyncDesignatorCourtArea(SyncWorker sync, ref Designator obj)
        {
            if (sync.isWriting)
            {
                sync.Write((ThingComp)fDesArea.GetValue(obj));
                sync.Write((bool)fDesAdd.GetValue(obj));
            }
            else
            {
                obj = (Designator)Activator.CreateInstance(designatorType, sync.Read<ThingComp>(), sync.Read<bool>());
            }
        }

        private static void PreHandleStamp(object p, out StampSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || p == null || fPetitionStamps == null || fPetitionStampedIndex == null) return;
            var stamps = fPetitionStamps.GetValue(p) as IList;
            var copy = new List<object>();
            if (stamps != null)
                for (int i = 0; i < stamps.Count; i++) copy.Add(stamps[i]);
            __state = new StampSnapshot
            {
                Active = true,
                BeforeIndex = (int)fPetitionStampedIndex.GetValue(p),
                BeforeStamps = copy,
            };
        }

        private static void PostHandleStamp(object p, StampSnapshot __state)
        {
            if (!__state.Active || p == null) return;
            var stamps = fPetitionStamps.GetValue(p) as IList;
            int afterIndex = (int)fPetitionStampedIndex.GetValue(p);
            bool changed = afterIndex != __state.BeforeIndex
                || (stamps != null && (stamps.Count != __state.BeforeStamps.Count
                    || (stamps.Count > 0 && !ReferenceEquals(stamps[stamps.Count - 1], __state.BeforeStamps.Count > 0 ? __state.BeforeStamps[__state.BeforeStamps.Count - 1] : null))));
            if (!changed || stamps == null || stamps.Count == 0) return;

            var newest = stamps[stamps.Count - 1];
            int pid = (int)fPetitionId.GetValue(p);
            int row = (int)fStampRow.GetValue(newest);
            float nx = (float)fStampX.GetValue(newest);
            float angle = (float)fStampAngle.GetValue(newest);

            // Revert local mutation; apply deterministically via SyncStampPetition
            stamps.Clear();
            for (int i = 0; i < __state.BeforeStamps.Count; i++) stamps.Add(__state.BeforeStamps[i]);
            fPetitionStampedIndex.SetValue(p, __state.BeforeIndex);

            SyncStampPetition(pid, row, nx, angle);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncStampPetition(int petitionId, int row, float nx, float angle)
        {
            var mgr = Current.Game?.GetComponent(courtMgrType);
            var p = mgr == null ? null : mGetPetition?.Invoke(mgr, new object[] { petitionId });
            if (p == null || (int)fPetitionState.GetValue(p) != 2) return;
            var stamps = fPetitionStamps?.GetValue(p) as IList;
            if (stamps == null || stampMarkType == null) return;
            if ((int)fPetitionStampedIndex.GetValue(p) != row)
                stamps.Clear();
            var mark = Activator.CreateInstance(stampMarkType);
            fStampRow.SetValue(mark, row);
            fStampX.SetValue(mark, nx);
            fStampAngle.SetValue(mark, angle);
            stamps.Add(mark);
            if (stamps.Count > 6) stamps.RemoveAt(0);
            fPetitionStampedIndex.SetValue(p, row);
        }

        private static bool PreRefreshLordCache() => !MP.IsInMultiplayer || !MP.InInterface;

        private static bool ResolveLordReadOnly(object mgr, Map map, Thing seat, out Pawn lord, out Pawn auto, out Pawn owner, out int reason)
        {
            lord = null; auto = null; owner = null; reason = 0;
            if (mgr == null || mResolveLord == null) return false;
            if (seat == null && mSeatThing != null)
                seat = mSeatThing.Invoke(mgr, new object[] { map }) as Thing;
            var args = new object[] { map, seat, null, null, 0 };
            lord = mResolveLord.Invoke(mgr, args) as Pawn;
            auto = args[2] as Pawn;
            owner = args[3] as Pawn;
            reason = (int)args[4];
            return true;
        }

        private static bool PreLordForUi(object __instance, Map map, Thing seat, ref Pawn __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (ResolveLordReadOnly(__instance, map, seat, out var lord, out _, out _, out _)) { __result = lord; return false; }
            return true;
        }

        private static bool PreLordAutoUi(object __instance, Map map, Thing seat, ref Pawn __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (ResolveLordReadOnly(__instance, map, seat, out _, out var auto, out _, out _)) { __result = auto; return false; }
            return true;
        }

        private static bool PreSeatOwnerUi(object __instance, Map map, Thing seat, ref Pawn __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (ResolveLordReadOnly(__instance, map, seat, out _, out _, out var owner, out _)) { __result = owner; return false; }
            return true;
        }

        private static bool PreLordReasonUi(object __instance, Map map, Thing seat, ref int __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (ResolveLordReadOnly(__instance, map, seat, out _, out _, out _, out var reason)) { __result = reason; return false; }
            return true;
        }

        private static void PostChooseVerdictCloseUi()
        {
            if (MP.IsInMultiplayer && dialogSheetType != null)
                Find.WindowStack?.TryRemove(dialogSheetType, doCloseSound: false);
        }

        private static void ClosePickFloggerUi()
        {
            if (dialogPickType != null)
                Find.WindowStack?.TryRemove(dialogPickType, doCloseSound: false);
        }

        private static bool PreFloggerPicked(object __instance, Pawn picked)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var condemned = fDisp250Condemned?.GetValue(__instance) as Pawn;
            SyncFloggerChoice(picked, condemned);
            return false;
        }

        private static bool PreStocksEscortPicked(object __instance, Pawn picked)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var post = fDisp247Post?.GetValue(__instance) as Building;
            var condemned = fDisp247Condemned?.GetValue(__instance) as Pawn;
            int hours = fDisp247Hours != null ? (int)fDisp247Hours.GetValue(__instance) : 12;
            SyncStocksEscortChoice(post, condemned, hours, picked);
            return false;
        }

        private static bool PreDeathExecPicked(object __instance, Pawn picked)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var condemned = fDisp218Condemned?.GetValue(__instance) as Pawn;
            var lord = fDisp218Lord?.GetValue(__instance) as Pawn;
            SyncDeathExecChoice(condemned, picked, lord);
            return false;
        }

        private static bool PreCaptiveExecPicked(object __instance, Pawn picked)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var c = fDisp8Captive?.GetValue(__instance) as Pawn;
            var lord = fDisp8Lord?.GetValue(__instance) as Pawn;
            var guard = fDisp8Guard?.GetValue(__instance) as Pawn;
            int tier = fDisp8Tier != null ? (int)fDisp8Tier.GetValue(__instance) : 0;
            SyncCaptiveExecChoice(c, picked, guard, lord, tier);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncFloggerChoice(Pawn picked, Pawn condemned)
        {
            ClosePickFloggerUi();
            var mgr = Current.Game?.GetComponent(courtMgrType);
            if (mgr == null || (bool)fFloggingDone.GetValue(mgr) || fFlogger.GetValue(mgr) != null) return;
            if (picked != null)
            {
                mSendFlogger?.Invoke(mgr, new object[] { picked, condemned });
            }
            else
            {
                for (int i = 0; i < 4 && condemned != null && !condemned.Dead && !condemned.Downed; i++)
                    mOneLash?.Invoke(null, new object[] { null, condemned });
                fFloggingDone.SetValue(mgr, true);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncStocksEscortChoice(Building post, Pawn condemned, int hours, Pawn picked)
        {
            ClosePickFloggerUi();
            var mgr = Current.Game?.GetComponent(courtMgrType);
            if (mgr == null || post == null || post.Destroyed || condemned == null || condemned.Dead) return;
            if (mStocksOccupant?.Invoke(post, null) != null) return;
            mHoldAtPost?.Invoke(mgr, new object[] { post, condemned, hours, picked });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDeathExecChoice(Pawn condemned, Pawn picked, Pawn lord)
        {
            ClosePickFloggerUi();
            var mgr = Current.Game?.GetComponent(courtMgrType);
            if (mgr == null || condemned == null || condemned.Dead || condemned.Destroyed) return;
            if (fExecPending != null && (bool)fExecPending.GetValue(mgr)
                && fCondemned != null && ReferenceEquals(fCondemned.GetValue(mgr), condemned))
                return;
            if (picked == null || !(bool)mBeginExecution.Invoke(mgr, new object[] { condemned, picked, 2 }))
            {
                var killer = mCaptiveExec?.Invoke(null, new object[] { condemned, picked, lord, 2 }) as Pawn;
                if (killer != null)
                    Messages.Message("RimCourt.CaptiveExecuted".Translate(killer.LabelShortCap, condemned.LabelShortCap),
                        new LookTargets(killer), MessageTypeDefOf.NegativeEvent, historical: false);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncCaptiveExecChoice(Pawn condemned, Pawn picked, Pawn guard, Pawn lord, int tier)
        {
            ClosePickFloggerUi();
            var mgr = Current.Game?.GetComponent(courtMgrType);
            if (condemned == null || condemned.Dead || condemned.Destroyed) return;
            if (mgr != null && fExecPending != null && (bool)fExecPending.GetValue(mgr)
                && fCondemned != null && ReferenceEquals(fCondemned.GetValue(mgr), condemned))
                return;
            if (picked == null || mgr == null || !(bool)mBeginExecution.Invoke(mgr, new object[] { condemned, picked, tier }))
                mExecNow?.Invoke(null, new object[] { condemned, guard, lord, tier });
        }

        private static void PostCourtExposeData(object __instance)
        {
            if (__instance == null) return;
            FieldV2NewModsUtil.ExposeIntField(__instance, fGatherTicks, "mp_gatherTicks", 0);
            FieldV2NewModsUtil.ExposeIntField(__instance, fLordTicks,   "mp_lordTicks",   0);
            FieldV2NewModsUtil.ExposeIntField(__instance, fWedgeKicks,  "mp_wedgeKicks",  0);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fCacheMap?.SetValue(__instance, null);
                fCacheSeat?.SetValue(__instance, null);
                fCacheTick?.SetValue(__instance, -999999);
                fCacheLord?.SetValue(__instance, null);
                fCacheAuto?.SetValue(__instance, null);
                fCacheOwner?.SetValue(__instance, null);
                fCacheReason?.SetValue(__instance, 0);
            }
        }

        private static void PostStocksExposeData(object __instance)
        {
            if (__instance == null) return;
            FieldV2NewModsUtil.ExposeIntField(__instance, fLastMockTick, "mp_lastMockTick", -999999);
            if (fMockerTicks?.GetValue(__instance) is Dictionary<int, int> dict)
            {
                var tmp = Scribe.mode == LoadSaveMode.Saving ? dict : null;
                Scribe_Collections.Look(ref tmp, "mp_mockerTicks", LookMode.Value, LookMode.Value);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                {
                    dict.Clear();
                    if (tmp != null)
                        foreach (var kv in tmp) dict[kv.Key] = kv.Value;
                }
            }
        }
    }

    // =========================================================================
    // 3. tarantio85.medievalsonganddance (Minstrels.dll + Dancers.dll)
    // =========================================================================
    [MpCompatFor("tarantio85.medievalsonganddance")]
    internal class FieldV2MedievalSongAndDanceFull
    {
        private const string Tag = "[MPCompat - MedievalSongAndDance] ";

        private static Type danceSpotType, bandSpotType, danceFloorType, fairPoleType,
            wardrobeType, compStoryFireType, compGuestPayType, penitentCompType,
            audienceCompType, pendingTipType, tavernCompType, tavernWinType, letterFeeType,
            simpleTabType, desAudienceType, musicAnimType, bardAreaType, settingsType,
            minstrelsModType, guestBardsCompType, dancerJobType, danceFloorSlotType;

        private static FieldInfo fDesOwner, fDesAdd, fDanceCarpet, fDanceAssigned,
            fFloorLastMusicTick, fFloorLastSource, fFloorSlots, fSlotCell, fSlotPartner,
            fAudienceMusicians, fAudienceEngaged, fAudienceEarshot, fAudienceLastTip, fAudiencePending,
            fTipMusician, fTipCell, fTipSpot, fTipAmount, fTipExpires,
            fTavernAuto, fTavernWinMap, fSettingsStatic, fModInstance,
            fBardAutoPay, fBardStoryH, fBardStoryEndH, fBardStreetH, fBardStreetEndH,
            fLetterGuest, fLetterFee, fLetterDispThis, fGuestBardsList,
            fCarpetChosen, fCarpetLocals, fCarpetThis,
            fAssignDispThis, fAssignDispPawn, fAssignDispLocals,
            fBandRowB, fDanceRowD;

        private static MethodInfo mBardAreaGet, mFindMusician, mPlaceCarpet, mTavernApply,
            mTakeSilver, mColonySilver, mBardPerksPaid, mDriverPerforming, mDriverCanBeHeardBy;

        private static FieldInfo fDriverPawn;

        private static bool savedLocalMinstrelSettings;
        private static bool origBardAutoPay;
        private static int origBardStoryH, origBardStoryEndH, origBardStreetH, origBardStreetEndH;

        private static readonly HashSet<int> HandledGuestBardFeeIds = new HashSet<int>();
        private static readonly ConditionalWeakTable<MapComponent, AudienceScribeState> AudienceScribe = new();
        private static readonly ConditionalWeakTable<Building, FloorSlotScribeState> FloorSlotScribe = new();

        private sealed class AudienceScribeState
        {
            public Dictionary<Pawn, int> engaged;
            public List<Pawn> engK; public List<int> engV;
            public Dictionary<Pawn, int> earshot;
            public List<Pawn> earK; public List<int> earV;
            public Dictionary<Pawn, int> lastTip;
            public List<Pawn> tipK; public List<int> tipV;
            public List<Pawn> pPawns;
            public List<Pawn> pMusicians;
            public List<IntVec3> pCells;
            public List<Thing> pSpots;
            public List<int> pAmounts;
            public List<int> pExpires;
        }

        private sealed class FloorSlotScribeState
        {
            public List<Pawn> pawns;
            public List<IntVec3> cells;
            public List<Pawn> partners;
        }

        public FieldV2MedievalSongAndDanceFull(ModContentPack mod)
        {
            try
            {
                danceSpotType      = AccessTools.TypeByName("Dancers.Building_DanceSpot");
                bandSpotType       = AccessTools.TypeByName("Minstrels.Building_BandSpot");
                danceFloorType     = AccessTools.TypeByName("Minstrels.Building_DanceFloor");
                fairPoleType       = AccessTools.TypeByName("Minstrels.Building_FairPole");
                wardrobeType       = AccessTools.TypeByName("Minstrels.Building_Wardrobe");
                compStoryFireType  = AccessTools.TypeByName("Minstrels.CompStoryFire");
                compGuestPayType   = AccessTools.TypeByName("Minstrels.CompGuestBardPay");
                penitentCompType   = AccessTools.TypeByName("Minstrels.MapComponent_Penitent");
                audienceCompType   = AccessTools.TypeByName("Minstrels.MapComponent_MusicAudience");
                tavernCompType     = AccessTools.TypeByName("Dancers.MapComponent_TavernBoard");
                tavernWinType      = AccessTools.TypeByName("Dancers.Window_TavernBoard");
                letterFeeType      = AccessTools.TypeByName("Minstrels.ChoiceLetter_GuestBardFee");
                simpleTabType      = AccessTools.TypeByName("Minstrels.ITab_SimpleStorage");
                desAudienceType    = AccessTools.TypeByName("Minstrels.Designator_AudienceArea");
                musicAnimType      = AccessTools.TypeByName("Minstrels.MusicAnimation");
                bardAreaType       = AccessTools.TypeByName("Minstrels.BardArea");
                settingsType       = AccessTools.TypeByName("Minstrels.MinstrelsSettings");
                minstrelsModType   = AccessTools.TypeByName("Minstrels.MinstrelsMod");
                guestBardsCompType = AccessTools.TypeByName("Minstrels.MapComponent_GuestBards");
                dancerJobType      = AccessTools.TypeByName("Dancers.JobDriver_Dance");

                if (bandSpotType == null)
                {
                    Log.Warning(Tag + "Minstrels.Building_BandSpot not found; skipped.");
                    return;
                }

                var me = typeof(FieldV2MedievalSongAndDanceFull);

                fDesOwner = desAudienceType == null ? null : AccessTools.Field(desAudienceType, "owner");
                fDesAdd   = desAudienceType == null ? null : AccessTools.Field(desAudienceType, "add");
                mBardAreaGet = bardAreaType == null ? null : AccessTools.DeclaredMethod(bardAreaType, "Get", new[] { typeof(Map), typeof(bool) });

                if (minstrelsModType != null)
                {
                    fSettingsStatic = AccessTools.Field(minstrelsModType, "Settings");
                    fModInstance    = AccessTools.Field(minstrelsModType, "Instance");
                }
                if (settingsType != null)
                {
                    fBardAutoPay    = AccessTools.Field(settingsType, "bardAutoPay");
                    fBardStoryH     = AccessTools.Field(settingsType, "bardStoryHour");
                    fBardStoryEndH  = AccessTools.Field(settingsType, "bardStoryEndHour");
                    fBardStreetH    = AccessTools.Field(settingsType, "bardStreetHour");
                    fBardStreetEndH = AccessTools.Field(settingsType, "bardStreetEndHour");
                }

                // 1. MusicAnimation.get_Seconds is already replaced with TicksGame / 60.0 in FieldV2GoreClockFixes.cs (FieldV2MedievalSongAndDance).

                // 2. Prevent UI Area creation in Designator_AreaBardClear/Expand.SelectedUpdate
                var bardExpand = AccessTools.TypeByName("Minstrels.Designator_AreaBardExpand");
                var bardClear  = AccessTools.TypeByName("Minstrels.Designator_AreaBardClear");
                if (bardExpand != null) Track2SMF.Patch(AccessTools.DeclaredMethod(bardExpand, "SelectedUpdate"), me, prefix: nameof(PreBardAreaSelectedUpdate), prefixPriority: Priority.First, label: "MSD AreaBardExpand.SelectedUpdate");
                if (bardClear != null)  Track2SMF.Patch(AccessTools.DeclaredMethod(bardClear, "SelectedUpdate"),  me, prefix: nameof(PreBardAreaSelectedUpdate), prefixPriority: Priority.First, label: "MSD AreaBardClear.SelectedUpdate");

                // 3. Rand isolation (view-gated / audio-gated / UI + ThrowMetaIcon in PlayTick & TryFrontRowPeek)
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod("Minstrels.MapComponent_Penitent:Swarm"), "MSD Penitent.Swarm");
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod("Minstrels.SoundPreview:ClipOf"), "MSD SoundPreview.ClipOf");
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod("Minstrels.BardWalkSong:PickFrom"), "MSD BardWalkSong.PickFrom");
                Track2SMF.Patch(AccessTools.DeclaredMethod("Minstrels.JobDriver_PlayInstrument:PlayTick", Type.EmptyTypes),
                    me, transpiler: nameof(TranspileIsolateThrowMetaIcon), label: "MSD PlayInstrument.PlayTick ThrowMetaIcon");
                if (danceSpotType != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(danceSpotType, "TryFrontRowPeek", Type.EmptyTypes),
                        me, transpiler: nameof(TranspileIsolateThrowMetaIcon), label: "MSD DanceSpot.TryFrontRowPeek ThrowMetaIcon");

                // 4. UI -> Sim mutation guards on Building_DanceFloor & Building_DanceSpot
                if (danceFloorType != null)
                {
                    mFindMusician       = AccessTools.DeclaredMethod(danceFloorType, "FindMusician", Type.EmptyTypes);
                    fFloorLastMusicTick = AccessTools.Field(danceFloorType, "lastMusicTick");
                    fFloorLastSource    = AccessTools.Field(danceFloorType, "lastSource");
                    fFloorSlots         = AccessTools.Field(danceFloorType, "slots");
                    danceFloorSlotType  = AccessTools.Inner(danceFloorType, "Slot");
                    if (danceFloorSlotType != null)
                    {
                        fSlotCell    = AccessTools.Field(danceFloorSlotType, "cell");
                        fSlotPartner = AccessTools.Field(danceFloorSlotType, "partner");
                    }
                    Track2SMF.Patch(AccessTools.DeclaredMethod(danceFloorType, "Prune", Type.EmptyTypes), me,
                        prefix: nameof(SkipInInterface), prefixPriority: Priority.First, label: "MSD DanceFloor.Prune");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(danceFloorType, "Musician", Type.EmptyTypes), me,
                        prefix: nameof(PreDanceFloorMusician), prefixPriority: Priority.First, label: "MSD DanceFloor.Musician");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(danceFloorType, "Active"), me,
                        prefix: nameof(PreDanceFloorActive), finalizer: nameof(FinDanceFloorActive), label: "MSD DanceFloor.Active");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(danceFloorType, "Join", new[] { typeof(Pawn) }), me,
                        transpiler: nameof(TranspileDanceFloorJoin), label: "MSD DanceFloor.Join sort");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(danceFloorType, "ExposeData", Type.EmptyTypes), me,
                        postfix: nameof(PostDanceFloorExpose), label: "MSD DanceFloor.ExposeData slots");
                }
                if (danceSpotType != null)
                {
                    Track2SMF.Patch(AccessTools.PropertyGetter(danceSpotType, "CurrentDancer"), me,
                        prefix: nameof(PreDanceSpotCurrentDancer), prefixPriority: Priority.First, label: "MSD DanceSpot.get_CurrentDancer");
                    FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(danceSpotType, "ExposeData", Type.EmptyTypes), "MSD DanceSpot.ExposeData");
                }
                FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(bandSpotType, "ExposeData", Type.EmptyTypes), "MSD BandSpot.ExposeData");

                // 5. Deterministic sorting + ExposeData for MapComponent_MusicAudience & Building_FairPole.CrowdTick
                if (audienceCompType != null)
                {
                    fAudienceMusicians = AccessTools.Field(audienceCompType, "musicians");
                    fAudienceEngaged   = AccessTools.Field(audienceCompType, "engagedJobIds");
                    fAudienceEarshot   = AccessTools.Field(audienceCompType, "earshotTicks");
                    fAudienceLastTip   = AccessTools.Field(audienceCompType, "lastTipTick");
                    fAudiencePending   = AccessTools.Field(audienceCompType, "pending");
                    pendingTipType     = AccessTools.Inner(audienceCompType, "PendingTip");
                    if (pendingTipType != null)
                    {
                        fTipMusician = AccessTools.Field(pendingTipType, "musician");
                        fTipCell     = AccessTools.Field(pendingTipType, "cell");
                        fTipSpot     = AccessTools.Field(pendingTipType, "spot");
                        fTipAmount   = AccessTools.Field(pendingTipType, "amount");
                        fTipExpires  = AccessTools.Field(pendingTipType, "expiresTick");
                    }
                    var playDriverT = AccessTools.TypeByName("Minstrels.JobDriver_PlayInstrument");
                    if (playDriverT != null)
                    {
                        fDriverPawn         = AccessTools.Field(typeof(JobDriver), nameof(JobDriver.pawn));
                        mDriverPerforming   = AccessTools.PropertyGetter(playDriverT, "Performing");
                        mDriverCanBeHeardBy = AccessTools.DeclaredMethod(playDriverT, "CanBeHeardBy", new[] { typeof(Pawn) });
                    }
                    Track2SMF.Patch(AccessTools.DeclaredMethod(audienceCompType, "MapComponentTick", Type.EmptyTypes), me,
                        transpiler: nameof(TranspileAudienceTick), label: "MSD MusicAudience.MapComponentTick sort");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(audienceCompType, "MusicianHeardBy", new[] { typeof(Pawn) }), me,
                        prefix: nameof(PreMusicianHeardBy), prefixPriority: Priority.First, label: "MSD MusicAudience.MusicianHeardBy sort");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.ExposeData), Type.EmptyTypes), me,
                        postfix: nameof(PostBaseMapComponentExpose), label: "MSD MusicAudience ExposeData");
                }
                if (fairPoleType != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(fairPoleType, "CrowdTick", new[] { typeof(int) }), me,
                        transpiler: nameof(TranspileFairPoleCrowdTick), label: "MSD FairPole.CrowdTick sort");

                // 6. Designator_AudienceArea SyncWorker
                if (desAudienceType != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorAudienceArea, desAudienceType, shouldConstruct: false);

                // 7. Direct SyncMethod registrations
                RegIfFound(danceSpotType, "SetAudienceMode");
                RegIfFound(danceSpotType, "DevFinale", debugOnly: true);
                RegIfFound(danceSpotType, "DevTambourineMishap", debugOnly: true);
                RegIfFound(bandSpotType, "SetAudienceMode");
                RegIfFound(bandSpotType, "SetAssigned");
                RegIfFound(bandSpotType, "SetVolume");
                RegIfFound(bandSpotType, "TryEncore", debugOnly: true);
                RegIfFound(penitentCompType, "Expel");
                foreach (var dev in new[] { "DevRats", "DevVein", "DevGift", "DevSong", "DevFlu", "DevReward" })
                    RegIfFound(penitentCompType, dev, debugOnly: true);
                RegIfFound(fairPoleType, "TryStartFair");
                RegIfFound(fairPoleType, "Recheck");
                var tavernSchedT = AccessTools.TypeByName("Dancers.TavernSchedule");
                mTavernApply = tavernSchedT == null ? null : AccessTools.DeclaredMethod(tavernSchedT, "Apply", new[] { typeof(Map) });
                RegIfFound(tavernSchedT, "Apply");
                RegIfFound(AccessTools.TypeByName("Minstrels.PerformanceEvents"), "DevTrigger", debugOnly: true);

                // 8. Verified direct gizmo lambdas
                if (danceFloorType != null)    MpCompat.RegisterLambdaMethod(danceFloorType, "GetGizmos", 0, 2);
                MpCompat.RegisterLambdaMethod(bandSpotType, "GetGizmos", 3, 5, 11);
                if (danceSpotType != null)
                {
                    MpCompat.RegisterLambdaMethod(danceSpotType, "GetGizmos", 6, 8, 14);
                    foreach (var sm in MpCompat.RegisterLambdaMethod(danceSpotType, "GetGizmos", 1, 2))
                        sm.SetDebugOnly();
                }
                if (fairPoleType != null)      MpCompat.RegisterLambdaMethod(fairPoleType, "GetGizmos", 1, 4);
                if (wardrobeType != null)      MpCompat.RegisterLambdaMethod(wardrobeType, "GetGizmos", 0);
                if (compStoryFireType != null) MpCompat.RegisterLambdaMethod(compStoryFireType, "CompGetGizmosExtra", 1);

                // 9. Capturing lambdas + ITab_SimpleStorage + Window_TavernBoard + ChoiceLetter_GuestBardFee
                MP.RegisterSyncMethod(me, nameof(SyncDanceSpotCarpet));
                MP.RegisterSyncMethod(me, nameof(SyncDanceSpotAssigned));
                MP.RegisterSyncMethod(me, nameof(SyncSpotHours));
                MP.RegisterSyncMethod(me, nameof(SyncSimpleStorageAllow));
                MP.RegisterSyncMethod(me, nameof(SyncTavernBoardAutoSchedule));
                MP.RegisterSyncMethod(me, nameof(SyncInGameBardSetting));
                MP.RegisterSyncMethod(me, nameof(SyncGuestBardFeeChoice));
                MP.RegisterSyncMethod(me, nameof(SyncWorkPriority));

                if (danceSpotType != null)
                {
                    fDanceCarpet   = AccessTools.Field(danceSpotType, "carpet");
                    fDanceAssigned = AccessTools.Field(danceSpotType, "assigned");
                    mPlaceCarpet   = AccessTools.DeclaredMethod(danceSpotType, "PlaceCarpet", Type.EmptyTypes);

                    var dc109_0 = AccessTools.Inner(danceSpotType, "<>c__DisplayClass109_0");
                    var dc109_1 = AccessTools.Inner(danceSpotType, "<>c__DisplayClass109_1");
                    if (dc109_0 != null && dc109_1 != null)
                    {
                        fCarpetChosen = AccessTools.Field(dc109_1, "chosen");
                        fCarpetLocals = AccessTools.Field(dc109_1, "CS$<>8__locals1");
                        fCarpetThis   = AccessTools.Field(dc109_0, "<>4__this");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc109_1, "<ChooseCarpet>b__7"), me,
                            prefix: nameof(PreChooseCarpet), prefixPriority: Priority.First, label: "MSD DanceSpot.ChooseCarpet.b__7");
                    }

                    var dc177_0 = AccessTools.Inner(danceSpotType, "<>c__DisplayClass177_0");
                    var dc177_1 = AccessTools.Inner(danceSpotType, "<>c__DisplayClass177_1");
                    if (dc177_0 != null && dc177_1 != null)
                    {
                        fAssignDispThis   = AccessTools.Field(dc177_0, "<>4__this");
                        fAssignDispPawn   = AccessTools.Field(dc177_1, "pawn");
                        fAssignDispLocals = AccessTools.Field(dc177_1, "CS$<>8__locals1");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc177_0, "<AssignOptions>b__1"), me,
                            prefix: nameof(PreAssignDanceNone), prefixPriority: Priority.First, label: "MSD DanceSpot.AssignOptions.b__1");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc177_1, "<AssignOptions>b__2"), me,
                            prefix: nameof(PreAssignDancePawn), prefixPriority: Priority.First, label: "MSD DanceSpot.AssignOptions.b__2");
                    }
                }

                if (compGuestPayType != null)
                {
                    var dcC = AccessTools.Inner(compGuestPayType, "<>c");
                    var mAutoPay = dcC == null ? null : AccessTools.DeclaredMethod(dcC, "<CompGetGizmosExtra>b__0_7");
                    if (mAutoPay != null)
                        Track2SMF.Patch(mAutoPay, me, prefix: nameof(PreToggleBardAutoPay), prefixPriority: Priority.First, label: "MSD CompGuestBardPay autoPay");
                }

                if (simpleTabType != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(simpleTabType, "FillTab", Type.EmptyTypes), me,
                        transpiler: nameof(TranspileSimpleStorageFillTab), label: "MSD ITab_SimpleStorage.FillTab");

                if (tavernWinType != null && tavernCompType != null)
                {
                    fTavernAuto   = AccessTools.Field(tavernCompType, "autoSchedule");
                    fTavernWinMap = AccessTools.Field(tavernWinType, "map");

                    Track2SMF.Patch(AccessTools.DeclaredMethod(tavernWinType, "DoWindowContents", new[] { typeof(Rect) }), me,
                        prefix: nameof(PreTavernDoWindow), postfix: nameof(PostTavernDoWindow),
                        transpiler: nameof(TranspileTavernDoWindow), label: "MSD Window_TavernBoard.DoWindowContents");

                    var dc14 = AccessTools.Inner(tavernWinType, "<>c__DisplayClass14_0");
                    if (dc14 != null)
                    {
                        fBandRowB = AccessTools.Field(dc14, "b");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc14, "<BandRow>b__1"), me, prefix: nameof(PreBandRowStart), prefixPriority: Priority.First, label: "MSD TavernBoard BandRow start");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc14, "<BandRow>b__3"), me, prefix: nameof(PreBandRowEnd),   prefixPriority: Priority.First, label: "MSD TavernBoard BandRow end");
                    }
                    var dc15 = AccessTools.Inner(tavernWinType, "<>c__DisplayClass15_0");
                    if (dc15 != null)
                    {
                        fDanceRowD = AccessTools.Field(dc15, "d");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc15, "<DanceRow>b__1"), me, prefix: nameof(PreDanceRowStart), prefixPriority: Priority.First, label: "MSD TavernBoard DanceRow start");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc15, "<DanceRow>b__3"), me, prefix: nameof(PreDanceRowEnd),   prefixPriority: Priority.First, label: "MSD TavernBoard DanceRow end");
                    }
                    var dc16 = AccessTools.Inner(tavernWinType, "<>c__DisplayClass16_0");
                    if (dc16 != null)
                    {
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc16, "<BardRows>b__1"), me, prefix: nameof(PreBardStoryStart),  prefixPriority: Priority.First, label: "MSD TavernBoard BardStoryStart");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc16, "<BardRows>b__3"), me, prefix: nameof(PreBardStoryEnd),    prefixPriority: Priority.First, label: "MSD TavernBoard BardStoryEnd");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc16, "<BardRows>b__5"), me, prefix: nameof(PreBardStreetStart), prefixPriority: Priority.First, label: "MSD TavernBoard BardStreetStart");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc16, "<BardRows>b__7"), me, prefix: nameof(PreBardStreetEnd),   prefixPriority: Priority.First, label: "MSD TavernBoard BardStreetEnd");
                    }
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tavernWinType, "BardRows"), me,
                        transpiler: nameof(TranspileBardRowsWorkPriority), label: "MSD Window_TavernBoard.BardRows SetPriority");
                }

                if (letterFeeType != null)
                {
                    fLetterGuest    = AccessTools.Field(letterFeeType, "guest");
                    fLetterFee      = AccessTools.Field(letterFeeType, "fee");
                    mTakeSilver     = AccessTools.DeclaredMethod(letterFeeType, "TakeSilver", new[] { typeof(Map), typeof(int) });
                    mColonySilver   = AccessTools.DeclaredMethod(letterFeeType, "ColonySilver", new[] { typeof(Map) });
                    mBardPerksPaid  = AccessTools.DeclaredMethod("Minstrels.BardPerks:OnFeePaid", new[] { typeof(Pawn) });
                    fGuestBardsList = guestBardsCompType == null ? null : AccessTools.Field(guestBardsCompType, "guests");

                    var dc5 = AccessTools.Inner(letterFeeType, "<>c__DisplayClass5_0");
                    if (dc5 != null)
                    {
                        fLetterDispThis = AccessTools.Field(dc5, "<>4__this");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc5, "<get_Choices>b__0"), me, prefix: nameof(PreBardFeeClose),     prefixPriority: Priority.First, label: "MSD GuestBardFee Close");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc5, "<get_Choices>b__1"), me, prefix: nameof(PreBardFeePayAlways), prefixPriority: Priority.First, label: "MSD GuestBardFee PayAlways");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc5, "<get_Choices>b__2"), me, prefix: nameof(PreBardFeePay),       prefixPriority: Priority.First, label: "MSD GuestBardFee Pay");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc5, "<get_Choices>b__3"), me, prefix: nameof(PreBardFeeRefuse),    prefixPriority: Priority.First, label: "MSD GuestBardFee Refuse");
                    }
                }

                // 10. Persist the 5 in-game MinstrelsSettings in save/join stream via GameComponent_BardQuests.ExposeData
                var bardQuestsGcT = AccessTools.TypeByName("Minstrels.GameComponent_BardQuests");
                if (bardQuestsGcT != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(bardQuestsGcT, "ExposeData", Type.EmptyTypes), me,
                        postfix: nameof(PostBardQuestsExposeData), label: "MSD GameComponent_BardQuests.ExposeData");

                // 11. Static resets missed by GameComponent_StaticReset
                Track2SMF.RegisterReset(ResetStatics);

                Log.Message(Tag + "Medieval Song & Dance Wave 2B compat initialized.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void RegIfFound(Type t, string name, bool debugOnly = false)
        {
            var m = t == null ? null : AccessTools.DeclaredMethod(t, name);
            if (m == null) { Log.Warning($"{Tag}method not found: {t?.FullName}.{name}"); return; }
            var sm = MP.RegisterSyncMethod(m);
            if (debugOnly) sm.SetDebugOnly();
        }

        // ---- 2. Designator_AreaBard SelectedUpdate (create: false) ----
        private static bool PreBardAreaSelectedUpdate(Designator __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            GenUI.RenderMouseoverBracket();
            var area = mBardAreaGet?.Invoke(null, new object[] { __instance.Map, false }) as Area;
            area?.MarkForDraw();
            return false;
        }

        // ---- 3. Isolate ThrowMetaIcon Rand inside PlayTick & TryFrontRowPeek ----
        private static IEnumerable<CodeInstruction> TranspileIsolateThrowMetaIcon(IEnumerable<CodeInstruction> instr, MethodBase orig)
        {
            var target = AccessTools.Method(typeof(FleckMaker), nameof(FleckMaker.ThrowMetaIcon),
                new[] { typeof(IntVec3), typeof(Map), typeof(FleckDef), typeof(float) });
            var helper = AccessTools.Method(typeof(FieldV2MedievalSongAndDanceFull), nameof(ThrowMetaIconIsolated));
            int n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(target))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    n++;
                }
                yield return ci;
            }
            if (n == 0) Log.Warning($"{Tag}ThrowMetaIcon not found in {orig?.FullDescription()}");
        }

        private static void ThrowMetaIconIsolated(IntVec3 cell, Map map, FleckDef fleckDef, float velocitySpeed)
        {
            if (!MP.IsInMultiplayer)
            {
                FleckMaker.ThrowMetaIcon(cell, map, fleckDef, velocitySpeed);
                return;
            }
            Rand.PushState();
            try { FleckMaker.ThrowMetaIcon(cell, map, fleckDef, velocitySpeed); }
            finally { Rand.PopState(); }
        }

        // ---- 4. DanceFloor & DanceSpot UI guards ----
        private static bool SkipInInterface() => !MP.IsInMultiplayer || !MP.InInterface;

        private static bool PreDanceFloorMusician(object __instance, ref Pawn __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            __result = mFindMusician?.Invoke(__instance, null) as Pawn;
            return false;
        }

        private static void PreDanceFloorActive(object __instance, out (bool saved, int tick, Pawn src) __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || fFloorLastMusicTick == null || fFloorLastSource == null)
            {
                __state = default;
                return;
            }
            __state = (true, (int)fFloorLastMusicTick.GetValue(__instance), fFloorLastSource.GetValue(__instance) as Pawn);
        }

        private static void FinDanceFloorActive(object __instance, (bool saved, int tick, Pawn src) __state)
        {
            if (!__state.saved) return;
            fFloorLastMusicTick.SetValue(__instance, __state.tick);
            fFloorLastSource.SetValue(__instance, __state.src);
        }

        private static bool PreDanceSpotCurrentDancer(Building __instance, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            __result = null;
            if (__instance == null || !__instance.Spawned || __instance.Map == null || dancerJobType == null)
                return false;
            var pawns = __instance.Map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                var drv = p?.jobs?.curDriver;
                if (drv != null && dancerJobType.IsInstanceOfType(drv) && p.CurJob != null && p.CurJob.GetTarget(TargetIndex.A).Thing == __instance)
                {
                    __result = drv;
                    break;
                }
            }
            return false;
        }

        // ---- 5. Deterministic sorting & ExposeData ----
        private static IEnumerable<CodeInstruction> TranspileAudienceTick(IEnumerable<CodeInstruction> instr)
        {
            var addRange = AccessTools.DeclaredMethod(typeof(List<Pawn>), nameof(List<Pawn>.AddRange), new[] { typeof(IEnumerable<Pawn>) });
            var helper   = AccessTools.Method(typeof(FieldV2MedievalSongAndDanceFull), nameof(AddRangePawnsSorted));
            int n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(addRange))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    n++;
                }
                yield return ci;
            }
            if (n < 2) Log.Warning($"{Tag}MusicAudience.MapComponentTick replaced {n} AddRange calls (expected 2).");
        }

        private static void AddRangePawnsSorted(List<Pawn> dst, IEnumerable<Pawn> src)
        {
            if (dst == null || src == null) return;
            if (!MP.IsInMultiplayer) { dst.AddRange(src); return; }
            int start = dst.Count;
            dst.AddRange(src);
            if (dst.Count - start > 1)
                dst.Sort(start, dst.Count - start, PawnIdComparer.Instance);
        }

        private sealed class PawnIdComparer : IComparer<Pawn>
        {
            public static readonly PawnIdComparer Instance = new PawnIdComparer();
            public int Compare(Pawn a, Pawn b) => (a?.thingIDNumber ?? int.MaxValue).CompareTo(b?.thingIDNumber ?? int.MaxValue);
        }

        private static bool PreMusicianHeardBy(object __instance, Pawn p, ref object __result)
        {
            if (!MP.IsInMultiplayer || fAudienceMusicians == null || mDriverPerforming == null || mDriverCanBeHeardBy == null) return true;
            __result = null;
            if (fAudienceMusicians.GetValue(__instance) is not IEnumerable musicians) return false;
            var ordered = new List<(int id, object drv)>();
            foreach (var d in musicians)
            {
                if (d == null) continue;
                var mp = fDriverPawn.GetValue(d) as Pawn;
                if (mp == null) continue;
                ordered.Add((mp.thingIDNumber, d));
            }
            ordered.Sort((a, b) => a.id.CompareTo(b.id));
            for (int i = 0; i < ordered.Count; i++)
            {
                var d = ordered[i].drv;
                if ((bool)mDriverPerforming.Invoke(d, null) && (bool)mDriverCanBeHeardBy.Invoke(d, new object[] { p }))
                {
                    __result = d;
                    break;
                }
            }
            return false;
        }

        private static void PostBaseMapComponentExpose(MapComponent __instance)
        {
            if (__instance == null || __instance.GetType() != audienceCompType) return;
            var st = AudienceScribe.GetOrCreateValue(__instance);
            var eng = fAudienceEngaged?.GetValue(__instance) as Dictionary<Pawn, int>;
            var ear = fAudienceEarshot?.GetValue(__instance) as Dictionary<Pawn, int>;
            var tip = fAudienceLastTip?.GetValue(__instance) as Dictionary<Pawn, int>;
            var pnd = fAudiencePending?.GetValue(__instance) as IDictionary;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                st.engaged = FilterLivePawnIntDict(eng);
                st.earshot = FilterLivePawnIntDict(ear);
                st.lastTip = FilterLivePawnIntDict(tip);
                st.pPawns = new List<Pawn>(); st.pMusicians = new List<Pawn>(); st.pCells = new List<IntVec3>();
                st.pSpots = new List<Thing>(); st.pAmounts = new List<int>(); st.pExpires = new List<int>();
                if (pnd != null)
                {
                    foreach (DictionaryEntry de in pnd)
                    {
                        if (de.Key is not Pawn pk || pk.Destroyed || pk.Discarded || de.Value == null) continue;
                        var mus = fTipMusician.GetValue(de.Value) as Pawn;
                        if (mus == null || mus.Destroyed || mus.Discarded) continue;
                        var spot = fTipSpot.GetValue(de.Value) as Thing;
                        if (spot != null && (spot.Destroyed || spot.Discarded)) spot = null;
                        st.pPawns.Add(pk);
                        st.pMusicians.Add(mus);
                        st.pCells.Add((IntVec3)fTipCell.GetValue(de.Value));
                        st.pSpots.Add(spot);
                        st.pAmounts.Add((int)fTipAmount.GetValue(de.Value));
                        st.pExpires.Add((int)fTipExpires.GetValue(de.Value));
                    }
                }
            }

            Scribe_Collections.Look(ref st.engaged, "mp_engagedJobIds", LookMode.Reference, LookMode.Value, ref st.engK, ref st.engV);
            Scribe_Collections.Look(ref st.earshot, "mp_earshotTicks",  LookMode.Reference, LookMode.Value, ref st.earK, ref st.earV);
            Scribe_Collections.Look(ref st.lastTip, "mp_lastTipTick",   LookMode.Reference, LookMode.Value, ref st.tipK, ref st.tipV);
            Scribe_Collections.Look(ref st.pPawns,     "mp_pendingPawns",     LookMode.Reference);
            Scribe_Collections.Look(ref st.pMusicians, "mp_pendingMusicians", LookMode.Reference);
            Scribe_Collections.Look(ref st.pCells,     "mp_pendingCells",     LookMode.Value);
            Scribe_Collections.Look(ref st.pSpots,     "mp_pendingSpots",     LookMode.Reference);
            Scribe_Collections.Look(ref st.pAmounts,   "mp_pendingAmounts",   LookMode.Value);
            Scribe_Collections.Look(ref st.pExpires,   "mp_pendingExpires",   LookMode.Value);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                CopyPawnIntDict(st.engaged, eng);
                CopyPawnIntDict(st.earshot, ear);
                CopyPawnIntDict(st.lastTip, tip);
                if (pnd != null && pendingTipType != null)
                {
                    pnd.Clear();
                    if (st.pPawns != null && st.pMusicians != null && st.pCells != null && st.pSpots != null && st.pAmounts != null && st.pExpires != null)
                    {
                        int n = Math.Min(st.pPawns.Count, Math.Min(st.pMusicians.Count, Math.Min(st.pCells.Count, Math.Min(st.pSpots.Count, Math.Min(st.pAmounts.Count, st.pExpires.Count)))));
                        for (int i = 0; i < n; i++)
                        {
                            if (st.pPawns[i] == null || st.pMusicians[i] == null) continue;
                            var pt = Activator.CreateInstance(pendingTipType);
                            fTipMusician.SetValue(pt, st.pMusicians[i]);
                            fTipCell.SetValue(pt, st.pCells[i]);
                            fTipSpot.SetValue(pt, st.pSpots[i] != null && bandSpotType.IsInstanceOfType(st.pSpots[i]) ? st.pSpots[i] : null);
                            fTipAmount.SetValue(pt, st.pAmounts[i]);
                            fTipExpires.SetValue(pt, st.pExpires[i]);
                            pnd[st.pPawns[i]] = pt;
                        }
                    }
                }
                st.engaged = null; st.earshot = null; st.lastTip = null;
                st.engK = null; st.engV = null; st.earK = null; st.earV = null; st.tipK = null; st.tipV = null;
                st.pPawns = null; st.pMusicians = null; st.pCells = null; st.pSpots = null; st.pAmounts = null; st.pExpires = null;
            }
        }

        private static Dictionary<Pawn, int> FilterLivePawnIntDict(Dictionary<Pawn, int> src)
        {
            var dst = new Dictionary<Pawn, int>();
            if (src == null) return dst;
            foreach (var kv in src)
            {
                if (kv.Key != null && !kv.Key.Destroyed && !kv.Key.Discarded)
                    dst[kv.Key] = kv.Value;
            }
            return dst;
        }

        private static void CopyPawnIntDict(Dictionary<Pawn, int> src, Dictionary<Pawn, int> dst)
        {
            if (dst == null) return;
            dst.Clear();
            if (src == null) return;
            foreach (var kv in src)
                if (kv.Key != null) dst[kv.Key] = kv.Value;
        }

        private static IEnumerable<CodeInstruction> TranspileDanceFloorJoin(IEnumerable<CodeInstruction> instr)
        {
            if (danceFloorSlotType == null) return instr;
            var kvType = typeof(KeyValuePair<,>).MakeGenericType(typeof(Pawn), danceFloorSlotType);
            var enumToList = typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "ToList" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                .MakeGenericMethod(kvType);
            var helper = AccessTools.Method(typeof(FieldV2MedievalSongAndDanceFull), nameof(SortedSlotsList))
                .MakeGenericMethod(danceFloorSlotType);
            var list = new List<CodeInstruction>(instr);
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Calls(enumToList))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = helper;
                    n++;
                }
            }
            if (n == 0) Log.Warning(Tag + "Building_DanceFloor.Join: slots.ToList() call not found.");
            return list;
        }

        private static List<KeyValuePair<Pawn, TSlot>> SortedSlotsList<TSlot>(IEnumerable<KeyValuePair<Pawn, TSlot>> src)
        {
            var result = src.ToList();
            if (MP.IsInMultiplayer && result.Count > 1)
                result.Sort((a, b) => (a.Key?.thingIDNumber ?? int.MaxValue).CompareTo(b.Key?.thingIDNumber ?? int.MaxValue));
            return result;
        }

        private static void PostDanceFloorExpose(Building __instance)
        {
            if (__instance == null || fFloorSlots == null || danceFloorSlotType == null) return;
            var slots = fFloorSlots.GetValue(__instance) as IDictionary;
            var st = FloorSlotScribe.GetOrCreateValue(__instance);
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                st.pawns = new List<Pawn>(); st.cells = new List<IntVec3>(); st.partners = new List<Pawn>();
                if (slots != null)
                {
                    foreach (DictionaryEntry de in slots)
                    {
                        if (de.Key is not Pawn pk || pk.Destroyed || pk.Discarded || de.Value == null) continue;
                        st.pawns.Add(pk);
                        st.cells.Add((IntVec3)fSlotCell.GetValue(de.Value));
                        var partner = fSlotPartner.GetValue(de.Value) as Pawn;
                        if (partner != null && (partner.Destroyed || partner.Discarded)) partner = null;
                        st.partners.Add(partner);
                    }
                }
            }
            Scribe_Collections.Look(ref st.pawns,    "mp_floorSlotPawns",    LookMode.Reference);
            Scribe_Collections.Look(ref st.cells,    "mp_floorSlotCells",    LookMode.Value);
            Scribe_Collections.Look(ref st.partners, "mp_floorSlotPartners", LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (slots != null)
                {
                    slots.Clear();
                    if (st.pawns != null && st.cells != null && st.partners != null)
                    {
                        int n = Math.Min(st.pawns.Count, Math.Min(st.cells.Count, st.partners.Count));
                        for (int i = 0; i < n; i++)
                        {
                            if (st.pawns[i] == null) continue;
                            var s = Activator.CreateInstance(danceFloorSlotType);
                            fSlotCell.SetValue(s, st.cells[i]);
                            fSlotPartner.SetValue(s, st.partners[i]);
                            slots[st.pawns[i]] = s;
                        }
                    }
                }
                st.pawns = null; st.cells = null; st.partners = null;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileFairPoleCrowdTick(IEnumerable<CodeInstruction> instr)
        {
            var enumToList = typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "ToList" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                .MakeGenericMethod(typeof(Pawn));
            var helper = AccessTools.Method(typeof(FieldV2MedievalSongAndDanceFull), nameof(SortedPawnList));
            int n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(enumToList))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    n++;
                }
                yield return ci;
            }
            if (n == 0) Log.Warning(Tag + "Building_FairPole.CrowdTick: crowd.ToList() call not found.");
        }

        private static List<Pawn> SortedPawnList(IEnumerable<Pawn> src)
        {
            var result = src.ToList();
            if (MP.IsInMultiplayer && result.Count > 1)
                result.Sort(PawnIdComparer.Instance);
            return result;
        }

        // ---- 6. Designator_AudienceArea SyncWorker ----
        private static void SyncDesignatorAudienceArea(SyncWorker sync, ref Designator obj)
        {
            if (sync.isWriting)
            {
                sync.Write((Thing)fDesOwner.GetValue(obj));
                sync.Write((bool)fDesAdd.GetValue(obj));
            }
            else
            {
                obj = (Designator)Activator.CreateInstance(desAudienceType, sync.Read<Thing>(), sync.Read<bool>());
            }
        }

        // ---- 9. Capturing lambdas / ITab / TavernBoard / GuestBardFee ----
        private static bool PreChooseCarpet(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var chosen = fCarpetChosen?.GetValue(__instance) as TerrainDef;
            var locals = fCarpetLocals?.GetValue(__instance);
            var spot = locals == null ? null : fCarpetThis?.GetValue(locals) as Building;
            if (spot == null) return true;
            SyncDanceSpotCarpet(spot, chosen);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDanceSpotCarpet(Building spot, TerrainDef carpet)
        {
            if (spot == null || spot.Destroyed) return;
            fDanceCarpet?.SetValue(spot, carpet);
            mPlaceCarpet?.Invoke(spot, null);
        }

        private static bool PreAssignDanceNone(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var spot = fAssignDispThis?.GetValue(__instance) as Building;
            if (spot == null) return true;
            SyncDanceSpotAssigned(spot, null);
            return false;
        }

        private static bool PreAssignDancePawn(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var pawn = fAssignDispPawn?.GetValue(__instance) as Pawn;
            var locals = fAssignDispLocals?.GetValue(__instance);
            var spot = locals == null ? null : fAssignDispThis?.GetValue(locals) as Building;
            if (spot == null) return true;
            SyncDanceSpotAssigned(spot, pawn);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDanceSpotAssigned(Building spot, Pawn pawn)
        {
            if (spot == null || spot.Destroyed) return;
            fDanceAssigned?.SetValue(spot, pawn);
        }

        private static bool PreBandRowStart(object __instance, int h)  => InterceptSpotHour(fBandRowB?.GetValue(__instance) as Building, true, h);
        private static bool PreBandRowEnd(object __instance, int h)    => InterceptSpotHour(fBandRowB?.GetValue(__instance) as Building, false, h);
        private static bool PreDanceRowStart(object __instance, int h) => InterceptSpotHour(fDanceRowD?.GetValue(__instance) as Building, true, h);
        private static bool PreDanceRowEnd(object __instance, int h)   => InterceptSpotHour(fDanceRowD?.GetValue(__instance) as Building, false, h);

        private static bool InterceptSpotHour(Building spot, bool isStart, int hour)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || spot == null) return true;
            SyncSpotHours(spot, isStart, hour);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSpotHours(Building spot, bool isStart, int hour)
        {
            if (spot == null || spot.Destroyed) return;
            AccessTools.Field(spot.GetType(), isStart ? "startHour" : "endHour")?.SetValue(spot, hour);
        }

        private static bool PreToggleBardAutoPay()
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var s = fSettingsStatic?.GetValue(null);
            if (s == null || fBardAutoPay == null) return true;
            bool next = !(bool)fBardAutoPay.GetValue(s);
            SyncInGameBardSetting(0, 0, next);
            return false;
        }

        private static bool PreBardStoryStart(int h)  => InterceptBardSetting(1, h);
        private static bool PreBardStoryEnd(int h)    => InterceptBardSetting(2, h);
        private static bool PreBardStreetStart(int h) => InterceptBardSetting(3, h);
        private static bool PreBardStreetEnd(int h)   => InterceptBardSetting(4, h);

        private static bool InterceptBardSetting(int which, int h)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            SyncInGameBardSetting(which, h, false);
            return false;
        }

        private static void CaptureLocalMinstrelSettingsIfNeeded()
        {
            if (savedLocalMinstrelSettings) return;
            var s = fSettingsStatic?.GetValue(null);
            if (s == null) return;
            if (fBardAutoPay != null) origBardAutoPay = (bool)fBardAutoPay.GetValue(s);
            if (fBardStoryH != null) origBardStoryH = (int)fBardStoryH.GetValue(s);
            if (fBardStoryEndH != null) origBardStoryEndH = (int)fBardStoryEndH.GetValue(s);
            if (fBardStreetH != null) origBardStreetH = (int)fBardStreetH.GetValue(s);
            if (fBardStreetEndH != null) origBardStreetEndH = (int)fBardStreetEndH.GetValue(s);
            savedLocalMinstrelSettings = true;
        }

        private static void PostBardQuestsExposeData()
        {
            if (!MP.IsInMultiplayer) return;
            var s = fSettingsStatic?.GetValue(null);
            if (s == null) return;

            bool autoPay   = fBardAutoPay != null && (bool)fBardAutoPay.GetValue(s);
            int storyH     = fBardStoryH != null ? (int)fBardStoryH.GetValue(s) : 19;
            int storyEndH  = fBardStoryEndH != null ? (int)fBardStoryEndH.GetValue(s) : 23;
            int streetH    = fBardStreetH != null ? (int)fBardStreetH.GetValue(s) : 7;
            int streetEndH = fBardStreetEndH != null ? (int)fBardStreetEndH.GetValue(s) : 21;

            Scribe_Values.Look(ref autoPay,    "mp_bardAutoPay",       false, forceSave: true);
            Scribe_Values.Look(ref storyH,     "mp_bardStoryHour",     19,    forceSave: true);
            Scribe_Values.Look(ref storyEndH,  "mp_bardStoryEndHour",  23,    forceSave: true);
            Scribe_Values.Look(ref streetH,    "mp_bardStreetHour",    7,     forceSave: true);
            Scribe_Values.Look(ref streetEndH, "mp_bardStreetEndHour", 21,    forceSave: true);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                CaptureLocalMinstrelSettingsIfNeeded();
                fBardAutoPay?.SetValue(s, autoPay);
                fBardStoryH?.SetValue(s, storyH);
                fBardStoryEndH?.SetValue(s, storyEndH);
                fBardStreetH?.SetValue(s, streetH);
                fBardStreetEndH?.SetValue(s, streetEndH);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncInGameBardSetting(int which, int intVal, bool boolVal)
        {
            var s = fSettingsStatic?.GetValue(null) as ModSettings;
            if (s == null) return;
            CaptureLocalMinstrelSettingsIfNeeded();
            if (which == 0) fBardAutoPay?.SetValue(s, boolVal);
            else if (which == 1) fBardStoryH?.SetValue(s, intVal);
            else if (which == 2) fBardStoryEndH?.SetValue(s, intVal);
            else if (which == 3) fBardStreetH?.SetValue(s, intVal);
            else if (which == 4) fBardStreetEndH?.SetValue(s, intVal);
            if (MP.IsExecutingSyncCommandIssuedBySelf)
            {
                if (which == 0) (fModInstance?.GetValue(null) as Mod)?.WriteSettings();
                else s.Write();
            }
        }

        // ---- ITab_SimpleStorage ----
        private static IEnumerable<CodeInstruction> TranspileSimpleStorageFillTab(IEnumerable<CodeInstruction> instr)
        {
            var setAllow = AccessTools.DeclaredMethod(typeof(ThingFilter), nameof(ThingFilter.SetAllow), new[] { typeof(ThingDef), typeof(bool) });
            var helper   = AccessTools.Method(typeof(FieldV2MedievalSongAndDanceFull), nameof(SetSimpleStorageAllowHelper));
            int n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(setAllow))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0) { labels = new List<Label>(ci.labels) };
                    ci.labels.Clear();
                    yield return new CodeInstruction(OpCodes.Call, helper);
                    n++;
                }
                else yield return ci;
            }
            if (n < 3) Log.Warning($"{Tag}ITab_SimpleStorage.FillTab replaced {n} SetAllow calls (expected 3).");
        }

        private static void SetSimpleStorageAllowHelper(ThingFilter filter, ThingDef def, bool allow, ITab tab)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
            {
                filter?.SetAllow(def, allow);
                return;
            }
            if (tab?.SelThing != null && def != null)
                SyncSimpleStorageAllow(tab.SelThing, def, allow);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSimpleStorageAllow(Thing storage, ThingDef def, bool allow)
        {
            if (storage is IStoreSettingsParent p && def != null)
                p.GetStoreSettings()?.filter?.SetAllow(def, allow);
        }

        // ---- Window_TavernBoard ----
        private static void PreTavernDoWindow(object __instance, out (bool active, Map map, object comp, bool before) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null || fTavernWinMap == null || fTavernAuto == null) return;
            var map = fTavernWinMap.GetValue(__instance) as Map;
            var comp = map?.GetComponent(tavernCompType);
            if (comp == null) return;
            __state = (true, map, comp, (bool)fTavernAuto.GetValue(comp));
        }

        private static void PostTavernDoWindow((bool active, Map map, object comp, bool before) __state)
        {
            if (!__state.active) return;
            bool after = (bool)fTavernAuto.GetValue(__state.comp);
            if (after != __state.before)
            {
                fTavernAuto.SetValue(__state.comp, __state.before);
                SyncTavernBoardAutoSchedule(__state.map, after);
            }
        }

        // Skip ONLY the first TavernSchedule.Apply(map) (per-frame inside `if (component.autoSchedule)`), keep button's Apply (already synced).
        private static IEnumerable<CodeInstruction> TranspileTavernDoWindow(IEnumerable<CodeInstruction> instr)
        {
            if (mTavernApply == null) return instr;
            var helper = AccessTools.Method(typeof(FieldV2MedievalSongAndDanceFull), nameof(TavernAutoApplySkipInMp));
            var list = new List<CodeInstruction>(instr);
            int seen = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Calls(mTavernApply))
                {
                    seen++;
                    if (seen == 1)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = helper;
                    }
                }
            }
            if (seen < 2) Log.Warning($"{Tag}Window_TavernBoard.DoWindowContents saw {seen} TavernSchedule.Apply calls (expected 2).");
            return list;
        }

        private static int TavernAutoApplySkipInMp(Map map)
        {
            if (MP.IsInMultiplayer) return 0;
            return (int)(mTavernApply?.Invoke(null, new object[] { map }) ?? 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncTavernBoardAutoSchedule(Map map, bool val)
        {
            var comp = map?.GetComponent(tavernCompType);
            if (comp == null) return;
            fTavernAuto?.SetValue(comp, val);
            if (val) mTavernApply?.Invoke(null, new object[] { map });
        }

        private static IEnumerable<CodeInstruction> TranspileBardRowsWorkPriority(IEnumerable<CodeInstruction> instr)
        {
            var setPrio = AccessTools.DeclaredMethod(typeof(Pawn_WorkSettings), nameof(Pawn_WorkSettings.SetPriority), new[] { typeof(WorkTypeDef), typeof(int) });
            var helper  = AccessTools.Method(typeof(FieldV2MedievalSongAndDanceFull), nameof(SetBardWorkPriorityHelper));
            int n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(setPrio))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    n++;
                }
                yield return ci;
            }
            if (n < 2) Log.Warning($"{Tag}Window_TavernBoard.BardRows replaced {n} SetPriority calls (expected 2).");
        }

        private static void SetBardWorkPriorityHelper(Pawn_WorkSettings ws, WorkTypeDef w, int prio)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
            {
                ws?.SetPriority(w, prio);
                return;
            }
            if (ws?.pawn != null && w != null)
                SyncWorkPriority(ws.pawn, w, prio);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncWorkPriority(Pawn pawn, WorkTypeDef work, int prio)
        {
            if (pawn?.workSettings != null && work != null)
                pawn.workSettings.SetPriority(work, prio);
        }

        // ---- ChoiceLetter_GuestBardFee (no letter-dependent early return) ----
        private static bool PreBardFeeClose(object __instance)     => InterceptBardFee(__instance, 3);
        private static bool PreBardFeePayAlways(object __instance) => InterceptBardFee(__instance, 1);
        private static bool PreBardFeePay(object __instance)       => InterceptBardFee(__instance, 0);
        private static bool PreBardFeeRefuse(object __instance)    => InterceptBardFee(__instance, 2);

        private static bool InterceptBardFee(object closure, int choice)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var letter = fLetterDispThis?.GetValue(closure) as ChoiceLetter;
            if (letter == null) return true;
            var guest = fLetterGuest?.GetValue(letter) as Pawn;
            int fee = fLetterFee != null ? (int)fLetterFee.GetValue(letter) : 0;
            SyncGuestBardFeeChoice(letter.ID, guest, fee, choice);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncGuestBardFeeChoice(int letterId, Pawn guest, int fee, int choice)
        {
            var letter = FieldV2SavePruneUtil.FindChoiceLetterById(letterId, letterFeeType);
            if (HandledGuestBardFeeIds.Contains(letterId))
            {
                if (letter != null) Find.LetterStack?.RemoveLetter(letter);
                return;
            }

            if (choice == 0 || choice == 1)
            {
                var map = guest?.MapHeld;
                int avail = (map != null && mColonySilver != null) ? (int)mColonySilver.Invoke(null, new object[] { map }) : 0;
                if (map == null || guest == null || guest.Dead)
                    return;
                if (avail < fee)
                {
                    if (MP.IsExecutingSyncCommandIssuedBySelf)
                        Messages.Message("MM_GuestBardNoSilver".Translate(avail), MessageTypeDefOf.RejectInput, historical: false);
                    return;
                }

                HandledGuestBardFeeIds.Add(letterId);
                if (choice == 1)
                {
                    CaptureLocalMinstrelSettingsIfNeeded();
                    var s = fSettingsStatic?.GetValue(null);
                    if (s != null) fBardAutoPay?.SetValue(s, true);
                    if (MP.IsExecutingSyncCommandIssuedBySelf)
                        (fModInstance?.GetValue(null) as Mod)?.WriteSettings();
                }
                mTakeSilver?.Invoke(null, new object[] { map, fee });
                guest.Faction?.TryAffectGoodwillWith(Faction.OfPlayer, 5, canSendMessage: true, canSendHostilityLetter: true, HistoryEventDefOf.GaveGift);
                mBardPerksPaid?.Invoke(null, new object[] { guest });
            }
            else if (choice == 2)
            {
                HandledGuestBardFeeIds.Add(letterId);
                var map = guest?.MapHeld;
                if (guest != null && !guest.Dead)
                {
                    guest.Faction?.TryAffectGoodwillWith(Faction.OfPlayer, -5);
                    var gbComp = map == null || guestBardsCompType == null ? null : map.GetComponent(guestBardsCompType);
                    if (gbComp != null && fGuestBardsList?.GetValue(gbComp) is IList gl) gl.Remove(guest);
                    guest.jobs?.EndCurrentJob(JobCondition.InterruptForced);
                    guest.GetLord()?.RemovePawn(guest);
                    if (guest.Spawned)
                        LordMaker.MakeNewLord(guest.Faction, new LordJob_ExitMapBest(LocomotionUrgency.Walk, canDig: true), guest.Map, new[] { guest });
                }
            }
            else
            {
                HandledGuestBardFeeIds.Add(letterId);
            }

            if (letter != null) Find.LetterStack?.RemoveLetter(letter);
        }

        private static void ResetStatics()
        {
            HandledGuestBardFeeIds.Clear();
            if (savedLocalMinstrelSettings)
            {
                var s = fSettingsStatic?.GetValue(null);
                if (s != null)
                {
                    fBardAutoPay?.SetValue(s, origBardAutoPay);
                    fBardStoryH?.SetValue(s, origBardStoryH);
                    fBardStoryEndH?.SetValue(s, origBardStoryEndH);
                    fBardStreetH?.SetValue(s, origBardStreetH);
                    fBardStreetEndH?.SetValue(s, origBardStreetEndH);
                }
                savedLocalMinstrelSettings = false;
            }
            AccessTools.DeclaredMethod("Minstrels.GameComponent_StaticReset:Reset", Type.EmptyTypes)?.Invoke(null, null);
            (AccessTools.Field("Minstrels.PerformanceEvents:pendingThrows")?.GetValue(null) as IList)?.Clear();
            (AccessTools.Field("Minstrels.PerformanceEvents:pendingFixes")?.GetValue(null) as IList)?.Clear();
            AccessTools.PropertySetter("Minstrels.PerformanceEvents:DevForce")?.Invoke(null, new object[] { false });
            if (danceSpotType != null) AccessTools.Field(danceSpotType, "devJealousy")?.SetValue(null, false);
            AccessTools.Field("Minstrels.BardTales:lastTale")?.SetValue(null, null);
            AccessTools.Field("Minstrels.JobGiver_SellerAtWagon:calls")?.SetValue(null, 0);
            AccessTools.Field("Minstrels.MusicUtility:lastRealTempo")?.SetValue(null, 1f);
            AccessTools.Field("Minstrels.TroupeFaction:failed")?.SetValue(null, false);
            AccessTools.Field("Minstrels.MapComponent_Juggling:broken")?.SetValue(null, false);
            if (musicAnimType != null)
            {
                AccessTools.Field(musicAnimType, "pausedTotal")?.SetValue(null, 0.0);
                AccessTools.Field(musicAnimType, "lastReal")?.SetValue(null, 0.0);
                AccessTools.Field(musicAnimType, "lastPaused")?.SetValue(null, false);
            }
        }
    }

    // =========================================================================
    // 4. forti.rimfeast (RimFeast.dll)
    // =========================================================================
    [MpCompatFor("forti.rimfeast")]
    internal class FieldV2RimFeast
    {
        private const string Tag = "[MPCompat - RimFeast] ";

        private static Type feastStateType, feastCaseType, spotType, desAreaType,
            feastUtilType, letterReqType, letterPropType, letterPactType, feastSeatsType, drawOrderType;

        private static FieldInfo fDesArea, fDesAdd, fHideMarker, fMinstrelTick, fLastScore, fMusicStarted,
            fAisleLane, fOldChecked,
            fDisp7This, fDisp9Cost, fDisp9Planned, fDisp9This,
            fDisp10_1A, fDisp10_1B, fDisp10_1Locals, fDisp10_0Cost, fDisp10_0Planned, fDisp10_0This,
            fDisp11_1Cost, fDisp11_1House, fDisp11_1Locals, fDisp11_0This, fDisp11_0Planned,
            fReqLetterCaseId, fReqDispThis, fPropLetterCaseId, fPropDispThis,
            fPactLetterPactId, fPactDispK, fPactDispLocals, fPactDispThis;

        private static MethodInfo mGetState, mBusyGetter, mTryPaySilver, mStartGrand, mStartWedding, mStartInvite,
            mStartColonyFeast, mMourned,
            mReqPending, mAcceptReq, mRefuseReq, mSteelReq,
            mPropPending, mAcceptProp, mDeclineProp,
            mPactPending, mSetPactKind;

        public FieldV2RimFeast(ModContentPack mod)
        {
            try
            {
                feastStateType = AccessTools.TypeByName("RimFeast.GameComponent_FeastState");
                feastCaseType  = AccessTools.TypeByName("RimFeast.FeastCase");
                spotType       = AccessTools.TypeByName("RimFeast.Building_FeastSpot");
                desAreaType    = AccessTools.TypeByName("RimFeast.Designator_FeastArea");
                feastUtilType  = AccessTools.TypeByName("RimFeast.FeastUtility");
                letterReqType  = AccessTools.TypeByName("RimFeast.ChoiceLetter_FeastRequest");
                letterPropType = AccessTools.TypeByName("RimFeast.ChoiceLetter_MarriageProposal");
                letterPactType = AccessTools.TypeByName("RimFeast.ChoiceLetter_TradePact");
                feastSeatsType = AccessTools.TypeByName("RimFeast.FeastSeats");
                drawOrderType  = AccessTools.TypeByName("RimFeast.DrawOrder");
                if (feastStateType == null)
                {
                    Log.Warning(Tag + "RimFeast.GameComponent_FeastState not found; skipped.");
                    return;
                }

                var me = typeof(FieldV2RimFeast);

                fDesArea      = desAreaType == null ? null : AccessTools.Field(desAreaType, "area");
                fDesAdd       = desAreaType == null ? null : AccessTools.Field(desAreaType, "add");
                fHideMarker   = spotType == null ? null : AccessTools.Field(spotType, "hideMarker");
                fMinstrelTick = feastCaseType == null ? null : AccessTools.Field(feastCaseType, "minstrelTick");
                fLastScore    = feastCaseType == null ? null : AccessTools.Field(feastCaseType, "lastScore");
                fMusicStarted = feastCaseType == null ? null : AccessTools.Field(feastCaseType, "musicStarted");
                fAisleLane    = AccessTools.Field(feastStateType, "aisleLane");
                fOldChecked   = AccessTools.Field(feastStateType, "oldGuestsChecked");

                mGetState     = AccessTools.DeclaredMethod(feastStateType, "Get", Type.EmptyTypes);
                mBusyGetter   = AccessTools.PropertyGetter(feastStateType, "Busy");
                mTryPaySilver = feastUtilType == null ? null : AccessTools.DeclaredMethod(feastUtilType, "TryPaySilver", new[] { typeof(Map), typeof(int) });
                mStartGrand       = AccessTools.DeclaredMethod(feastStateType, "StartGrandInvite");
                mStartWedding     = AccessTools.DeclaredMethod(feastStateType, "StartGreatWedding");
                mStartInvite      = AccessTools.DeclaredMethod(feastStateType, "StartInvite");
                mStartColonyFeast = AccessTools.DeclaredMethod(feastStateType, "StartColonyFeast", new[] { typeof(Thing), typeof(int), typeof(Pawn) });
                mMourned          = AccessTools.DeclaredMethod(feastStateType, "Mourned", new[] { typeof(Map) });
                mReqPending       = AccessTools.DeclaredMethod(feastStateType, "RequestPending", new[] { typeof(int) });
                mAcceptReq    = AccessTools.DeclaredMethod(feastStateType, "AcceptRequest", new[] { typeof(int) });
                mRefuseReq    = AccessTools.DeclaredMethod(feastStateType, "RefuseRequest", new[] { typeof(int) });
                mSteelReq     = AccessTools.DeclaredMethod(feastStateType, "AnswerInSteel", new[] { typeof(int) });
                mPropPending  = AccessTools.DeclaredMethod(feastStateType, "ProposalPending", new[] { typeof(int) });
                mAcceptProp   = AccessTools.DeclaredMethod(feastStateType, "AcceptProposal", new[] { typeof(int) });
                mDeclineProp  = AccessTools.DeclaredMethod(feastStateType, "DeclineProposal", new[] { typeof(int) });
                mPactPending  = AccessTools.DeclaredMethod(feastStateType, "PactPending", new[] { typeof(int) });
                mSetPactKind  = AccessTools.DeclaredMethod(feastStateType, "SetPactKind", new[] { typeof(int), typeof(TraderKindDef) });

                // 1. Rand isolation
                foreach (var mName in new[] { "FireLanterns", "ThrowPetals", "TavernFor", "StartRedWeddingMusic", "SendLanterns" })
                    Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(feastStateType, mName), "RimFeast " + mName);

                // 2. Designator_FeastArea SyncWorker
                if (desAreaType != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorFeastArea, desAreaType, shouldConstruct: false);

                // 3. Direct SyncMethod registrations + StartColonyFeast ID-resolved wrapper (cremated Wake honored pawns cannot serialize as Pawn)
                foreach (var mName in new[] { "CancelInvite", "OrderSlaughter" })
                {
                    var m = AccessTools.DeclaredMethod(feastStateType, mName);
                    if (m != null) MP.RegisterSyncMethod(m);
                }
                if (mStartColonyFeast != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncStartColonyFeast));
                    Track2SMF.Patch(mStartColonyFeast, me, prefix: nameof(PreStartColonyFeast),
                        prefixPriority: Priority.First, label: "RimFeast GameComponent_FeastState.StartColonyFeast");
                }

                // 4. Building_FeastSpot hideMarker + atomic TryPaySilver + Start*
                MP.RegisterSyncMethod(me, nameof(SyncFeastSpotHideMarker));
                MP.RegisterSyncMethod(me, nameof(SyncPayAndStartGrand));
                MP.RegisterSyncMethod(me, nameof(SyncPayAndStartGreatWedding));
                MP.RegisterSyncMethod(me, nameof(SyncPayAndStartInvite));

                if (spotType != null)
                {
                    var dc7 = AccessTools.Inner(spotType, "<>c__DisplayClass7_0");
                    if (dc7 != null)
                    {
                        fDisp7This = AccessTools.Field(dc7, "<>4__this");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc7, "<GetGizmos>b__2"), me,
                            prefix: nameof(PreHideMarker), prefixPriority: Priority.First, label: "RimFeast Building_FeastSpot.hideMarker");
                    }

                    var dc9 = AccessTools.Inner(spotType, "<>c__DisplayClass9_0");
                    if (dc9 != null)
                    {
                        fDisp9Cost    = AccessTools.Field(dc9, "cost");
                        fDisp9Planned = AccessTools.Field(dc9, "planned");
                        fDisp9This    = AccessTools.Field(dc9, "<>4__this");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc9, "<GrandOption>b__1"), me,
                            prefix: nameof(PreGrandConfirm), prefixPriority: Priority.First, label: "RimFeast GrandOption.b__1");
                    }

                    var dc10_0 = AccessTools.Inner(spotType, "<>c__DisplayClass10_0");
                    var dc10_1 = AccessTools.Inner(spotType, "<>c__DisplayClass10_1");
                    if (dc10_0 != null && dc10_1 != null)
                    {
                        fDisp10_0Cost    = AccessTools.Field(dc10_0, "cost");
                        fDisp10_0Planned = AccessTools.Field(dc10_0, "planned");
                        fDisp10_0This    = AccessTools.Field(dc10_0, "<>4__this");
                        fDisp10_1A       = AccessTools.Field(dc10_1, "a");
                        fDisp10_1B       = AccessTools.Field(dc10_1, "b");
                        fDisp10_1Locals  = AccessTools.Field(dc10_1, "CS$<>8__locals1");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc10_1, "<GreatWeddingOptions>b__1"), me,
                            prefix: nameof(PreGreatWeddingConfirm), prefixPriority: Priority.First, label: "RimFeast GreatWeddingOptions.b__1");
                    }

                    var dc11_0 = AccessTools.Inner(spotType, "<>c__DisplayClass11_0");
                    var dc11_1 = AccessTools.Inner(spotType, "<>c__DisplayClass11_1");
                    if (dc11_0 != null && dc11_1 != null)
                    {
                        fDisp11_0This    = AccessTools.Field(dc11_0, "<>4__this");
                        fDisp11_0Planned = AccessTools.Field(dc11_0, "planned");
                        fDisp11_1Cost    = AccessTools.Field(dc11_1, "cost");
                        fDisp11_1House   = AccessTools.Field(dc11_1, "h");
                        fDisp11_1Locals  = AccessTools.Field(dc11_1, "CS$<>8__locals1");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc11_1, "<OpenInviteMenu>b__0"), me,
                            prefix: nameof(PreInviteOption), prefixPriority: Priority.First, label: "RimFeast OpenInviteMenu.b__0");
                    }
                }

                // 5. Three ChoiceLetters (no letter-dependent early returns!)
                MP.RegisterSyncMethod(me, nameof(SyncFeastRequestChoice));
                MP.RegisterSyncMethod(me, nameof(SyncMarriageProposalChoice));
                MP.RegisterSyncMethod(me, nameof(SyncTradePactChoice));

                if (letterReqType != null)
                {
                    fReqLetterCaseId = AccessTools.Field(letterReqType, "caseId");
                    var dc4 = AccessTools.Inner(letterReqType, "<>c__DisplayClass4_0");
                    if (dc4 != null)
                    {
                        fReqDispThis = AccessTools.Field(dc4, "<>4__this");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc4, "<get_Choices>b__0"), me, prefix: nameof(PreReqAccept), prefixPriority: Priority.First, label: "RimFeast FeastRequest Accept");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc4, "<get_Choices>b__1"), me, prefix: nameof(PreReqRefuse), prefixPriority: Priority.First, label: "RimFeast FeastRequest Refuse");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc4, "<get_Choices>b__2"), me, prefix: nameof(PreReqSteel),  prefixPriority: Priority.First, label: "RimFeast FeastRequest Steel");
                    }
                }
                if (letterPropType != null)
                {
                    fPropLetterCaseId = AccessTools.Field(letterPropType, "caseId");
                    var dc4 = AccessTools.Inner(letterPropType, "<>c__DisplayClass4_0");
                    if (dc4 != null)
                    {
                        fPropDispThis = AccessTools.Field(dc4, "<>4__this");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc4, "<get_Choices>b__0"), me, prefix: nameof(PrePropAccept),  prefixPriority: Priority.First, label: "RimFeast MarriageProposal Accept");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc4, "<get_Choices>b__1"), me, prefix: nameof(PrePropDecline), prefixPriority: Priority.First, label: "RimFeast MarriageProposal Decline");
                    }
                }
                if (letterPactType != null)
                {
                    fPactLetterPactId = AccessTools.Field(letterPactType, "pactId");
                    var dc5_0 = AccessTools.Inner(letterPactType, "<>c__DisplayClass5_0");
                    var dc5_1 = AccessTools.Inner(letterPactType, "<>c__DisplayClass5_1");
                    if (dc5_0 != null && dc5_1 != null)
                    {
                        fPactDispThis   = AccessTools.Field(dc5_0, "<>4__this");
                        fPactDispK      = AccessTools.Field(dc5_1, "k");
                        fPactDispLocals = AccessTools.Field(dc5_1, "CS$<>8__locals1");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(dc5_1, "<get_Choices>b__0"), me, prefix: nameof(PrePactPick), prefixPriority: Priority.First, label: "RimFeast TradePact Pick");
                    }
                }

                // 6. Skip RimFeast_EatAtSeatJob cancellation in FinalizeInit during MP join
                Track2SMF.Patch(AccessTools.DeclaredMethod(feastStateType, "FinalizeInit", Type.EmptyTypes), me,
                    transpiler: nameof(TranspileFinalizeInit), label: "RimFeast FinalizeInit EatAtSeatJob");

                // 7. Scribe missing FeastCase & GameComponent_FeastState runtime fields
                if (feastCaseType != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(feastCaseType, "ExposeData", Type.EmptyTypes), me,
                        postfix: nameof(PostFeastCaseExpose), label: "RimFeast FeastCase.ExposeData");
                Track2SMF.Patch(AccessTools.DeclaredMethod(feastStateType, "ExposeData", Type.EmptyTypes), me,
                    postfix: nameof(PostFeastStateExpose), label: "RimFeast GameComponent_FeastState.ExposeData");

                // 8. Static resets
                Track2SMF.RegisterReset(ResetStatics);

                Log.Message(Tag + "RimFeast Wave 2B compat initialized.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void SyncDesignatorFeastArea(SyncWorker sync, ref Designator obj)
        {
            if (sync.isWriting)
            {
                sync.Write((ThingComp)fDesArea.GetValue(obj));
                sync.Write((bool)fDesAdd.GetValue(obj));
            }
            else
            {
                obj = (Designator)Activator.CreateInstance(desAreaType, sync.Read<ThingComp>(), sync.Read<bool>());
            }
        }

        private static bool PreStartColonyFeast(Thing spot, int occasion, Pawn honored)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            if (spot == null) return false;
            SyncStartColonyFeast(spot, occasion, honored != null ? honored.thingIDNumber : -1);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncStartColonyFeast(Thing spot, int occasion, int honoredThingId)
        {
            var st = mGetState?.Invoke(null, null);
            if (st == null || spot == null || spot.Destroyed || spot.Map == null || mStartColonyFeast == null) return;

            Pawn honored = null;
            if (honoredThingId >= 0)
            {
                if (mMourned?.Invoke(st, new object[] { spot.Map }) is IList mourned)
                {
                    for (int i = 0; i < mourned.Count; i++)
                    {
                        if (mourned[i] is Pawn p && p.thingIDNumber == honoredThingId)
                        {
                            honored = p;
                            break;
                        }
                    }
                }
                if (honored == null)
                {
                    var mapPawns = spot.Map.mapPawns?.AllPawns;
                    if (mapPawns != null)
                    {
                        for (int i = 0; i < mapPawns.Count; i++)
                        {
                            if (mapPawns[i] != null && mapPawns[i].thingIDNumber == honoredThingId)
                            {
                                honored = mapPawns[i];
                                break;
                            }
                        }
                    }
                }
                if (honored == null)
                {
                    var worldPawns = Find.WorldPawns?.AllPawnsAliveOrDead;
                    if (worldPawns != null)
                    {
                        for (int i = 0; i < worldPawns.Count; i++)
                        {
                            if (worldPawns[i] != null && worldPawns[i].thingIDNumber == honoredThingId)
                            {
                                honored = worldPawns[i];
                                break;
                            }
                        }
                    }
                }
                if (honored == null) return;
            }

            mStartColonyFeast.Invoke(st, new object[] { spot, occasion, honored });
        }

        private static bool PreHideMarker(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var spot = fDisp7This?.GetValue(__instance) as Building;
            if (spot == null) return true;
            SyncFeastSpotHideMarker(spot);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncFeastSpotHideMarker(Building spot)
        {
            if (spot == null || spot.Destroyed || fHideMarker == null) return;
            bool next = !(bool)fHideMarker.GetValue(spot);
            fHideMarker.SetValue(spot, next);
            if (spot.Spawned)
                spot.Map.mapDrawer.MapMeshDirty(spot.Position, MapMeshFlagDefOf.Things);
        }

        private static bool PreGrandConfirm(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var spot = fDisp9This?.GetValue(__instance) as Building;
            if (spot == null) return true;
            int cost = (int)fDisp9Cost.GetValue(__instance);
            bool planned = (bool)fDisp9Planned.GetValue(__instance);
            SyncPayAndStartGrand(spot, cost, planned);
            return false;
        }

        private static bool PreGreatWeddingConfirm(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var locals = fDisp10_1Locals?.GetValue(__instance);
            var spot = locals == null ? null : fDisp10_0This?.GetValue(locals) as Building;
            if (spot == null) return true;
            var a = fDisp10_1A?.GetValue(__instance) as Pawn;
            var b = fDisp10_1B?.GetValue(__instance) as Pawn;
            int cost = (int)fDisp10_0Cost.GetValue(locals);
            bool planned = (bool)fDisp10_0Planned.GetValue(locals);
            SyncPayAndStartGreatWedding(spot, a, b, cost, planned);
            return false;
        }

        private static bool PreInviteOption(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var locals = fDisp11_1Locals?.GetValue(__instance);
            var spot = locals == null ? null : fDisp11_0This?.GetValue(locals) as Building;
            var house = fDisp11_1House?.GetValue(__instance) as Faction;
            if (spot == null || house == null) return true;
            int cost = (int)fDisp11_1Cost.GetValue(__instance);
            bool planned = (bool)fDisp11_0Planned.GetValue(locals);
            SyncPayAndStartInvite(spot, house, cost, planned);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncPayAndStartGrand(Building spot, int cost, bool planned)
        {
            var st = mGetState?.Invoke(null, null);
            if (st == null || spot == null || spot.Destroyed || spot.Map == null) return;
            if ((bool)mBusyGetter.Invoke(st, null))
            {
                Messages.Message("RimFeast_InviteDisabledBusy".Translate().CapitalizeFirst(), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            if (!(bool)mTryPaySilver.Invoke(null, new object[] { spot.Map, cost }))
            {
                Messages.Message("RimFeast_NotEnoughSilver".Translate(cost), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            mStartGrand?.Invoke(st, new object[] { spot.Map, spot, planned, false });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncPayAndStartGreatWedding(Building spot, Pawn a, Pawn b, int cost, bool planned)
        {
            var st = mGetState?.Invoke(null, null);
            if (st == null || spot == null || spot.Destroyed || spot.Map == null || a == null || b == null) return;
            if ((bool)mBusyGetter.Invoke(st, null))
            {
                Messages.Message("RimFeast_InviteDisabledBusy".Translate().CapitalizeFirst(), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            if (!(bool)mTryPaySilver.Invoke(null, new object[] { spot.Map, cost }))
            {
                Messages.Message("RimFeast_NotEnoughSilver".Translate(cost), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            mStartWedding?.Invoke(st, new object[] { spot.Map, spot, a, b, planned });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncPayAndStartInvite(Building spot, Faction house, int cost, bool planned)
        {
            var st = mGetState?.Invoke(null, null);
            if (st == null || spot == null || spot.Destroyed || spot.Map == null || house == null) return;
            if ((bool)mBusyGetter.Invoke(st, null))
            {
                Messages.Message("RimFeast_InviteDisabledBusy".Translate().CapitalizeFirst(), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            if (!(bool)mTryPaySilver.Invoke(null, new object[] { spot.Map, cost }))
            {
                Messages.Message("RimFeast_NotEnoughSilver".Translate(cost), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            mStartInvite?.Invoke(st, new object[] { spot.Map, house, spot, planned });
        }

        // ---- ChoiceLetters (NO null-letter early return!) ----
        private static bool PreReqAccept(object __instance) => InterceptReq(__instance, 0);
        private static bool PreReqRefuse(object __instance) => InterceptReq(__instance, 1);
        private static bool PreReqSteel(object __instance)  => InterceptReq(__instance, 2);

        private static bool InterceptReq(object closure, int choice)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var letter = fReqDispThis?.GetValue(closure) as ChoiceLetter;
            if (letter == null) return true;
            int caseId = (int)fReqLetterCaseId.GetValue(letter);
            SyncFeastRequestChoice(letter.ID, caseId, choice);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncFeastRequestChoice(int letterId, int caseId, int choice)
        {
            var st = mGetState?.Invoke(null, null);
            if (st != null && mReqPending != null && (bool)mReqPending.Invoke(st, new object[] { caseId }))
            {
                if (choice == 0) mAcceptReq?.Invoke(st, new object[] { caseId });
                else if (choice == 1) mRefuseReq?.Invoke(st, new object[] { caseId });
                else if (choice == 2) mSteelReq?.Invoke(st, new object[] { caseId });
            }
            var letter = FieldV2SavePruneUtil.FindChoiceLetterById(letterId, letterReqType);
            if (letter != null) Find.LetterStack?.RemoveLetter(letter);
        }

        private static bool PrePropAccept(object __instance)  => InterceptProp(__instance, true);
        private static bool PrePropDecline(object __instance) => InterceptProp(__instance, false);

        private static bool InterceptProp(object closure, bool accept)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var letter = fPropDispThis?.GetValue(closure) as ChoiceLetter;
            if (letter == null) return true;
            int caseId = (int)fPropLetterCaseId.GetValue(letter);
            SyncMarriageProposalChoice(letter.ID, caseId, accept);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncMarriageProposalChoice(int letterId, int caseId, bool accept)
        {
            var st = mGetState?.Invoke(null, null);
            if (st != null && mPropPending != null && (bool)mPropPending.Invoke(st, new object[] { caseId }))
            {
                if (accept) mAcceptProp?.Invoke(st, new object[] { caseId });
                else mDeclineProp?.Invoke(st, new object[] { caseId });
            }
            var letter = FieldV2SavePruneUtil.FindChoiceLetterById(letterId, letterPropType);
            if (letter != null) Find.LetterStack?.RemoveLetter(letter);
        }

        private static bool PrePactPick(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var locals = fPactDispLocals?.GetValue(__instance);
            var letter = locals == null ? null : fPactDispThis?.GetValue(locals) as ChoiceLetter;
            if (letter == null) return true;
            var kind = fPactDispK?.GetValue(__instance) as TraderKindDef;
            int pactId = (int)fPactLetterPactId.GetValue(letter);
            SyncTradePactChoice(letter.ID, pactId, kind);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncTradePactChoice(int letterId, int pactId, TraderKindDef kind)
        {
            var st = mGetState?.Invoke(null, null);
            if (st != null && kind != null && mPactPending != null && (bool)mPactPending.Invoke(st, new object[] { pactId }))
                mSetPactKind?.Invoke(st, new object[] { pactId, kind });
            var letter = FieldV2SavePruneUtil.FindChoiceLetterById(letterId, letterPactType);
            if (letter != null) Find.LetterStack?.RemoveLetter(letter);
        }

        // ---- FinalizeInit transpiler: skip RimFeast_EatAtSeatJob cancellation in MP ----
        private static IEnumerable<CodeInstruction> TranspileFinalizeInit(IEnumerable<CodeInstruction> instr)
        {
            var endJob = AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob),
                new[] { typeof(JobCondition), typeof(bool), typeof(bool) });
            var helper = AccessTools.Method(typeof(FieldV2RimFeast), nameof(EndEatJobUnlessMp));
            int n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(endJob))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    n++;
                }
                yield return ci;
            }
            if (n != 1) Log.Warning($"{Tag}FinalizeInit replaced {n} EndCurrentJob calls (expected 1).");
        }

        private static void EndEatJobUnlessMp(Pawn_JobTracker jobs, JobCondition condition, bool startNewJob, bool canReturnToPool)
        {
            if (MP.IsInMultiplayer) return;
            jobs?.EndCurrentJob(condition, startNewJob, canReturnToPool);
        }

        // ---- ExposeData ----
        private static void PostFeastCaseExpose(object __instance)
        {
            if (__instance == null) return;
            FieldV2NewModsUtil.ExposeIntField(__instance, fMinstrelTick, "mp_minstrelTick", -1);
            FieldV2NewModsUtil.ExposeIntField(__instance, fLastScore,    "mp_lastScore",    -1);
            if (fMusicStarted != null)
            {
                bool ms = (bool)fMusicStarted.GetValue(__instance);
                Scribe_Values.Look(ref ms, "mp_musicStarted", false);
                if (Scribe.mode == LoadSaveMode.LoadingVars) fMusicStarted.SetValue(__instance, ms);
            }
        }

        private static void PostFeastStateExpose(object __instance)
        {
            if (__instance == null) return;
            if (fOldChecked != null)
            {
                bool oc = (bool)fOldChecked.GetValue(__instance);
                Scribe_Values.Look(ref oc, "mp_oldGuestsChecked", false);
                if (Scribe.mode == LoadSaveMode.LoadingVars) fOldChecked.SetValue(__instance, oc);
            }
            if (fAisleLane != null)
            {
                var lane = fAisleLane.GetValue(__instance) as HashSet<IntVec3>;
                Scribe_Collections.Look(ref lane, "mp_aisleLane", LookMode.Value);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                    fAisleLane.SetValue(__instance, lane);
            }
        }

        private static void ResetStatics()
        {
            if (feastStateType != null)
            {
                AccessTools.Field(feastStateType, "anyExposed")?.SetValue(null, false);
                (AccessTools.Field(feastStateType, "truceGuests")?.GetValue(null) as IList)?.Clear();
                var tg = AccessTools.Field(feastStateType, "truceGuests")?.GetValue(null);
                if (tg != null) AccessTools.Method(tg.GetType(), "Clear", Type.EmptyTypes)?.Invoke(tg, null);
                AccessTools.Field(feastStateType, "TruceOn")?.SetValue(null, false);
            }
            if (feastSeatsType != null)
            {
                AccessTools.Field(feastSeatsType, "LastResort")?.SetValue(null, false);
                AccessTools.Field(feastSeatsType, "Hidden")?.SetValue(null, 0);
            }
            if (drawOrderType != null)
                AccessTools.Field(drawOrderType, "locked")?.SetValue(null, false);
        }
    }
}
