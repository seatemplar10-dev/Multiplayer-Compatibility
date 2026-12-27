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
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Shared logging and safe-patching helpers for Track 2 everyday Colony / Storage / Work / Preview / Trade / Pawn
    /// UI-to-Simulation desync fixes. Every patch in this file is strictly no-op in single-player, null-safe at startup,
    /// and uses only MP-serializable parameter types in synced methods.
    /// </summary>
    internal static class AuditTrack2UiColUtil
    {
        public const string Tag = "[MPCompat - Track2UiCol] ";

        public static void Ok(string mod, string detail) => Log.Message(Tag + mod + ": " + detail);
        public static void Warn(string mod, string detail) => Log.Warning(Tag + mod + ": " + detail);
        public static void Fail(string mod, string detail, Exception e) => Log.Error(Tag + mod + ": " + detail + " failed: " + e);

        public static bool Patch(
            MethodBase target,
            Type owner,
            string prefix = null,
            string postfix = null,
            string transpiler = null,
            string finalizer = null,
            int prefixPriority = Priority.Normal,
            string[] prefixBefore = null,
            string label = null)
        {
            if (target == null)
            {
                Warn(label ?? "unknown target", "method not found, skipped");
                return false;
            }
            try
            {
                HarmonyMethod pre = prefix == null ? null : new HarmonyMethod(owner, prefix) { priority = prefixPriority, before = prefixBefore };
                HarmonyMethod post = postfix == null ? null : new HarmonyMethod(owner, postfix);
                HarmonyMethod trans = transpiler == null ? null : new HarmonyMethod(owner, transpiler);
                HarmonyMethod fin = finalizer == null ? null : new HarmonyMethod(owner, finalizer);
                MpCompat.harmony.Patch(target, prefix: pre, postfix: post, transpiler: trans, finalizer: fin);
                return true;
            }
            catch (Exception e)
            {
                Fail(label ?? target.Name, "patch", e);
                return false;
            }
        }

        public static ISyncMethod RegSync(MethodInfo mi, string label, bool cancelIfAnyArgNull = false, bool hostOnly = false)
        {
            if (mi == null)
            {
                Warn(label, "method not found, sync skipped");
                return null;
            }
            try
            {
                ISyncMethod sm = MP.RegisterSyncMethod(mi);
                if (cancelIfAnyArgNull)
                    sm.CancelIfAnyArgNull();
                if (hostOnly)
                    sm.SetHostOnly();
                return sm;
            }
            catch (Exception e)
            {
                Fail(label, "RegisterSyncMethod", e);
                return null;
            }
        }

        public static T FindFieldValueRecursive<T>(object closure, int maxDepth = 3) where T : class
        {
            if (closure == null || maxDepth < 0)
                return null;
            var fields = closure.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                var f = fields[i];
                if (typeof(T).IsAssignableFrom(f.FieldType))
                {
                    if (f.GetValue(closure) is T found)
                        return found;
                }
            }
            if (maxDepth > 0)
            {
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    if (f.FieldType.IsNested && f.Name.Contains("locals"))
                    {
                        var sub = f.GetValue(closure);
                        if (sub != null)
                        {
                            var found = FindFieldValueRecursive<T>(sub, maxDepth - 1);
                            if (found != null)
                                return found;
                        }
                    }
                }
            }
            return null;
        }
    }

    // =========================================================================
    // 1. tk421storm.platformstudytoggle (PlatformStudyToggle.dll)
    // =========================================================================
    [MpCompatFor("tk421storm.platformstudytoggle")]
    internal class AuditPlatformStudyToggle
    {
        public AuditPlatformStudyToggle(ModContentPack mod)
        {
            try
            {
                var m = AccessTools.Method("TKS_PlatformStudyToggle.Utilities:ToggleStudy",
                    new[] { typeof(Building_HoldingPlatform), typeof(bool) });
                if (AuditTrack2UiColUtil.RegSync(m, "PlatformStudyToggle ToggleStudy", cancelIfAnyArgNull: true) != null)
                    AuditTrack2UiColUtil.Ok("PlatformStudyToggle", "synced Utilities.ToggleStudy");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("PlatformStudyToggle", "init", e);
            }
        }
    }

    // =========================================================================
    // 2. memegoddess.stockpileranking (Stockpile_Ranking.dll)
    // =========================================================================
    [MpCompatFor("memegoddess.stockpileranking")]
    internal class AuditStockpileRanking
    {
        private static MethodInfo rankCompGetMethod;
        private static MethodInfo addFilterMethod;
        private static MethodInfo removeFilterMethod;
        private static MethodInfo countExtraFiltersMethod;
        private static MethodInfo getFilterMethod;
        private static FieldInfo curRankField;

        public AuditStockpileRanking(ModContentPack mod)
        {
            try
            {
                var rankCompType = AccessTools.TypeByName("Stockpile_Ranking.RankComp");
                var fillTabType = AccessTools.TypeByName("Stockpile_Ranking.FillTab");
                if (rankCompType == null || fillTabType == null)
                {
                    AuditTrack2UiColUtil.Warn("StockpileRanking", "RankComp or FillTab type not found");
                    return;
                }

                rankCompGetMethod = AccessTools.Method(rankCompType, "Get", Type.EmptyTypes);
                addFilterMethod = AccessTools.Method(rankCompType, "AddFilter", new[] { typeof(StorageSettings), typeof(ThingFilter) });
                removeFilterMethod = AccessTools.Method(rankCompType, "RemoveFilter", new[] { typeof(StorageSettings), typeof(int) });
                countExtraFiltersMethod = AccessTools.Method(rankCompType, "CountExtraFilters", new[] { typeof(StorageSettings) });
                getFilterMethod = AccessTools.Method(rankCompType, "GetFilter", new[] { typeof(StorageSettings), typeof(int) });
                curRankField = AccessTools.Field(fillTabType, "curRank");
                var drawRankingMethod = AccessTools.Method(fillTabType, "DrawRanking", new[] { typeof(ITab_Storage) });

                if (rankCompGetMethod == null || addFilterMethod == null || removeFilterMethod == null
                    || countExtraFiltersMethod == null || getFilterMethod == null || curRankField == null || drawRankingMethod == null)
                {
                    AuditTrack2UiColUtil.Warn("StockpileRanking", "required RankComp/FillTab members missing");
                    return;
                }

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditStockpileRanking), nameof(SyncAddFilter)),
                    "StockpileRanking SyncAddFilter", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditStockpileRanking), nameof(SyncRemoveFilter)),
                    "StockpileRanking SyncRemoveFilter", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(addFilterMethod, typeof(AuditStockpileRanking),
                    prefix: nameof(PreAddFilter), label: "StockpileRanking AddFilter");
                AuditTrack2UiColUtil.Patch(removeFilterMethod, typeof(AuditStockpileRanking),
                    prefix: nameof(PreRemoveFilter), label: "StockpileRanking RemoveFilter");
                AuditTrack2UiColUtil.Patch(getFilterMethod, typeof(AuditStockpileRanking),
                    prefix: nameof(PreGetFilter), label: "StockpileRanking GetFilter");
                AuditTrack2UiColUtil.Patch(drawRankingMethod, typeof(AuditStockpileRanking),
                    postfix: nameof(PostDrawRanking), label: "StockpileRanking DrawRanking");

                AuditTrack2UiColUtil.Ok("StockpileRanking", "synced AddFilter/RemoveFilter + secondary rank ThingFilterContext");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("StockpileRanking", "init", e);
            }
        }

        private static int CountExtraFiltersSafe(StorageSettings settings)
        {
            if (settings == null || rankCompGetMethod == null || countExtraFiltersMethod == null)
                return 0;
            var comp = rankCompGetMethod.Invoke(null, null);
            return comp == null ? 0 : (int)countExtraFiltersMethod.Invoke(comp, new object[] { settings });
        }

        private static bool PreAddFilter(StorageSettings settings, ThingFilter filter)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            // Non-null filter only comes from RankComp.CopyFrom (already inside StorageSettings.CopyFrom sync).
            if (filter != null)
                return true;
            if (settings != null)
                SyncAddFilter(settings);
            return false;
        }

        private static bool PreRemoveFilter(StorageSettings settings, int rank)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (settings != null && rank > 0)
                SyncRemoveFilter(settings, rank);
            return false;
        }

        private static void PreGetFilter(StorageSettings settings, ref int rank)
        {
            if (!MP.IsInMultiplayer || rank <= 0 || settings == null)
                return;
            // While SyncAddFilter is in flight, FillTab.curRank was incremented locally; clamp to avoid IndexOutOfRange.
            int count = CountExtraFiltersSafe(settings);
            if (rank > count)
                rank = count;
        }

        private static void PostDrawRanking(ITab_Storage tab)
        {
            if (!MP.IsInMultiplayer || tab == null || curRankField == null)
                return;
            int rank = (int)curRankField.GetValue(null);
            if (rank <= 0)
                return;

            var parent = tab.SelStoreSettingsParent;
            if (!(parent is IHaulDestination) && !(parent is StorageGroup))
                return;
            var settings = parent.GetStoreSettings();
            if (settings == null)
                return;

            int count = CountExtraFiltersSafe(settings);
            if (rank > count)
                rank = count;
            if (rank > 0)
                MP.SetThingFilterContext(new RankedFilterContext(settings, rank));
        }

        private static void SyncAddFilter(StorageSettings settings)
        {
            var comp = rankCompGetMethod?.Invoke(null, null);
            if (comp == null || settings == null)
                return;
            addFilterMethod.Invoke(comp, new object[] { settings, null });
        }

        private static void SyncRemoveFilter(StorageSettings settings, int rank)
        {
            var comp = rankCompGetMethod?.Invoke(null, null);
            if (comp == null || settings == null)
                return;
            int count = (int)countExtraFiltersMethod.Invoke(comp, new object[] { settings });
            if (rank <= 0 || rank > count)
                return;
            removeFilterMethod.Invoke(comp, new object[] { settings, rank });
        }

        private static ThingFilter GetFilterForContext(StorageSettings settings, int rank)
        {
            if (settings == null)
                return null;
            if (rank <= 0)
                return settings.filter;
            int count = CountExtraFiltersSafe(settings);
            if (rank > count)
                return null;
            return getFilterMethod?.Invoke(null, new object[] { settings, rank }) as ThingFilter;
        }

        private record RankedFilterContext(StorageSettings Settings, int Rank) : ThingFilterContext
        {
            public override ThingFilter Filter => GetFilterForContext(Settings, Rank);
            public override ThingFilter ParentFilter => Settings?.owner?.GetParentStoreSettings()?.filter;
        }
    }

    // =========================================================================
    // 3. igora.stockpilegroups (StockpileGroups.dll)
    // =========================================================================
    [MpCompatFor("igora.stockpilegroups")]
    internal class AuditStockpileGroups
    {
        private static Type compType;
        private static MethodInfo linkZonesMethod;
        private static MethodInfo unlinkZoneMethod;
        private static MethodInfo setGroupLabelMethod;

        public AuditStockpileGroups(ModContentPack mod)
        {
            try
            {
                compType = AccessTools.TypeByName("StockpileGroups.MapComponent_StockpileGroups");
                if (compType == null)
                {
                    AuditTrack2UiColUtil.Warn("StockpileGroups", "MapComponent_StockpileGroups not found");
                    return;
                }

                linkZonesMethod = AccessTools.Method(compType, "LinkZones", new[] { typeof(List<Zone_Stockpile>) });
                unlinkZoneMethod = AccessTools.Method(compType, "UnlinkZone", new[] { typeof(Zone_Stockpile) });
                setGroupLabelMethod = AccessTools.Method(compType, "SetGroupLabel", new[] { typeof(int), typeof(string) });

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditStockpileGroups), nameof(SyncLinkZones)),
                    "StockpileGroups SyncLinkZones", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditStockpileGroups), nameof(SyncUnlinkZone)),
                    "StockpileGroups SyncUnlinkZone", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditStockpileGroups), nameof(SyncSetGroupLabel)),
                    "StockpileGroups SyncSetGroupLabel", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(linkZonesMethod, typeof(AuditStockpileGroups),
                    prefix: nameof(PreLinkZones), label: "StockpileGroups LinkZones");
                AuditTrack2UiColUtil.Patch(unlinkZoneMethod, typeof(AuditStockpileGroups),
                    prefix: nameof(PreUnlinkZone), label: "StockpileGroups UnlinkZone");
                AuditTrack2UiColUtil.Patch(setGroupLabelMethod, typeof(AuditStockpileGroups),
                    prefix: nameof(PreSetGroupLabel), label: "StockpileGroups SetGroupLabel");

                AuditTrack2UiColUtil.Ok("StockpileGroups", "synced LinkZones, UnlinkZone, and SetGroupLabel (Dialog_RenameGroup)");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("StockpileGroups", "init", e);
            }
        }

        private static bool PreLinkZones(MapComponent __instance, List<Zone_Stockpile> zones)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance?.map == null || zones == null || zones.Count < 2)
                return false;
            var list = new List<Zone>(zones.Count);
            for (int i = 0; i < zones.Count; i++)
            {
                if (zones[i] != null)
                    list.Add(zones[i]);
            }
            if (list.Count >= 2)
                SyncLinkZones(__instance.map, list);
            return false;
        }

        private static bool PreUnlinkZone(MapComponent __instance, Zone_Stockpile zone)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance?.map != null && zone != null)
                SyncUnlinkZone(__instance.map, zone);
            return false;
        }

        private static bool PreSetGroupLabel(MapComponent __instance, int groupId, string label)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance?.map != null)
                SyncSetGroupLabel(__instance.map, groupId, label ?? string.Empty);
            return false;
        }

        private static void SyncLinkZones(Map map, List<Zone> zones)
        {
            var comp = map?.GetComponent(compType);
            if (comp == null || zones == null)
                return;
            var stockpiles = new List<Zone_Stockpile>(zones.Count);
            for (int i = 0; i < zones.Count; i++)
            {
                if (zones[i] is Zone_Stockpile zs)
                    stockpiles.Add(zs);
            }
            if (stockpiles.Count >= 2)
                linkZonesMethod?.Invoke(comp, new object[] { stockpiles });
        }

        private static void SyncUnlinkZone(Map map, Zone zone)
        {
            var comp = map?.GetComponent(compType);
            if (comp == null || !(zone is Zone_Stockpile zs))
                return;
            unlinkZoneMethod?.Invoke(comp, new object[] { zs });
        }

        private static void SyncSetGroupLabel(Map map, int groupId, string label)
        {
            var comp = map?.GetComponent(compType);
            if (comp == null)
                return;
            setGroupLabelMethod?.Invoke(comp, new object[] { groupId, label });
        }
    }

    // =========================================================================
    // 4. kikohi.whatsforsale (WDYS.dll)
    // =========================================================================
    [MpCompatFor("kikohi.whatsforsale")]
    internal class AuditWhatsForSale
    {
        private struct SavedTradeSession
        {
            public bool Saved;
            public Pawn Negotiator;
            public ITrader Trader;
            public bool GiftMode;
        }

        private static FieldInfo traderStockField;
        private static FieldInfo tabTradersField;
        private static FieldInfo tabTileDistField;
        private static FieldInfo dialogTraderField;
        private static FieldInfo dialogNegotiatorField;

        public AuditWhatsForSale(ModContentPack mod)
        {
            try
            {
                var tabType = AccessTools.TypeByName("WDYS.MainTabWindow_TradeStock");
                var dialogType = AccessTools.TypeByName("WDYS.Dialog_ShowBuyable");
                traderStockField = AccessTools.Field(typeof(Settlement_TraderTracker), "stock");

                if (tabType == null || dialogType == null || traderStockField == null)
                {
                    AuditTrack2UiColUtil.Warn("WhatsForSale", "WDYS types or Settlement_TraderTracker.stock not found");
                    return;
                }

                tabTradersField = AccessTools.Field(tabType, "traders");
                tabTileDistField = AccessTools.Field(tabType, "traderTileDistance");
                dialogTraderField = AccessTools.Field(dialogType, "trader");
                dialogNegotiatorField = AccessTools.Field(dialogType, "negotiator");

                AuditTrack2UiColUtil.Patch(AccessTools.Method(tabType, "FindValidSettlements"),
                    typeof(AuditWhatsForSale), postfix: nameof(PostFindValidSettlements),
                    label: "WhatsForSale FindValidSettlements");

                AuditTrack2UiColUtil.Patch(AccessTools.Method(tabType, "CacheTradeables", new[] { typeof(ITrader) }),
                    typeof(AuditWhatsForSale), prefix: nameof(PreTabCacheTradeables), finalizer: nameof(FinRestoreTradeSession),
                    label: "WhatsForSale MainTab CacheTradeables");

                var dialogCtor = AccessTools.Constructor(dialogType, new[] { typeof(ITrader), typeof(Pawn), typeof(Settlement) });
                AuditTrack2UiColUtil.Patch(dialogCtor, typeof(AuditWhatsForSale),
                    prefix: nameof(PreSaveTradeSession), finalizer: nameof(FinRestoreTradeSession),
                    label: "WhatsForSale Dialog_ShowBuyable ctor");

                AuditTrack2UiColUtil.Patch(AccessTools.Method(dialogType, "CacheTradeables"),
                    typeof(AuditWhatsForSale), prefix: nameof(PreDialogCacheTradeables),
                    label: "WhatsForSale Dialog CacheTradeables");

                AuditTrack2UiColUtil.Patch(AccessTools.Method(dialogType, "DoWindowContents", new[] { typeof(Rect) }),
                    typeof(AuditWhatsForSale), prefix: nameof(PreDialogDoWindowContents), finalizer: nameof(FinRestoreTradeSession),
                    label: "WhatsForSale Dialog DoWindowContents");

                AuditTrack2UiColUtil.Ok("WhatsForSale", "guarded lazy settlement stock generation and TradeSession statics in MP");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("WhatsForSale", "init", e);
            }
        }

        private static bool HasGeneratedStock(ITrader trader)
        {
            if (trader is Settlement s)
                return s.trader != null && traderStockField.GetValue(s.trader) != null;
            return trader != null;
        }

        private static SavedTradeSession CaptureTradeSession()
        {
            return new SavedTradeSession
            {
                Saved = true,
                Negotiator = TradeSession.playerNegotiator,
                Trader = TradeSession.trader,
                GiftMode = TradeSession.giftMode
            };
        }

        private static void RestoreTradeSession(SavedTradeSession state)
        {
            if (!state.Saved)
                return;
            TradeSession.playerNegotiator = state.Negotiator;
            TradeSession.trader = state.Trader;
            TradeSession.giftMode = state.GiftMode;
        }

        private static void PostFindValidSettlements(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            if (tabTradersField?.GetValue(__instance) is List<Settlement> traders)
            {
                var dists = tabTileDistField?.GetValue(__instance) as Dictionary<ITrader, int>;
                for (int i = traders.Count - 1; i >= 0; i--)
                {
                    var s = traders[i];
                    if (s != null && !HasGeneratedStock(s))
                    {
                        traders.RemoveAt(i);
                        dists?.Remove(s);
                    }
                }
            }
        }

        private static bool PreTabCacheTradeables(ITrader trader, out SavedTradeSession __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer)
                return true;
            __state = CaptureTradeSession();
            return HasGeneratedStock(trader);
        }

        private static void PreSaveTradeSession(out SavedTradeSession __state)
        {
            __state = MP.IsInMultiplayer ? CaptureTradeSession() : default;
        }

        private static bool PreDialogCacheTradeables(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;
            var trader = dialogTraderField?.GetValue(__instance) as ITrader;
            if (!HasGeneratedStock(trader))
            {
                Messages.Message("Settlement stock has not been generated yet (skipped in Multiplayer to prevent desync).",
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }
            return true;
        }

        private static void PreDialogDoWindowContents(object __instance, out SavedTradeSession __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            __state = CaptureTradeSession();
            TradeSession.playerNegotiator = dialogNegotiatorField?.GetValue(__instance) as Pawn;
            TradeSession.trader = dialogTraderField?.GetValue(__instance) as ITrader;
            TradeSession.giftMode = false;
        }

        private static Exception FinRestoreTradeSession(Exception __exception, SavedTradeSession __state)
        {
            if (__state.Saved)
                RestoreTradeSession(__state);
            return __exception;
        }
    }

    // =========================================================================
    // 5. karda.xenopawnpreview (XenoPawnPreview.dll)
    // =========================================================================
    [MpCompatFor("karda.xenopawnpreview")]
    internal class AuditXenoPawnPreview
    {
        public AuditXenoPawnPreview(ModContentPack mod)
        {
            try
            {
                var coreType = AccessTools.TypeByName("Karda.XenoPawnPreview.HarmonyPatches_Core");
                if (coreType == null)
                {
                    AuditTrack2UiColUtil.Warn("XenoPawnPreview", "HarmonyPatches_Core not found");
                    return;
                }

                AuditTrack2UiColUtil.Patch(AccessTools.Method(coreType, "Window_PostOpen", new[] { typeof(Window) }),
                    typeof(AuditXenoPawnPreview), prefix: nameof(SkipDuringMpPlay), label: "XenoPawnPreview Window_PostOpen");
                AuditTrack2UiColUtil.Patch(AccessTools.Method(coreType, "Window_PostClose", new[] { typeof(Window) }),
                    typeof(AuditXenoPawnPreview), prefix: nameof(SkipDuringMpPlay), label: "XenoPawnPreview Window_PostClose");
                AuditTrack2UiColUtil.Patch(AccessTools.Method(coreType, "GeneCreationDialogBase_OnGenesChanged"),
                    typeof(AuditXenoPawnPreview), prefix: nameof(SkipDuringMpPlay), label: "XenoPawnPreview OnGenesChanged");

                AuditTrack2UiColUtil.Ok("XenoPawnPreview", "disabled live preview pawn generation during MP ProgramState.Playing");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("XenoPawnPreview", "init", e);
            }
        }

        private static bool SkipDuringMpPlay() => !(MP.IsInMultiplayer && Current.ProgramState == ProgramState.Playing);
    }

    // =========================================================================
    // 6. lordfelix.hathaircontrol (HatHairControl.dll)
    // =========================================================================
    [MpCompatFor("lordfelix.hathaircontrol")]
    internal class AuditHatHairControl
    {
        public AuditHatHairControl(ModContentPack mod)
        {
            try
            {
                var winType = AccessTools.TypeByName("HatHairControl.HatSettingsWindow");
                var m = winType == null ? null : AccessTools.Method(winType, "ApplyPreviewApparel");
                if (AuditTrack2UiColUtil.Patch(m, typeof(AuditHatHairControl),
                    prefix: nameof(SkipDuringMpPlay), label: "HatHairControl ApplyPreviewApparel"))
                {
                    AuditTrack2UiColUtil.Ok("HatHairControl", "disabled live ApplyPreviewApparel ThingMaker/wornApparel mutation during MP Playing");
                }
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("HatHairControl", "init", e);
            }
        }

        private static bool SkipDuringMpPlay() => !(MP.IsInMultiplayer && Current.ProgramState == ProgramState.Playing);
    }

    // =========================================================================
    // 7. sk.photomode (Photo Mode.dll)
    // =========================================================================
    [MpCompatFor("sk.photomode")]
    internal class AuditPhotoMode
    {
        public AuditPhotoMode(ModContentPack mod)
        {
            try
            {
                var svcType = AccessTools.TypeByName("Photo_Mode.PhotoBlueprintRenderService");
                var m = svcType == null ? null : AccessTools.Method(svcType, "ResolveThingDefProxyGraphic",
                    new[] { typeof(Blueprint), typeof(ThingDef) });
                if (AuditTrack2UiColUtil.Patch(m, typeof(AuditPhotoMode),
                    prefix: nameof(PreResolveProxyGraphic), label: "PhotoMode ResolveThingDefProxyGraphic"))
                {
                    AuditTrack2UiColUtil.Ok("PhotoMode", "disabled ThingMaker proxy graphic resolution in MP");
                }
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("PhotoMode", "init", e);
            }
        }

        private static bool PreResolveProxyGraphic(ref Graphic __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = null;
            return false;
        }
    }

    // =========================================================================
    // 8. asunib.warcasketworkshop (CasketCustomization.dll)
    // =========================================================================
    [MpCompatFor("asunib.warcasketworkshop")]
    internal class AuditWarcasketWorkshop
    {
        public AuditWarcasketWorkshop(ModContentPack mod)
        {
            try
            {
                var patchWinType = AccessTools.TypeByName("CasketCustomization.Patch_FittingWindow");
                var previewType = AccessTools.TypeByName("CasketCustomization.CasketPreview");
                var suitType = AccessTools.TypeByName("CasketCustomization.CasketSuit");

                int patched = 0;
                if (patchWinType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(patchWinType, "Prefix", new[] { typeof(Window) }),
                        typeof(AuditWarcasketWorkshop), prefix: nameof(PreSkipFittingWindowSwap),
                        label: "WarcasketWorkshop Patch_FittingWindow.Prefix"))
                        patched++;
                }

                if (previewType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.PropertyGetter(previewType, "Model"),
                        typeof(AuditWarcasketWorkshop), prefix: nameof(PreSkipPreviewModel),
                        label: "WarcasketWorkshop CasketPreview.get_Model"))
                        patched++;
                }

                if (suitType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(suitType, "Make"),
                        typeof(AuditWarcasketWorkshop), prefix: nameof(PreSkipSuitMake),
                        label: "WarcasketWorkshop CasketSuit.Make"))
                        patched++;
                }

                AuditTrack2UiColUtil.Ok("WarcasketWorkshop", $"bypassed unsynced dialog swap (delegating to VFE-Pirates sync) & guarded preview PawnGenerator/MakeThing ({patched} patches)");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("WarcasketWorkshop", "init", e);
            }
        }

        private static bool PreSkipFittingWindowSwap(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            // Let vanilla WindowStack.Add open VFEPirates' Dialog_WarcasketCustomization (synced by VanillaFactionsPirates.cs).
            __result = true;
            return false;
        }

        private static bool PreSkipPreviewModel(ref Pawn __result)
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return true;
            __result = null;
            return false;
        }

        private static bool PreSkipSuitMake(ref List<Apparel> __result)
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return true;
            __result = new List<Apparel>();
            return false;
        }
    }

    // =========================================================================
    // 9. ferny.characterdevelopment (WantsAndQuirks.dll)
    // =========================================================================
    [MpCompatFor("ferny.characterdevelopment")]
    internal class AuditWantsAndQuirks
    {
        private static readonly ConditionalWeakTable<object, Pawn> DataToPawn = new ConditionalWeakTable<object, Pawn>();

        private static Type stateType;
        private static Type utilType;
        private static Type modType;
        private static Type settingsType;
        private static Type rewardNodeType;
        private static Type pawnWantsDataType;
        private static Type quirkType;
        private static Type mainTabType;
        private static Type dialogBestowType;

        private static FieldInfo stateRewardPointsField;
        private static FieldInfo stateRewardNodesField;
        private static FieldInfo modSettingsField;
        private static FieldInfo settingsPawnSpecificField;
        private static FieldInfo settingsRerollBubblesField;

        private static FieldInfo nodeDefField;
        private static FieldInfo nodeItemField;
        private static FieldInfo nodePawnTargetField;
        private static PropertyInfo nodeLabelCapProp;

        private static FieldInfo dataActiveWantsField;
        private static FieldInfo dataQuirksField;
        private static FieldInfo dataRewardPointsField;

        private static FieldInfo quirkDefField;
        private static PropertyInfo rewardDefWorkerProp;
        private static MethodInfo rewardWorkerOnRemovedMethod;

        private static MethodInfo getWantsDataMethod;
        private static MethodInfo addQuirkMethod;
        private static MethodInfo rerollWantMethod;
        private static MethodInfo genGlobalBubblesMethod;
        private static MethodInfo genSingleBubbleMethod;
        private static MethodInfo addCharPointsMethod;
        private static MethodInfo initPhysicsMethod;
        private static MethodInfo validateNodesMethod;
        private static MethodInfo removeNullPawnWantsMethod;

        private static FieldInfo dialogNodeField;
        private static FieldInfo dialogRecipientsField;
        private static FieldInfo dialogScrollPosField;

        public AuditWantsAndQuirks(ModContentPack mod)
        {
            try
            {
                stateType = AccessTools.TypeByName("WantsAndQuirks.State");
                utilType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksUtility");
                modType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksMod");
                settingsType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksSettings");
                rewardNodeType = AccessTools.TypeByName("WantsAndQuirks.RewardNode");
                pawnWantsDataType = AccessTools.TypeByName("WantsAndQuirks.PawnWantsData");
                quirkType = AccessTools.TypeByName("WantsAndQuirks.Quirk");
                mainTabType = AccessTools.TypeByName("WantsAndQuirks.MainTabWindow_Characters");
                dialogBestowType = AccessTools.TypeByName("WantsAndQuirks.Dialog_BestowReward");
                var itabType = AccessTools.TypeByName("WantsAndQuirks.ITab_Pawn_WantsAndQuirks");
                var rewardDefType = AccessTools.TypeByName("WantsAndQuirks.RewardDef");
                var rewardWorkerType = AccessTools.TypeByName("WantsAndQuirks.RewardWorker");

                if (stateType == null || utilType == null || rewardNodeType == null || pawnWantsDataType == null)
                {
                    AuditTrack2UiColUtil.Warn("WantsAndQuirks", "core types not found");
                    return;
                }

                stateRewardPointsField = AccessTools.Field(stateType, "rewardPoints");
                stateRewardNodesField = AccessTools.Field(stateType, "rewardNodes");
                modSettingsField = modType == null ? null : AccessTools.Field(modType, "settings");
                settingsPawnSpecificField = settingsType == null ? null : AccessTools.Field(settingsType, "pawnSpecificRewardPoints");
                settingsRerollBubblesField = settingsType == null ? null : AccessTools.Field(settingsType, "rerollBubblesOnSelection");

                nodeDefField = AccessTools.Field(rewardNodeType, "def");
                nodeItemField = AccessTools.Field(rewardNodeType, "item");
                nodePawnTargetField = AccessTools.Field(rewardNodeType, "pawnTarget");
                nodeLabelCapProp = AccessTools.Property(rewardNodeType, "LabelCap");

                dataActiveWantsField = AccessTools.Field(pawnWantsDataType, "activeWants");
                dataQuirksField = AccessTools.Field(pawnWantsDataType, "quirks");
                dataRewardPointsField = AccessTools.Field(pawnWantsDataType, "rewardPoints");

                quirkDefField = quirkType == null ? null : AccessTools.Field(quirkType, "def");
                rewardDefWorkerProp = rewardDefType == null ? null : AccessTools.Property(rewardDefType, "Worker");
                rewardWorkerOnRemovedMethod = rewardWorkerType == null ? null : AccessTools.Method(rewardWorkerType, "OnRemoved");

                getWantsDataMethod = AccessTools.Method(utilType, "GetWantsData", new[] { typeof(Pawn) });
                addQuirkMethod = AccessTools.Method(utilType, "AddQuirk");
                rerollWantMethod = AccessTools.Method(utilType, "RerollWant");
                genGlobalBubblesMethod = AccessTools.Method(utilType, "GenerateGlobalRewardBubbles", Type.EmptyTypes);
                genSingleBubbleMethod = AccessTools.Method(utilType, "GenerateSingleRewardBubble");
                addCharPointsMethod = AccessTools.DeclaredMethod(utilType, "AddCharacterPoints", new[] { typeof(Pawn), typeof(int) });
                initPhysicsMethod = mainTabType == null ? null : AccessTools.Method(mainTabType, "InitPhysics");
                validateNodesMethod = mainTabType == null ? null : AccessTools.Method(mainTabType, "ValidateRewardNodes");
                removeNullPawnWantsMethod = mainTabType == null ? null : AccessTools.Method(mainTabType, "RemoveWantsWithNullPawns");

                dialogNodeField = dialogBestowType == null ? null : AccessTools.Field(dialogBestowType, "node");
                dialogRecipientsField = dialogBestowType == null ? null : AccessTools.Field(dialogBestowType, "recipients");
                dialogScrollPosField = dialogBestowType == null ? null : AccessTools.Field(dialogBestowType, "scrollPos");

                // Register synced methods (all MP-serializable primitives / Pawn / Def / ThingDef)
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncBestowReward)),
                    "WantsAndQuirks SyncBestowReward");
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncRerollWant)),
                    "WantsAndQuirks SyncRerollWant", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncReorderWant)),
                    "WantsAndQuirks SyncReorderWant", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncRemoveWant)),
                    "WantsAndQuirks SyncRemoveWant", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncRemoveQuirk)),
                    "WantsAndQuirks SyncRemoveQuirk", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncGenerateGlobalBubbles)),
                    "WantsAndQuirks SyncGenerateGlobalBubbles");
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncValidateRewardNodes)),
                    "WantsAndQuirks SyncValidateRewardNodes");
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncRemoveNullPawnWants)),
                    "WantsAndQuirks SyncRemoveNullPawnWants");

                // 1) Fix Find.CurrentMap in GenerateNodeForRarity
                var genNodeMethod = AccessTools.Method(utilType, "GenerateNodeForRarity");
                AuditTrack2UiColUtil.Patch(genNodeMethod, typeof(AuditWantsAndQuirks),
                    transpiler: nameof(TranspileGenerateNodeForRarity), label: "WantsAndQuirks GenerateNodeForRarity");

                // 2) Dialog_BestowReward confirm
                if (dialogBestowType != null)
                {
                    AuditTrack2UiColUtil.Patch(AccessTools.Method(dialogBestowType, "DoWindowContents", new[] { typeof(Rect) }),
                        typeof(AuditWantsAndQuirks), prefix: nameof(PreBestowDoWindowContents),
                        label: "WantsAndQuirks Dialog_BestowReward");
                }

                // 3) MainTabWindow_Characters PreOpen bubble init/validation
                AuditTrack2UiColUtil.Patch(genGlobalBubblesMethod, typeof(AuditWantsAndQuirks),
                    prefix: nameof(PreGenerateGlobalBubbles), label: "WantsAndQuirks GenerateGlobalRewardBubbles");
                AuditTrack2UiColUtil.Patch(validateNodesMethod, typeof(AuditWantsAndQuirks),
                    prefix: nameof(PreValidateRewardNodes), label: "WantsAndQuirks ValidateRewardNodes");
                AuditTrack2UiColUtil.Patch(removeNullPawnWantsMethod, typeof(AuditWantsAndQuirks),
                    prefix: nameof(PreRemoveNullPawnWants), label: "WantsAndQuirks RemoveWantsWithNullPawns");

                // 4) RerollWant
                AuditTrack2UiColUtil.Patch(rerollWantMethod, typeof(AuditWantsAndQuirks),
                    prefix: nameof(PreRerollWant), label: "WantsAndQuirks RerollWant");

                // 5) ITab_Pawn_WantsAndQuirks: Want reorder + Want remove + Quirk remove
                if (itabType != null)
                {
                    var drawWants = AccessTools.Method(itabType, "DrawWants");
                    AuditTrack2UiColUtil.Patch(drawWants, typeof(AuditWantsAndQuirks),
                        prefix: nameof(PreDrawWants), postfix: nameof(PostDrawWants),
                        label: "WantsAndQuirks DrawWants");

                    foreach (var nested in itabType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        foreach (var m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            var ps = m.GetParameters();
                            if (m.Name.Contains("DrawWants") && ps.Length == 2 && ps[0].ParameterType == typeof(int) && ps[1].ParameterType == typeof(int))
                            {
                                AuditTrack2UiColUtil.Patch(m, typeof(AuditWantsAndQuirks),
                                    prefix: nameof(PreWantReorderLambda), label: "WantsAndQuirks WantReorderLambda");
                            }
                            else if (m.Name.Contains("DrawQuirks") && ps.Length == 0 && m.ReturnType == typeof(void))
                            {
                                AuditTrack2UiColUtil.Patch(m, typeof(AuditWantsAndQuirks),
                                    prefix: nameof(PreQuirkRemoveLambda), label: "WantsAndQuirks QuirkRemoveLambda");
                            }
                        }
                    }
                }

                // 6) Wave 2B: Isolate PhysicsTick UI Rand + sync DevMode AddCharacterPoints
                if (mainTabType != null)
                {
                    var physicsTick = AccessTools.DeclaredMethod(mainTabType, "PhysicsTick", new[] { typeof(float), typeof(bool) });
                    Track2SMF.PatchPushPopRandMp(physicsTick, "WantsAndQuirks MainTabWindow_Characters.PhysicsTick");
                }
                if (addCharPointsMethod != null)
                {
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(SyncAddCharacterPoints)),
                        "WantsAndQuirks SyncAddCharacterPoints", cancelIfAnyArgNull: false);
                    AuditTrack2UiColUtil.Patch(addCharPointsMethod, typeof(AuditWantsAndQuirks),
                        prefix: nameof(PreAddCharacterPoints), prefixPriority: Priority.First, label: "WantsAndQuirks AddCharacterPoints");
                }

                AuditTrack2UiColUtil.Ok("WantsAndQuirks", "synced Dialog_BestowReward, Want reorder/reroll/remove, Quirk remove, PreOpen bubble init, PhysicsTick Rand, DevMode AddCharacterPoints, and deterministic map fallback");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("WantsAndQuirks", "init", e);
            }
        }

        private static bool PreAddCharacterPoints(Pawn pawn, int amount)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            SyncAddCharacterPoints(pawn, amount);
            return false;
        }

        private static void SyncAddCharacterPoints(Pawn pawn, int amount)
        {
            addCharPointsMethod?.Invoke(null, new object[] { pawn, amount });
        }

        private static Map GetDeterministicFallbackMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;
            var maps = Find.Maps;
            if (maps == null || maps.Count == 0)
                return null;
            for (int i = 0; i < maps.Count; i++)
            {
                if (maps[i] != null && maps[i].IsPlayerHome)
                    return maps[i];
            }
            return maps[0];
        }

        private static IEnumerable<CodeInstruction> TranspileGenerateNodeForRarity(IEnumerable<CodeInstruction> instructions)
        {
            var curMapGetter = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var replacement = AccessTools.Method(typeof(AuditWantsAndQuirks), nameof(GetDeterministicFallbackMap));
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo mi && mi == curMapGetter)
                    yield return new CodeInstruction(OpCodes.Call, replacement) { labels = ci.labels, blocks = ci.blocks };
                else
                    yield return ci;
            }
        }

        private static void RefreshCharactersTabPhysics()
        {
            if (mainTabType == null || initPhysicsMethod == null || Find.WindowStack == null)
                return;
            var windows = Find.WindowStack.Windows;
            for (int i = 0; i < windows.Count; i++)
            {
                if (mainTabType.IsInstanceOfType(windows[i]))
                    initPhysicsMethod.Invoke(windows[i], null);
            }
        }

        private static bool PreGenerateGlobalBubbles()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            SyncGenerateGlobalBubbles();
            return false;
        }

        private static void SyncGenerateGlobalBubbles()
        {
            genGlobalBubblesMethod?.Invoke(null, null);
            RefreshCharactersTabPhysics();
        }

        private static bool PreValidateRewardNodes(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (stateRewardNodesField?.GetValue(null) is IList nodes)
            {
                var reqPawnField = AccessTools.Field(nodeDefField?.FieldType, "requiresPawn");
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    var def = n == null ? null : nodeDefField.GetValue(n);
                    bool reqPawn = def != null && reqPawnField != null && (bool)reqPawnField.GetValue(def);
                    if (reqPawn && nodePawnTargetField.GetValue(n) == null)
                    {
                        SyncValidateRewardNodes();
                        break;
                    }
                }
            }
            return false;
        }

        private static void SyncValidateRewardNodes()
        {
            if (stateRewardNodesField?.GetValue(null) is not IList nodes || genSingleBubbleMethod == null)
                return;
            var reqPawnField = AccessTools.Field(nodeDefField?.FieldType, "requiresPawn");
            var toRemove = new List<object>();
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                var def = n == null ? null : nodeDefField.GetValue(n);
                bool reqPawn = def != null && reqPawnField != null && (bool)reqPawnField.GetValue(def);
                if (reqPawn && nodePawnTargetField.GetValue(n) == null)
                    toRemove.Add(n);
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                nodes.Remove(toRemove[i]);
                var replacement = genSingleBubbleMethod.Invoke(null, new object[] { nodes });
                if (replacement != null)
                    nodes.Add(replacement);
            }
            RefreshCharactersTabPhysics();
        }

        private static bool PreRemoveNullPawnWants()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            // Only send sync if there is actually a stale null-pawn want.
            var wantWithPawnType = AccessTools.TypeByName("WantsAndQuirks.ActiveWantWithPawnTarget");
            var targetPawnField = wantWithPawnType == null ? null : AccessTools.Field(wantWithPawnType, "targetPawn");
            if (wantWithPawnType != null && targetPawnField != null && Find.Maps != null)
            {
                foreach (var map in Find.Maps)
                {
                    var pawns = map?.mapPawns?.SpawnedPawnsInFaction(Faction.OfPlayer);
                    if (pawns == null) continue;
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        var data = getWantsDataMethod?.Invoke(null, new object[] { pawns[i] });
                        if (data != null && dataActiveWantsField?.GetValue(data) is IList wants)
                        {
                            for (int w = 0; w < wants.Count; w++)
                            {
                                if (wantWithPawnType.IsInstanceOfType(wants[w]) && targetPawnField.GetValue(wants[w]) == null)
                                {
                                    SyncRemoveNullPawnWants();
                                    return false;
                                }
                            }
                        }
                    }
                }
            }
            return false;
        }

        private static void SyncRemoveNullPawnWants()
        {
            var wantWithPawnType = AccessTools.TypeByName("WantsAndQuirks.ActiveWantWithPawnTarget");
            var targetPawnField = wantWithPawnType == null ? null : AccessTools.Field(wantWithPawnType, "targetPawn");
            if (wantWithPawnType == null || targetPawnField == null || Find.Maps == null)
                return;
            foreach (var map in Find.Maps)
            {
                var pawns = map?.mapPawns?.SpawnedPawnsInFaction(Faction.OfPlayer);
                if (pawns == null) continue;
                for (int i = 0; i < pawns.Count; i++)
                {
                    var data = getWantsDataMethod?.Invoke(null, new object[] { pawns[i] });
                    if (data != null && dataActiveWantsField?.GetValue(data) is IList wants)
                    {
                        for (int w = wants.Count - 1; w >= 0; w--)
                        {
                            if (wantWithPawnType.IsInstanceOfType(wants[w]) && targetPawnField.GetValue(wants[w]) == null)
                                wants.RemoveAt(w);
                        }
                    }
                }
            }
        }

        private static bool PreBestowDoWindowContents(Window __instance, Rect inRect)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var node = dialogNodeField?.GetValue(__instance);
            var recipients = dialogRecipientsField?.GetValue(__instance) as List<Pawn>;
            if (node == null || recipients == null)
                return true;

            Vector2 scrollPos = (Vector2)dialogScrollPosField.GetValue(__instance);

            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 35f), "WQ_BestowReward".Translate());
            Text.Font = GameFont.Small;

            string labelCap = nodeLabelCapProp?.GetValue(node) as string ?? "";
            TaggedString desc = "WQ_BestowRewardDesc".Translate(ColoredText.Colorize(labelCap, ColorLibrary.SkyBlue));
            float descH = Text.CalcHeight(desc, inRect.width);
            Widgets.Label(new Rect(0f, 35f, inRect.width, descH), desc);

            float topY = 35f + descH + 10f;
            Rect outRect = new Rect(0f, topY, inRect.width, inRect.height - topY - 50f);
            float rowH = 50f;
            Rect viewRect = new Rect(0f, 0f, outRect.width - 16f, recipients.Count * rowH);
            Widgets.BeginScrollView(outRect, ref scrollPos, viewRect, true);

            float y = 0f;
            for (int i = 0; i < recipients.Count; i++)
            {
                Pawn recipient = recipients[i];
                if (recipient == null) continue;
                Rect rowRect = new Rect(0f, y, viewRect.width, rowH - 4f);
                if (Widgets.ButtonInvisible(rowRect, true))
                {
                    var def = nodeDefField.GetValue(node) as Def;
                    var item = nodeItemField.GetValue(node) as ThingDef;
                    var targetPawn = nodePawnTargetField.GetValue(node) as Pawn;
                    if (def != null)
                    {
                        var settings = modSettingsField?.GetValue(null);
                        bool pawnSpecific = settings != null && settingsPawnSpecificField != null && (bool)settingsPawnSpecificField.GetValue(settings);
                        bool rerollAll = settings != null && settingsRerollBubblesField != null && (bool)settingsRerollBubblesField.GetValue(settings);
                        SyncBestowReward(recipient, def, item, targetPawn, pawnSpecific, rerollAll);
                    }
                    SoundDefOf.Quest_Succeded.PlayOneShotOnCamera();
                    __instance.Close(true);
                    break;
                }
                Widgets.DrawOptionBackground(rowRect, false);
                Rect portraitRect = new Rect(rowRect.x + 4f, rowRect.y + 3f, 40f, 40f);
                RenderTexture portrait = PortraitsCache.Get(recipient, new Vector2(40f, 40f), Rot4.South);
                GUI.DrawTexture(portraitRect, portrait);
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(portraitRect.xMax + 10f, rowRect.y, rowRect.width - portraitRect.width - 20f, rowRect.height), recipient.LabelShortCap);
                Text.Anchor = TextAnchor.UpperLeft;
                y += rowH;
            }

            Widgets.EndScrollView();
            dialogScrollPosField.SetValue(__instance, scrollPos);

            if (Widgets.ButtonText(new Rect(inRect.width - 100f, inRect.height - 40f, 100f, 35f), "CloseButton".Translate()))
                __instance.Close(true);

            return false;
        }

        // B32: Pass pawnSpecific and rerollAll directly as sync arguments instead of reading local settings inside the synced body.
        private static void SyncBestowReward(Pawn recipient, Def rewardDef, ThingDef item, Pawn targetPawn, bool pawnSpecific, bool rerollAll)
        {
            if (recipient == null || rewardDef == null || stateRewardNodesField == null || addQuirkMethod == null)
                return;
            if (stateRewardNodesField.GetValue(null) is not IList nodes)
                return;

            object matchedNode = null;
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n != null
                    && ReferenceEquals(nodeDefField.GetValue(n), rewardDef)
                    && ReferenceEquals(nodeItemField.GetValue(n), item)
                    && ReferenceEquals(nodePawnTargetField.GetValue(n), targetPawn))
                {
                    matchedNode = n;
                    break;
                }
            }
            if (matchedNode == null)
                return;

            if (pawnSpecific)
            {
                var data = getWantsDataMethod?.Invoke(null, new object[] { recipient });
                if (data == null) return;
                int pts = (int)dataRewardPointsField.GetValue(data);
                if (pts <= 0) return;
                dataRewardPointsField.SetValue(data, pts - 1);
            }
            else
            {
                int pts = (int)stateRewardPointsField.GetValue(null);
                if (pts <= 0) return;
                stateRewardPointsField.SetValue(null, Mathf.Max(pts - 1, 0));
            }

            addQuirkMethod.Invoke(null, new object[] { recipient, rewardDef, item, targetPawn });

            if (rerollAll)
            {
                genGlobalBubblesMethod?.Invoke(null, null);
            }
            else
            {
                nodes.Remove(matchedNode);
                var replacement = genSingleBubbleMethod?.Invoke(null, new object[] { nodes });
                if (replacement != null)
                    nodes.Add(replacement);
            }

            RefreshCharactersTabPhysics();
        }

        private static bool PreRerollWant(Pawn pawn, object data, object want)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (pawn != null && data != null && want != null && dataActiveWantsField?.GetValue(data) is IList wants)
            {
                int idx = wants.IndexOf(want);
                if (idx >= 0)
                    SyncRerollWant(pawn, idx);
            }
            return false;
        }

        private static void SyncRerollWant(Pawn pawn, int wantIndex)
        {
            var data = getWantsDataMethod?.Invoke(null, new object[] { pawn });
            if (data == null || dataActiveWantsField?.GetValue(data) is not IList wants)
                return;
            if (wantIndex < 0 || wantIndex >= wants.Count)
                return;
            rerollWantMethod?.Invoke(null, new object[] { pawn, data, wants[wantIndex] });
        }

        private static void PreDrawWants(Pawn pawn, object data, out List<object> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || pawn == null || data == null)
                return;
            DataToPawn.Remove(data);
            DataToPawn.Add(data, pawn);

            if (dataActiveWantsField?.GetValue(data) is IList wants)
            {
                __state = new List<object>(wants.Count);
                for (int i = 0; i < wants.Count; i++)
                    __state.Add(wants[i]);
            }
        }

        private static void PostDrawWants(Pawn pawn, object data, List<object> __state)
        {
            if (!MP.IsInMultiplayer || pawn == null || data == null || __state == null)
                return;
            if (dataActiveWantsField?.GetValue(data) is not IList wants)
                return;
            if (wants.Count == __state.Count - 1)
            {
                int removedIdx = -1;
                for (int i = 0; i < __state.Count; i++)
                {
                    if (i >= wants.Count || !ReferenceEquals(wants[i], __state[i]))
                    {
                        removedIdx = i;
                        break;
                    }
                }
                if (removedIdx >= 0)
                {
                    // Restore locally and broadcast removal.
                    wants.Clear();
                    for (int i = 0; i < __state.Count; i++)
                        wants.Add(__state[i]);
                    SyncRemoveWant(pawn, removedIdx);
                }
            }
        }

        private static void SyncRemoveWant(Pawn pawn, int wantIndex)
        {
            var data = getWantsDataMethod?.Invoke(null, new object[] { pawn });
            if (data == null || dataActiveWantsField?.GetValue(data) is not IList wants)
                return;
            if (wantIndex >= 0 && wantIndex < wants.Count)
                wants.RemoveAt(wantIndex);
        }

        private static bool PreWantReorderLambda(object __instance, int __0, int __1)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance == null || pawnWantsDataType == null)
                return false;

            object data = null;
            foreach (var f in __instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (pawnWantsDataType.IsAssignableFrom(f.FieldType))
                {
                    data = f.GetValue(__instance);
                    break;
                }
            }

            Pawn pawn = null;
            if (data != null)
                DataToPawn.TryGetValue(data, out pawn);
            pawn ??= Find.Selector?.SingleSelectedThing as Pawn;

            if (pawn != null)
                SyncReorderWant(pawn, __0, __1);
            return false;
        }

        private static void SyncReorderWant(Pawn pawn, int from, int to)
        {
            var data = getWantsDataMethod?.Invoke(null, new object[] { pawn });
            if (data == null || dataActiveWantsField?.GetValue(data) is not IList wants)
                return;
            if (from < 0 || from >= wants.Count || to < 0 || to > wants.Count || from == to)
                return;
            object item = wants[from];
            wants.Insert(to, item);
            wants.RemoveAt(from < to ? from : from + 1);
        }

        private static bool PreQuirkRemoveLambda(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance == null)
                return false;

            Pawn pawn = AuditTrack2UiColUtil.FindFieldValueRecursive<Pawn>(__instance);
            object quirk = null;
            int qIndex = -1;
            foreach (var f in __instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (quirkType != null && quirkType.IsAssignableFrom(f.FieldType))
                    quirk = f.GetValue(__instance);
                else if (f.FieldType == typeof(int) && f.Name.Contains("Index"))
                    qIndex = (int)f.GetValue(__instance);
            }

            if (pawn != null)
            {
                var data = getWantsDataMethod?.Invoke(null, new object[] { pawn });
                if (data != null && dataQuirksField?.GetValue(data) is IList quirks)
                {
                    int idx = quirk != null ? quirks.IndexOf(quirk) : qIndex;
                    if (idx >= 0 && idx < quirks.Count)
                        SyncRemoveQuirk(pawn, idx);
                }
            }
            return false;
        }

        private static void SyncRemoveQuirk(Pawn pawn, int quirkIndex)
        {
            var data = getWantsDataMethod?.Invoke(null, new object[] { pawn });
            if (data == null || dataQuirksField?.GetValue(data) is not IList quirks)
                return;
            if (quirkIndex < 0 || quirkIndex >= quirks.Count)
                return;
            var quirk = quirks[quirkIndex];
            var def = quirk == null ? null : quirkDefField?.GetValue(quirk);
            var worker = def == null ? null : rewardDefWorkerProp?.GetValue(def);
            if (worker != null && rewardWorkerOnRemovedMethod != null)
                rewardWorkerOnRemovedMethod.Invoke(worker, new object[] { pawn, quirk });
            quirks.RemoveAt(quirkIndex);
        }
    }

    // =========================================================================
    // 10. wecardo.calltradeships (Call Trade Ships.dll)
    // =========================================================================
    [MpCompatFor("wecardo.calltradeships")]
    internal class AuditCallTradeShips
    {
        private static ConstructorInfo jobCtor;
        private static Type traderKindEnumType;
        private static object enumOrbital;
        private static object enumLander;

        public AuditCallTradeShips(ModContentPack mod)
        {
            try
            {
                var jobType = AccessTools.TypeByName("CallTradeShips.Job_CallTradeShip");
                var patchType = AccessTools.TypeByName("CallTradeShips.Patch_Building_CommsConsole_GetFloatMenuOptions");
                if (jobType == null || patchType == null)
                {
                    AuditTrack2UiColUtil.Warn("CallTradeShips", "core types not found");
                    return;
                }

                traderKindEnumType = jobType.GetNestedType("TraderKindEnum", BindingFlags.Public | BindingFlags.NonPublic);
                if (traderKindEnumType == null)
                {
                    AuditTrack2UiColUtil.Warn("CallTradeShips", "TraderKindEnum not found");
                    return;
                }
                enumOrbital = Enum.Parse(traderKindEnumType, "Orbital");
                enumLander = Enum.Parse(traderKindEnumType, "Lander");

                jobCtor = AccessTools.Constructor(jobType, new[] { typeof(JobDef), typeof(LocalTargetInfo), typeof(TraderKindDef), traderKindEnumType });
                if (jobCtor == null)
                {
                    AuditTrack2UiColUtil.Warn("CallTradeShips", "Job_CallTradeShip constructor not found");
                    return;
                }

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditCallTradeShips), nameof(SyncCallTradeShip)),
                    "CallTradeShips SyncCallTradeShip");

                int patched = 0;
                foreach (var nested in patchType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    foreach (var m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name.Contains("addOptions") && m.GetParameters().Length == 0 && m.ReturnType == typeof(void))
                        {
                            if (AuditTrack2UiColUtil.Patch(m, typeof(AuditCallTradeShips),
                                prefix: nameof(PreCallTradeShipLambda), label: "CallTradeShips " + m.Name))
                                patched++;
                        }
                    }
                }

                AuditTrack2UiColUtil.Ok("CallTradeShips", $"synced CallTradeShip float menu actions ({patched} lambdas) preserving Job_CallTradeShip subclass");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("CallTradeShips", "init", e);
            }
        }

        private static bool PreCallTradeShipLambda(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance == null)
                return false;

            Pawn pawn = AuditTrack2UiColUtil.FindFieldValueRecursive<Pawn>(__instance);
            Thing comms = AuditTrack2UiColUtil.FindFieldValueRecursive<Building_CommsConsole>(__instance)
                ?? AuditTrack2UiColUtil.FindFieldValueRecursive<Thing>(__instance);
            TraderKindDef traderKind = AuditTrack2UiColUtil.FindFieldValueRecursive<TraderKindDef>(__instance);
            bool isLander = traderKind == null;

            if (pawn != null && comms != null)
                SyncCallTradeShip(pawn, comms, traderKind, isLander);
            return false;
        }

        private static void SyncCallTradeShip(Pawn pawn, Thing commsConsole, TraderKindDef traderKind, bool isLander)
        {
            if (pawn == null || commsConsole == null || pawn.jobs == null || jobCtor == null)
                return;
            var jobDef = DefDatabase<JobDef>.GetNamedSilentFail("CallTradeShip");
            if (jobDef == null)
                return;

            var job = (Job)jobCtor.Invoke(new object[]
            {
                jobDef,
                new LocalTargetInfo(commsConsole),
                traderKind,
                isLander ? enumLander : enumOrbital
            });

            if (isLander)
            {
                pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc, true);
                return;
            }

            job.playerForced = true;
            if (pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc, false)
                && pawn.CurJob != null
                && pawn.CurJob.def.playerInterruptible
                && (pawn.CurJobDef == JobDefOf.Wait_Wander || pawn.CurJobDef == JobDefOf.GotoWander || !pawn.CurJob.playerForced))
            {
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, true, true);
            }
        }
    }

    // =========================================================================
    // 11. fumblesneeze.guestbedgizmo (GuestBedGizmo.dll)
    // =========================================================================
    [MpCompatFor("fumblesneeze.guestbedgizmo")]
    internal class AuditGuestBedGizmo
    {
        public AuditGuestBedGizmo(ModContentPack mod)
        {
            try
            {
                var installerType = AccessTools.TypeByName("GuestBedGizmo.Beds.GuestBedGizmoPatchInstaller");
                var ownerAssignType = AccessTools.TypeByName("GuestBedGizmo.Beds.GuestBedOwnerAssignmentPatch");

                int patched = 0;
                if (installerType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(installerType, "ProjectGizmos"),
                        typeof(AuditGuestBedGizmo), prefix: nameof(SkipInMp), label: "GuestBedGizmo ProjectGizmos"))
                        patched++;
                }

                if (ownerAssignType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(ownerAssignType, "PrepareAffectedBeds"),
                        typeof(AuditGuestBedGizmo), prefix: nameof(SkipInMp), label: "GuestBedGizmo PrepareAffectedBeds"))
                        patched++;
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(ownerAssignType, "ConvertGuestBedsAtCommit"),
                        typeof(AuditGuestBedGizmo), prefix: nameof(SkipInMpReturnTrue), label: "GuestBedGizmo ConvertGuestBedsAtCommit"))
                        patched++;
                }

                AuditTrack2UiColUtil.Ok("GuestBedGizmo", $"bypassed custom bed-owner gizmo override in MP ({patched} patches) so Hospitality's synced bed toggle runs cleanly");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("GuestBedGizmo", "init", e);
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool SkipInMpReturnTrue(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = true;
            return false;
        }
    }

    // =========================================================================
    // 12. ferny.texttool (TextTool.dll)
    // =========================================================================
    [MpCompatFor("ferny.texttool")]
    internal class AuditTextTool
    {
        private struct ActiveStateSnapshot
        {
            public bool Valid;
            public Vector3 ExactPos;
            public IntVec3 GridPos;
            public float Rotation;
            public float Scale;
            public string Text;
            public int DragState;
        }

        private static Type mapTextType;
        private static FieldInfo exactPosField;
        private static FieldInfo rotationField;
        private static FieldInfo scaleField;
        private static FieldInfo textField;
        private static FieldInfo colorField;
        private static FieldInfo fontNameField;
        private static FieldInfo outlineField;
        private static FieldInfo alignmentField;
        private static FieldInfo activeTextField;
        private static FieldInfo focusPendingField;
        private static FieldInfo dragStateField;
        private static FieldInfo mapTextDefField;

        private static Vector3? pendingLocalSpawnPos;

        public AuditTextTool(ModContentPack mod)
        {
            try
            {
                var desType = AccessTools.TypeByName("TextTool.Designator_TextTool");
                mapTextType = AccessTools.TypeByName("TextTool.MapText");
                var defOfType = AccessTools.TypeByName("TextTool.TT_DefOf");

                if (desType == null || mapTextType == null || defOfType == null)
                {
                    AuditTrack2UiColUtil.Warn("TextTool", "core types not found");
                    return;
                }

                exactPosField = AccessTools.Field(mapTextType, "exactPosition");
                rotationField = AccessTools.Field(mapTextType, "rotation");
                scaleField = AccessTools.Field(mapTextType, "scale");
                textField = AccessTools.Field(mapTextType, "text");
                colorField = AccessTools.Field(mapTextType, "color");
                fontNameField = AccessTools.Field(mapTextType, "fontName");
                outlineField = AccessTools.Field(mapTextType, "outline");
                alignmentField = AccessTools.Field(mapTextType, "alignment");
                activeTextField = AccessTools.Field(mapTextType, "activeText");
                focusPendingField = AccessTools.Field(mapTextType, "focusPending");
                dragStateField = AccessTools.Field(mapTextType, "dragState");
                mapTextDefField = AccessTools.Field(defOfType, "TT_MapText");

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTextTool), nameof(SyncSpawnMapText)),
                    "TextTool SyncSpawnMapText", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTextTool), nameof(SyncDestroyMapText)),
                    "TextTool SyncDestroyMapText", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTextTool), nameof(SyncUpdateMapText)),
                    "TextTool SyncUpdateMapText", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTextTool), nameof(SyncSetColor)),
                    "TextTool SyncSetColor", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTextTool), nameof(SyncSetFont)),
                    "TextTool SyncSetFont", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTextTool), nameof(SyncSetOutline)),
                    "TextTool SyncSetOutline", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTextTool), nameof(SyncSetAlignment)),
                    "TextTool SyncSetAlignment", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(AccessTools.Method(desType, "DesignateSingleCell", new[] { typeof(IntVec3) }),
                    typeof(AuditTextTool), prefix: nameof(PreDesignateSingleCell), prefixPriority: Priority.First,
                    prefixBefore: new[] { "multiplayer" },
                    label: "TextTool DesignateSingleCell");

                var drawActive = AccessTools.Method(mapTextType, "DrawActiveState");
                AuditTrack2UiColUtil.Patch(drawActive, typeof(AuditTextTool),
                    prefix: nameof(PreDrawActiveState), postfix: nameof(PostDrawActiveState),
                    transpiler: nameof(TranspileDrawActiveState), label: "TextTool DrawActiveState");

                // Patch ColorPicker callback lambdas declared on MapText
                var alignType = alignmentField?.FieldType;
                foreach (var m in AccessTools.GetDeclaredMethods(mapTextType))
                {
                    if (!m.Name.Contains("DrawActiveState"))
                        continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 1)
                        continue;
                    if (ps[0].ParameterType == typeof(Color))
                        AuditTrack2UiColUtil.Patch(m, typeof(AuditTextTool), prefix: nameof(PreColorLambda), label: "TextTool ColorLambda");
                    else if (ps[0].ParameterType == typeof(string))
                        AuditTrack2UiColUtil.Patch(m, typeof(AuditTextTool), prefix: nameof(PreFontLambda), label: "TextTool FontLambda");
                    else if (ps[0].ParameterType == typeof(bool))
                        AuditTrack2UiColUtil.Patch(m, typeof(AuditTextTool), prefix: nameof(PreOutlineLambda), label: "TextTool OutlineLambda");
                    else if (alignType != null && ps[0].ParameterType == alignType)
                        AuditTrack2UiColUtil.Patch(m, typeof(AuditTextTool), prefix: nameof(PreAlignmentLambda), label: "TextTool AlignmentLambda");
                }

                AuditTrack2UiColUtil.Ok("TextTool", "synced Designator_TextTool spawn (explicit Map/pos), MapText delete, move/rotate/scale/text, and style callbacks");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("TextTool", "init", e);
            }
        }

        private static bool PreDesignateSingleCell(Designator __instance, IntVec3 c)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            var map = __instance?.Map;
            if (map == null)
                return false;
            Vector3 pos = UI.MouseMapPosition();
            if (!pos.ToIntVec3().InBounds(map))
                pos = c.ToVector3Shifted();
            pendingLocalSpawnPos = pos;
            Find.DesignatorManager.Deselect();
            SyncSpawnMapText(map, pos.x, pos.y, pos.z);
            return false;
        }

        private static void SyncSpawnMapText(Map map, float x, float y, float z)
        {
            if (map == null || mapTextDefField == null)
                return;
            var def = mapTextDefField.GetValue(null) as ThingDef;
            if (def == null)
                return;
            Vector3 pos = new Vector3(x, y, z);
            IntVec3 cell = pos.ToIntVec3();
            if (!cell.InBounds(map))
                return;

            Thing mapText = ThingMaker.MakeThing(def, null);
            exactPosField.SetValue(mapText, pos);
            GenSpawn.Spawn(mapText, cell, map, WipeMode.Vanish);

            // Focus only on the PC that placed it (UI-only unsaved fields).
            if (pendingLocalSpawnPos.HasValue && (pendingLocalSpawnPos.Value - pos).sqrMagnitude < 0.0001f)
            {
                pendingLocalSpawnPos = null;
                focusPendingField?.SetValue(mapText, true);
                activeTextField?.SetValue(null, mapText);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDrawActiveState(IEnumerable<CodeInstruction> instructions)
        {
            var destroyMethod = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy), new[] { typeof(DestroyMode) });
            var replacement = AccessTools.Method(typeof(AuditTextTool), nameof(InterceptDestroy));
            foreach (var ci in instructions)
            {
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo mi && mi == destroyMethod)
                    yield return new CodeInstruction(OpCodes.Call, replacement) { labels = ci.labels, blocks = ci.blocks };
                else
                    yield return ci;
            }
        }

        private static void InterceptDestroy(Thing thing, DestroyMode mode)
        {
            if (MP.IsInMultiplayer && MP.InInterface)
            {
                if (thing != null && !thing.Destroyed)
                    SyncDestroyMapText(thing);
                return;
            }
            thing?.Destroy(mode);
        }

        private static void SyncDestroyMapText(Thing mapText)
        {
            if (mapText != null && !mapText.Destroyed)
                mapText.Destroy(DestroyMode.Vanish);
        }

        private static void PreDrawActiveState(Thing __instance, out ActiveStateSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            __state = new ActiveStateSnapshot
            {
                Valid = true,
                ExactPos = (Vector3)exactPosField.GetValue(__instance),
                GridPos = __instance.Position,
                Rotation = (float)rotationField.GetValue(__instance),
                Scale = (float)scaleField.GetValue(__instance),
                Text = textField.GetValue(__instance) as string ?? string.Empty,
                DragState = dragStateField == null ? 0 : Convert.ToInt32(dragStateField.GetValue(null))
            };
        }

        private static void PostDrawActiveState(Thing __instance, ActiveStateSnapshot __state)
        {
            if (!__state.Valid || __instance == null || __instance.Destroyed)
                return;

            // Never let UI drag mutate Map.thingGrid locally.
            if (__instance.Position != __state.GridPos && __instance.Spawned)
                __instance.Position = __state.GridPos;

            Vector3 newPos = (Vector3)exactPosField.GetValue(__instance);
            float newRot = (float)rotationField.GetValue(__instance);
            float newScale = (float)scaleField.GetValue(__instance);
            string newText = textField.GetValue(__instance) as string ?? string.Empty;
            int newDrag = dragStateField == null ? 0 : Convert.ToInt32(dragStateField.GetValue(null));

            bool textChanged = !string.Equals(newText, __state.Text, StringComparison.Ordinal);
            bool dragFinished = __state.DragState != 0 && newDrag == 0;

            if (textChanged)
                textField.SetValue(__instance, __state.Text);

            // B34 (Step 1): Restore exactPosition, rotation, and scale from __state on dragFinished before SyncUpdateMapText.
            if (dragFinished)
            {
                exactPosField.SetValue(__instance, __state.ExactPos);
                rotationField.SetValue(__instance, __state.Rotation);
                scaleField.SetValue(__instance, __state.Scale);
            }

            if (textChanged || dragFinished)
                SyncUpdateMapText(__instance, newPos.x, newPos.y, newPos.z, newRot, newScale, newText);
        }

        private static void SyncUpdateMapText(Thing mapText, float px, float py, float pz, float rot, float scale, string text)
        {
            if (mapText == null || mapText.Destroyed || !mapText.Spawned || !mapTextType.IsInstanceOfType(mapText))
                return;
            Vector3 pos = new Vector3(px, py, pz);
            exactPosField.SetValue(mapText, pos);
            IntVec3 cell = pos.ToIntVec3();
            if (cell != mapText.Position && cell.InBounds(mapText.Map))
                mapText.Position = cell;
            rotationField.SetValue(mapText, rot);
            scaleField.SetValue(mapText, scale);
            textField.SetValue(mapText, text ?? string.Empty);
        }

        private static bool PreColorLambda(Thing __instance, Color __0)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (__instance != null) SyncSetColor(__instance, __0);
            return false;
        }

        private static bool PreFontLambda(Thing __instance, string __0)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (__instance != null) SyncSetFont(__instance, __0 ?? string.Empty);
            return false;
        }

        private static bool PreOutlineLambda(Thing __instance, bool __0)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (__instance != null) SyncSetOutline(__instance, __0);
            return false;
        }

        private static bool PreAlignmentLambda(Thing __instance, object __0)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            if (__instance != null && __0 != null) SyncSetAlignment(__instance, Convert.ToInt32(__0));
            return false;
        }

        private static void SyncSetColor(Thing mapText, Color c)
        {
            if (mapText != null && !mapText.Destroyed && mapTextType.IsInstanceOfType(mapText))
                colorField?.SetValue(mapText, c);
        }

        private static void SyncSetFont(Thing mapText, string font)
        {
            if (mapText != null && !mapText.Destroyed && mapTextType.IsInstanceOfType(mapText))
                fontNameField?.SetValue(mapText, font ?? string.Empty);
        }

        private static void SyncSetOutline(Thing mapText, bool outline)
        {
            if (mapText != null && !mapText.Destroyed && mapTextType.IsInstanceOfType(mapText))
                outlineField?.SetValue(mapText, outline);
        }

        private static void SyncSetAlignment(Thing mapText, int alignment)
        {
            if (mapText != null && !mapText.Destroyed && mapTextType.IsInstanceOfType(mapText) && alignmentField != null)
                alignmentField.SetValue(mapText, Enum.ToObject(alignmentField.FieldType, alignment));
        }
    }

    // =========================================================================
    // 13. jaeger972.generippergene (GeneRipperGene.dll)
    // =========================================================================
    [MpCompatFor("jaeger972.generippergene")]
    internal class AuditGeneRipperGene
    {
        private static Type compType;
        private static Type winType;
        private static FieldInfo dictField;
        private static FieldInfo actorField;
        private static bool suppressPostCloseSync;
        private static bool confirmedOnFrame;

        public AuditGeneRipperGene(ModContentPack mod)
        {
            try
            {
                compType = AccessTools.TypeByName("GeneRipToEndogenes.GameComp_GeneRipToEndogenes");
                winType = AccessTools.TypeByName("GeneRipToEndogenes.Window_SelectGene");
                if (compType == null || winType == null)
                {
                    AuditTrack2UiColUtil.Warn("GeneRipperGene", "core types not found");
                    return;
                }

                dictField = AccessTools.Field(compType, "SelectedGeneDefByPawn");
                actorField = AccessTools.Field(winType, "actor");
                if (dictField == null || actorField == null)
                {
                    AuditTrack2UiColUtil.Warn("GeneRipperGene", "required fields not found");
                    return;
                }

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditGeneRipperGene), nameof(SyncSelectGene)),
                    "GeneRipperGene SyncSelectGene");

                AuditTrack2UiColUtil.Patch(AccessTools.Method(winType, "DoWindowContents", new[] { typeof(Rect) }),
                    typeof(AuditGeneRipperGene), prefix: nameof(PreDoWindowContents), postfix: nameof(PostDoWindowContents),
                    label: "GeneRipperGene DoWindowContents");
                AuditTrack2UiColUtil.Patch(AccessTools.Method(winType, "PostClose"),
                    typeof(AuditGeneRipperGene), prefix: nameof(PrePostClose),
                    label: "GeneRipperGene PostClose");

                // Owner-only window gate: open Window_SelectGene only on the owning player's PC (MP.RealPlayerFaction == pawn.Faction).
                var jobDriverType = AccessTools.TypeByName("GeneRipToEndogenes.JobDriver_GeneRipToEndogenes");
                if (jobDriverType != null)
                {
                    MethodInfo openMethod = AccessTools.Method(jobDriverType, "<MakeNewToils>b__3_3", Type.EmptyTypes);
                    if (openMethod == null)
                    {
                        foreach (var m in jobDriverType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (m.ReturnType != typeof(void) || m.GetParameters().Length != 0)
                                continue;
                            try
                            {
                                var ins = PatchProcessor.GetCurrentInstructions(m);
                                for (int i = 0; i < ins.Count; i++)
                                {
                                    if (ins[i].opcode == System.Reflection.Emit.OpCodes.Newobj
                                        && ins[i].operand is ConstructorInfo ctor
                                        && ctor.DeclaringType == winType)
                                    {
                                        openMethod = m;
                                        break;
                                    }
                                }
                            }
                            catch { }
                            if (openMethod != null) break;
                        }
                    }
                    if (openMethod != null)
                    {
                        AuditTrack2UiColUtil.Patch(openMethod, typeof(AuditGeneRipperGene),
                            prefix: nameof(PreOpenSelectWindow), label: "GeneRipperGene OpenSelectWindow owner gate");
                    }
                    else
                    {
                        AuditTrack2UiColUtil.Warn("GeneRipperGene", "JobDriver_GeneRipToEndogenes Window_SelectGene opener not found");
                    }
                }

                AuditTrack2UiColUtil.Ok("GeneRipperGene", "synced Window_SelectGene selection/cancel + owner-only open gate");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("GeneRipperGene", "init", e);
            }
        }

        private static bool PreOpenSelectWindow(Verse.AI.JobDriver __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;
            return __instance?.pawn != null && __instance.pawn.Faction == MP.RealPlayerFaction;
        }

        private static Dictionary<Pawn, GeneDef> GetDict()
        {
            var comp = Current.Game?.GetComponent(compType);
            return comp == null ? null : dictField?.GetValue(comp) as Dictionary<Pawn, GeneDef>;
        }

        private struct WindowState
        {
            public bool Track;
            public Pawn Actor;
            public bool HadKey;
            public GeneDef PrevGene;
        }

        private static void PreDoWindowContents(Window __instance, out WindowState __state)
        {
            __state = default;
            confirmedOnFrame = false;
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            var actor = actorField.GetValue(__instance) as Pawn;
            var dict = GetDict();
            if (actor == null || dict == null)
                return;
            bool hadKey = dict.TryGetValue(actor, out var prev);
            __state = new WindowState { Track = true, Actor = actor, HadKey = hadKey, PrevGene = prev };
        }

        private static void PostDoWindowContents(WindowState __state)
        {
            if (!__state.Track)
                return;
            var dict = GetDict();
            if (dict == null)
                return;
            bool hasNow = dict.TryGetValue(__state.Actor, out var nowVal);
            if (hasNow != __state.HadKey || nowVal != __state.PrevGene)
            {
                // Revert local mutation and broadcast selection to all PCs.
                if (__state.HadKey)
                    dict[__state.Actor] = __state.PrevGene;
                else
                    dict.Remove(__state.Actor);
                confirmedOnFrame = true;
                SyncSelectGene(__state.Actor, nowVal);
            }
        }

        private static bool PrePostClose(Window __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (suppressPostCloseSync || confirmedOnFrame)
                return false;
            if (!MP.InInterface)
                return true;

            var actor = actorField?.GetValue(__instance) as Pawn;
            var dict = GetDict();
            if (actor != null && dict != null && !dict.ContainsKey(actor))
                SyncSelectGene(actor, null);
            return false;
        }

        private static void SyncSelectGene(Pawn actor, GeneDef geneDef)
        {
            if (actor == null)
                return;
            var dict = GetDict();
            if (dict != null)
                dict[actor] = geneDef;

            // Close any open Window_SelectGene for this actor on all PCs without re-triggering cancel.
            if (Find.WindowStack == null)
                return;
            var toClose = new List<Window>();
            var windows = Find.WindowStack.Windows;
            for (int i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                if (winType.IsInstanceOfType(w) && ReferenceEquals(actorField.GetValue(w), actor))
                    toClose.Add(w);
            }
            if (toClose.Count > 0)
            {
                suppressPostCloseSync = true;
                try
                {
                    for (int i = 0; i < toClose.Count; i++)
                        toClose[i].Close(false);
                }
                finally
                {
                    suppressPostCloseSync = false;
                }
            }
        }
    }

    // =========================================================================
    // 14. neachi.simplepetstay (SimplePetStay.dll)
    // =========================================================================
    [MpCompatFor("neachi.simplepetstay")]
    internal class AuditSimplePetStay
    {
        private static Type compType;
        private static MethodInfo canSitNowMethod;
        private static MethodInfo orderStayMethod;
        private static MethodInfo cancelStayMethod;
        private static PropertyInfo isStayingProp;

        public AuditSimplePetStay(ModContentPack mod)
        {
            try
            {
                compType = AccessTools.TypeByName("SimplePetStay.CompPetStay");
                if (compType == null)
                {
                    AuditTrack2UiColUtil.Warn("SimplePetStay", "CompPetStay not found");
                    return;
                }

                canSitNowMethod = AccessTools.Method(compType, "CanSitNow");
                orderStayMethod = AccessTools.Method(compType, "OrderStay", new[] { typeof(IntVec3) });
                cancelStayMethod = AccessTools.Method(compType, "CancelStay", new[] { typeof(bool), typeof(string) });
                isStayingProp = AccessTools.Property(compType, "IsStaying");

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditSimplePetStay), nameof(SyncOrderStay)),
                    "SimplePetStay SyncOrderStay", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditSimplePetStay), nameof(SyncCancelStay)),
                    "SimplePetStay SyncCancelStay", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(AccessTools.Method(compType, "CompGetGizmosExtra"),
                    typeof(AuditSimplePetStay), postfix: nameof(PostCompGetGizmosExtra),
                    label: "SimplePetStay CompGetGizmosExtra");

                AuditTrack2UiColUtil.Ok("SimplePetStay", "synced OrderStay/CancelStay gizmos with explicit Pawn lists (leaving sim CancelStay ticks untouched)");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("SimplePetStay", "init", e);
            }
        }

        private static ThingComp GetPetStayComp(Pawn pawn)
        {
            if (pawn == null || compType == null) return null;
            var comps = pawn.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (compType.IsInstanceOfType(comps[i]))
                    return comps[i];
            }
            return null;
        }

        private static IEnumerable<Gizmo> PostCompGetGizmosExtra(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && __instance?.parent is Pawn ownerPawn)
                {
                    if (g is Command_Target cmdTarget)
                    {
                        cmdTarget.action = target =>
                        {
                            var pawns = CollectSelectedPawns(ownerPawn, forCancel: false);
                            if (pawns.Count > 0 && target.Cell.IsValid)
                                SyncOrderStay(pawns, target.Cell);
                        };
                    }
                    else if (g is Command_Action cmdAction)
                    {
                        cmdAction.action = () =>
                        {
                            var pawns = CollectSelectedPawns(ownerPawn, forCancel: true);
                            if (pawns.Count > 0)
                                SyncCancelStay(pawns);
                        };
                    }
                }
                yield return g;
            }
        }

        private static List<Pawn> CollectSelectedPawns(Pawn fallback, bool forCancel)
        {
            var result = new List<Pawn>();
            var selected = Find.Selector?.SelectedObjects;
            if (selected != null && selected.Count > 0)
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    if (selected[i] is Pawn p)
                    {
                        var comp = GetPetStayComp(p);
                        if (comp != null && (forCancel ? (bool)isStayingProp.GetValue(comp) : (bool)canSitNowMethod.Invoke(comp, null)))
                            result.Add(p);
                    }
                }
            }
            else if (fallback != null)
            {
                var comp = GetPetStayComp(fallback);
                if (comp != null && (forCancel ? (bool)isStayingProp.GetValue(comp) : (bool)canSitNowMethod.Invoke(comp, null)))
                    result.Add(fallback);
            }
            return result;
        }

        private static void SyncOrderStay(List<Pawn> pawns, IntVec3 cell)
        {
            if (pawns == null || !cell.IsValid)
                return;
            for (int i = 0; i < pawns.Count; i++)
            {
                var comp = GetPetStayComp(pawns[i]);
                if (comp != null && (bool)canSitNowMethod.Invoke(comp, null))
                    orderStayMethod.Invoke(comp, new object[] { cell });
            }
        }

        private static void SyncCancelStay(List<Pawn> pawns)
        {
            if (pawns == null)
                return;
            for (int i = 0; i < pawns.Count; i++)
            {
                var comp = GetPetStayComp(pawns[i]);
                if (comp != null && (bool)isStayingProp.GetValue(comp))
                    cancelStayMethod.Invoke(comp, new object[] { false, null });
            }
        }
    }

    // =========================================================================
    // 15. memegoddess.mealsonwheels (Meals_On_Wheels.dll)
    // =========================================================================
    [MpCompatFor("memegoddess.mealsonwheels")]
    internal class AuditMealsOnWheels
    {
        public AuditMealsOnWheels(ModContentPack mod)
        {
            try
            {
                var m = AccessTools.Method("Meals_On_Wheels.FoodGrabbing:Postfix");
                if (AuditTrack2UiColUtil.Patch(m, typeof(AuditMealsOnWheels),
                    prefix: nameof(PreFoodGrabbingPostfix), label: "MealsOnWheels FoodGrabbing.Postfix"))
                {
                    AuditTrack2UiColUtil.Ok("MealsOnWheels", "guarded FoodGrabbing.Postfix (PassengerShuttle TryDrop) in MP UI interface");
                }
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("MealsOnWheels", "init", e);
            }
        }

        private static bool PreFoodGrabbingPostfix() => !(MP.IsInMultiplayer && MP.InInterface);
    }

    // =========================================================================
    // 16. honestclark.dressacorpse (DressACorpse.dll)
    // =========================================================================
    [MpCompatFor("honestclark.dressacorpse")]
    internal class AuditDressACorpse
    {
        public AuditDressACorpse(ModContentPack mod)
        {
            try
            {
                var utilType = AccessTools.TypeByName("DressACorpse.DressCorpseUtility");
                var dressProvider = AccessTools.TypeByName("DressACorpse.FloatMenuOptionProvider_DressOtherCorpse");
                var giveProvider = AccessTools.TypeByName("DressACorpse.FloatMenuOptionProvider_GiveCorpseItem");

                if (utilType == null)
                {
                    AuditTrack2UiColUtil.Warn("DressACorpse", "DressCorpseUtility not found");
                    return;
                }

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditDressACorpse), nameof(SyncSetForbidden)),
                    "DressACorpse SyncSetForbidden", cancelIfAnyArgNull: true);

                var pickup = AccessTools.Method(utilType, "Pickup", new[] { typeof(Pawn), typeof(Thing), typeof(Thing) });
                var pickupCount = AccessTools.Method(utilType, "PickupCount", new[] { typeof(Pawn), typeof(Thing), typeof(Thing), typeof(int) });
                AuditTrack2UiColUtil.RegSync(pickup, "DressACorpse Pickup", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(pickupCount, "DressACorpse PickupCount", cancelIfAnyArgNull: true);

                int transpiled = 0;
                foreach (var provider in new[] { dressProvider, giveProvider })
                {
                    if (provider == null) continue;
                    foreach (var nested in provider.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        foreach (var m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (CallsSetForbidden(m))
                            {
                                if (AuditTrack2UiColUtil.Patch(m, typeof(AuditDressACorpse),
                                    transpiler: nameof(TranspileSetForbidden), label: "DressACorpse " + nested.Name + "." + m.Name))
                                    transpiled++;
                            }
                        }
                    }
                }

                AuditTrack2UiColUtil.Ok("DressACorpse", $"synced Pickup/PickupCount and redirected {transpiled} float-menu SetForbidden sites");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("DressACorpse", "init", e);
            }
        }

        private static bool CallsSetForbidden(MethodBase m)
        {
            try
            {
                return PatchProcessor.GetOriginalInstructions(m).Any(ci =>
                    ci.operand is MethodInfo mi && mi.DeclaringType == typeof(ForbidUtility) && mi.Name == nameof(ForbidUtility.SetForbidden));
            }
            catch
            {
                return false;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileSetForbidden(IEnumerable<CodeInstruction> instructions)
        {
            var setForb = AccessTools.Method(typeof(ForbidUtility), nameof(ForbidUtility.SetForbidden),
                new[] { typeof(Thing), typeof(bool), typeof(bool) });
            var replacement = AccessTools.Method(typeof(AuditDressACorpse), nameof(InterceptSetForbidden));
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo mi && mi == setForb)
                    yield return new CodeInstruction(OpCodes.Call, replacement) { labels = ci.labels, blocks = ci.blocks };
                else
                    yield return ci;
            }
        }

        private static void InterceptSetForbidden(Thing t, bool value, bool warnOnFail)
        {
            if (MP.IsInMultiplayer && MP.InInterface)
            {
                if (t != null)
                    SyncSetForbidden(t, value);
                return;
            }
            t?.SetForbidden(value, warnOnFail);
        }

        private static void SyncSetForbidden(Thing t, bool value)
        {
            t?.SetForbidden(value, false);
        }
    }

    // =========================================================================
    // 17. iceworld.icefishing (IceFishing.dll)
    // =========================================================================
    [MpCompatFor("iceworld.icefishing")]
    internal class AuditIceFishing
    {
        public AuditIceFishing(ModContentPack mod)
        {
            try
            {
                var m = AccessTools.Method("IceWorld.IceFishing.HarmonyPatches:GetFloatMenuOptionsPostfix");
                if (AuditTrack2UiColUtil.Patch(m, typeof(AuditIceFishing),
                    postfix: nameof(PostGetFloatMenuOptions), label: "IceFishing GetFloatMenuOptionsPostfix"))
                {
                    AuditTrack2UiColUtil.Ok("IceFishing", "wrapped Zone_Fishing.GetFloatMenuOptions iterator with Rand.PushState/PopState in MP");
                }
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("IceFishing", "init", e);
            }
        }

        private static void PostGetFloatMenuOptions(ref IEnumerable<FloatMenuOption> __result)
        {
            if (MP.IsInMultiplayer && __result != null)
                __result = WrapPushPopRand(__result);
        }

        private static IEnumerable<FloatMenuOption> WrapPushPopRand(IEnumerable<FloatMenuOption> source)
        {
            using var enumerator = source.GetEnumerator();
            while (true)
            {
                bool moved;
                Rand.PushState();
                try
                {
                    moved = enumerator.MoveNext();
                }
                finally
                {
                    Rand.PopState();
                }
                if (!moved)
                    yield break;
                yield return enumerator.Current;
            }
        }
    }

    // =========================================================================
    // 18. mehni.numbers (Numbers.dll)
    // =========================================================================
    [MpCompatFor("mehni.numbers")]
    internal class AuditNumbers
    {
        private static FieldInfo prisonerDraggingField;

        public AuditNumbers(ModContentPack mod)
        {
            try
            {
                var extractSkullType = AccessTools.TypeByName("Numbers.PawnColumnWorker_ExtractSkull");
                var forbiddenType = AccessTools.TypeByName("Numbers.PawnColumnWorker_Forbidden");
                var invType = AccessTools.TypeByName("Numbers.PawnColumnWorker_Inventory");
                var invDropAllType = AccessTools.TypeByName("Numbers.PawnColumnWorker_InventoryDropAll");
                var equipType = AccessTools.TypeByName("Numbers.PawnColumnWorker_Equipment");
                var prisonerType = AccessTools.TypeByName("Numbers.PawnColumnWorker_PrisonerInteraction");
                var selfTendType = AccessTools.TypeByName("Numbers.PawnColumnWorker_SelfTend");

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditNumbers), nameof(SyncExtractSkull)),
                    "Numbers SyncExtractSkull", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditNumbers), nameof(SyncForbidden)),
                    "Numbers SyncForbidden", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditNumbers), nameof(SyncDropInventoryThing)),
                    "Numbers SyncDropInventoryThing", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditNumbers), nameof(SyncInventoryDropAll)),
                    "Numbers SyncInventoryDropAll", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditNumbers), nameof(SyncPrisonerInteraction)),
                    "Numbers SyncPrisonerInteraction", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditNumbers), nameof(SyncSelfTend)),
                    "Numbers SyncSelfTend", cancelIfAnyArgNull: true);

                int patched = 0;

                if (extractSkullType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(extractSkullType, "SetValue"),
                        typeof(AuditNumbers), prefix: nameof(PreExtractSkullSetValue), label: "Numbers ExtractSkull"))
                        patched++;
                }

                if (forbiddenType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(forbiddenType, "SetValue"),
                        typeof(AuditNumbers), prefix: nameof(PreForbiddenSetValue), label: "Numbers Forbidden"))
                        patched++;
                }

                if (invType != null)
                {
                    foreach (var nested in invType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        foreach (var m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (m.GetParameters().Length == 0 && CallsTryDrop(m))
                            {
                                if (AuditTrack2UiColUtil.Patch(m, typeof(AuditNumbers),
                                    prefix: nameof(PreInventoryDropLambda), label: "Numbers InventoryDropLambda"))
                                    patched++;
                            }
                        }
                    }
                }

                if (equipType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(equipType, "DropThing"),
                        typeof(AuditNumbers), postfix: nameof(PostEquipmentDropThing), label: "Numbers Equipment.DropThing"))
                        patched++;
                }

                if (invDropAllType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(invDropAllType, "ClickedIcon"),
                        typeof(AuditNumbers), prefix: nameof(PreInventoryDropAll), label: "Numbers InventoryDropAll"))
                        patched++;
                }

                if (prisonerType != null)
                {
                    prisonerDraggingField = AccessTools.Field(prisonerType, "dragging");
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(prisonerType, "DrawInteractionRadioButton"),
                        typeof(AuditNumbers), prefix: nameof(PreDrawInteractionRadioButton), label: "Numbers PrisonerInteraction"))
                        patched++;
                }

                if (selfTendType != null)
                {
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(selfTendType, "SetValue"),
                        typeof(AuditNumbers), prefix: nameof(PreSelfTendSetValue), label: "Numbers SelfTend"))
                        patched++;
                }

                AuditTrack2UiColUtil.Ok("Numbers", $"synced ExtractSkull, Forbidden, Inventory Drop/DropAll, PrisonerInteraction, and SelfTend ({patched} patches)");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("Numbers", "init", e);
            }
        }

        private static bool CallsTryDrop(MethodBase m)
        {
            try
            {
                return PatchProcessor.GetOriginalInstructions(m).Any(ci =>
                    ci.operand is MethodInfo mi && mi.Name == nameof(ThingOwner.TryDrop));
            }
            catch
            {
                return false;
            }
        }

        private static bool PreExtractSkullSetValue(Pawn pawn, bool value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (pawn != null)
                SyncExtractSkull(pawn, value);
            return false;
        }

        private static void SyncExtractSkull(Pawn pawn, bool value)
        {
            Thing thing = pawn?.ParentHolder as Thing;
            if (thing == null || thing.Map == null)
                return;
            if (value)
            {
                if (thing.Map.designationManager.DesignationOn(thing, DesignationDefOf.ExtractSkull) == null)
                    thing.Map.designationManager.AddDesignation(new Designation(thing, DesignationDefOf.ExtractSkull));
            }
            else
            {
                thing.Map.designationManager.TryRemoveDesignationOn(thing, DesignationDefOf.ExtractSkull);
            }
        }

        private static bool PreForbiddenSetValue(Pawn pawn, bool value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (pawn?.ParentHolder is Thing thing)
                SyncForbidden(thing, value);
            return false;
        }

        private static void SyncForbidden(Thing thing, bool value)
        {
            thing?.SetForbidden(value, false);
        }

        private static bool PreInventoryDropLambda(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance == null)
                return false;
            Pawn selPawn = AuditTrack2UiColUtil.FindFieldValueRecursive<Pawn>(__instance);
            Thing thing = null;
            foreach (var f in __instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (f.FieldType == typeof(Thing))
                {
                    thing = f.GetValue(__instance) as Thing;
                    break;
                }
            }
            if (selPawn != null && thing != null)
                SyncDropInventoryThing(selPawn, thing);
            return false;
        }

        private static void PostEquipmentDropThing(Thing thing, Pawn selPawn, ref Action __result)
        {
            if (!MP.IsInMultiplayer || __result == null || thing == null || selPawn == null)
                return;
            if (selPawn.inventory?.innerContainer != null && selPawn.inventory.innerContainer.Contains(thing) && !thing.def.destroyOnDrop)
                __result = () => SyncDropInventoryThing(selPawn, thing);
        }

        private static void SyncDropInventoryThing(Pawn selPawn, Thing thing)
        {
            if (selPawn == null || thing == null || !selPawn.Spawned || selPawn.Map == null)
                return;
            if (selPawn.inventory?.innerContainer != null && selPawn.inventory.innerContainer.Contains(thing))
                selPawn.inventory.innerContainer.TryDrop(thing, selPawn.Position, selPawn.Map, ThingPlaceMode.Near, out _);
        }

        private static bool PreInventoryDropAll(Pawn pawn)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (pawn != null)
                SyncInventoryDropAll(pawn);
            return false;
        }

        private static void SyncInventoryDropAll(Pawn pawn)
        {
            if (pawn == null || pawn.Faction == null || pawn.inventory == null)
                return;
            if ((pawn.IsColonistPlayerControlled || pawn.IsPrisonerOfColony || (WildManUtility.AnimalOrWildMan(pawn) && pawn.Faction.IsPlayer))
                && pawn.inventory.FirstUnloadableThing != default(ThingCount))
            {
                pawn.inventory.DropAllNearPawn(pawn.PositionHeld, false, false);
            }
        }

        private static bool PreDrawInteractionRadioButton(object __instance, Rect rect, Pawn pawn, PrisonerInteractionModeDef prisonerInteraction)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (pawn?.guest == null || prisonerInteraction == null)
                return false;

            Widgets.RadioButton(rect.x, rect.y, pawn.guest.ExclusiveInteractionMode == prisonerInteraction, false);

            bool dragging = prisonerDraggingField != null && (bool)prisonerDraggingField.GetValue(__instance);
            if (Input.GetMouseButtonUp(0) || !Input.GetMouseButtonDown(0))
                dragging = false;

            if (Mouse.IsOver(rect))
            {
                if (Input.GetMouseButton(0))
                {
                    dragging = true;
                    if (pawn.guest.ExclusiveInteractionMode != prisonerInteraction)
                        SyncPrisonerInteraction(pawn, prisonerInteraction);
                }
                else if (dragging && pawn.guest.ExclusiveInteractionMode != prisonerInteraction)
                {
                    SyncPrisonerInteraction(pawn, prisonerInteraction);
                    SoundDefOf.Designate_DragStandard_Changed.PlayOneShotOnCamera();
                }
            }

            prisonerDraggingField?.SetValue(__instance, dragging);
            return false;
        }

        private static void SyncPrisonerInteraction(Pawn pawn, PrisonerInteractionModeDef mode)
        {
            if (pawn?.guest == null || mode == null)
                return;
            pawn.guest.SetExclusiveInteraction(mode);
            if (ModsConfig.IdeologyActive
                && pawn.guest.ExclusiveInteractionMode == PrisonerInteractionModeDefOf.Convert
                && pawn.guest.ideoForConversion == null
                && Faction.OfPlayer?.ideos != null)
            {
                pawn.guest.ideoForConversion = Faction.OfPlayer.ideos.PrimaryIdeo;
            }
        }

        private static bool PreSelfTendSetValue(Pawn pawn, bool value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (pawn?.playerSettings == null)
                return false;

            if (pawn.workSettings != null)
            {
                int priority;
                try
                {
                    priority = pawn.workSettings.GetPriority(WorkTypeDefOf.Doctor);
                }
                catch (ArgumentOutOfRangeException)
                {
                    Messages.Message("Cannot enable self tend because work priorities are uninitialized or corrupt for the pawn.",
                        pawn, MessageTypeDefOf.CautionInput, false);
                    return false;
                }
                if (value && priority == 0)
                {
                    Messages.Message("MessageSelfTendUnsatisfied".Translate(pawn.LabelShort, pawn),
                        MessageTypeDefOf.CautionInput, false);
                }
            }

            SyncSelfTend(pawn, value);
            return false;
        }

        private static void SyncSelfTend(Pawn pawn, bool value)
        {
            if (pawn?.playerSettings != null)
                pawn.playerSettings.selfTend = value;
        }
    }

    // =========================================================================
    // 19. ogliss.thewhitecrayon.quarry (Quarry.dll)
    // =========================================================================
    [MpCompatFor("ogliss.thewhitecrayon.quarry")]
    internal class AuditQuarry
    {
        public AuditQuarry(ModContentPack mod)
        {
            try
            {
                var quarryType = AccessTools.TypeByName("Quarry.Building_Quarry");
                if (quarryType == null)
                {
                    AuditTrack2UiColUtil.Warn("Quarry", "Building_Quarry not found");
                    return;
                }

                int synced = 0;
                foreach (var name in new[] { "MineModeResources", "MineModeBlocks", "MineModeChunks" })
                {
                    if (AuditTrack2UiColUtil.RegSync(AccessTools.Method(quarryType, name), "Quarry " + name, cancelIfAnyArgNull: true) != null)
                        synced++;
                }
                if (AuditTrack2UiColUtil.RegSync(AccessTools.Method(quarryType, "ToggleAutoHaul"), "Quarry ToggleAutoHaul") != null)
                    synced++;

                AuditTrack2UiColUtil.Ok("Quarry", $"synced {synced} Building_Quarry gizmo methods");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("Quarry", "init", e);
            }
        }
    }

    // =========================================================================
    // 20a. local.moredoorvariants (MoreDoorVariants.dll)
    // =========================================================================
    [MpCompatFor("local.moredoorvariants")]
    internal class AuditMoreDoorVariants
    {
        private struct AccessFlagsSnapshot
        {
            public bool Valid;
            public Thing Door;
            public object Access;
            public bool Visitors;
            public bool Prisoners;
            public bool Slaves;
            public bool Animals;
            public bool Mechanoids;
        }

        private static Thing currentAccessDialogDoor;
        private static FieldInfo dialogDoorField;
        private static PropertyInfo doorAccessProp;
        private static MethodInfo notifyAccessChangedMethod;
        private static MethodInfo setColonistAllowedMethod;
        private static FieldInfo allowVisitorsField;
        private static FieldInfo allowPrisonersField;
        private static FieldInfo allowSlavesField;
        private static FieldInfo allowAnimalsField;
        private static FieldInfo allowMechsField;

        public AuditMoreDoorVariants(ModContentPack mod)
        {
            try
            {
                var brokenType = AccessTools.TypeByName("MoreDoorVariants.Building_BrokenBulkheadDoor");
                var bulwarkType = AccessTools.TypeByName("MoreDoorVariants.Building_SpaceshipBulwarkDoor");
                var accessType = AccessTools.TypeByName("MoreDoorVariants.SpaceshipDoorAccess");
                var accessDialogType = AccessTools.TypeByName("MoreDoorVariants.Dialog_SpaceshipDoorAccess");

                int count = 0;
                if (brokenType != null)
                {
                    if (AuditTrack2UiColUtil.RegSync(AccessTools.Method(brokenType, "RequestRepair"), "MoreDoorVariants RequestRepair") != null)
                        count++;
                }

                if (bulwarkType != null)
                {
                    if (AuditTrack2UiColUtil.RegSync(AccessTools.Method(bulwarkType, "SetBarrierColor", new[] { typeof(Color) }),
                        "MoreDoorVariants SetBarrierColor") != null)
                        count++;
                    doorAccessProp = AccessTools.Property(bulwarkType, "Access");
                    notifyAccessChangedMethod = AccessTools.Method(bulwarkType, "NotifyAccessChanged");
                }

                if (accessType != null && accessDialogType != null && doorAccessProp != null)
                {
                    dialogDoorField = AccessTools.Field(accessDialogType, "door");
                    allowVisitorsField = AccessTools.Field(accessType, "AllowVisitors");
                    allowPrisonersField = AccessTools.Field(accessType, "AllowPrisoners");
                    allowSlavesField = AccessTools.Field(accessType, "AllowSlaves");
                    allowAnimalsField = AccessTools.Field(accessType, "AllowAnimals");
                    allowMechsField = AccessTools.Field(accessType, "AllowMechanoids");
                    setColonistAllowedMethod = AccessTools.Method(accessType, "SetColonistAllowed", new[] { typeof(Pawn), typeof(bool) });

                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditMoreDoorVariants), nameof(SyncSetAccessFlags)),
                        "MoreDoorVariants SyncSetAccessFlags", cancelIfAnyArgNull: true);
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditMoreDoorVariants), nameof(SyncSetColonistAllowed)),
                        "MoreDoorVariants SyncSetColonistAllowed", cancelIfAnyArgNull: true);

                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(accessDialogType, "DoWindowContents", new[] { typeof(Rect) }),
                        typeof(AuditMoreDoorVariants),
                        prefix: nameof(PreAccessDialogDoWindowContents),
                        postfix: nameof(PostAccessDialogDoWindowContents),
                        finalizer: nameof(FinClearAccessDialogDoor),
                        label: "MoreDoorVariants Dialog_SpaceshipDoorAccess"))
                        count++;

                    if (AuditTrack2UiColUtil.Patch(setColonistAllowedMethod, typeof(AuditMoreDoorVariants),
                        prefix: nameof(PreSetColonistAllowed), label: "MoreDoorVariants SetColonistAllowed"))
                        count++;
                }

                AuditTrack2UiColUtil.Ok("MoreDoorVariants", $"synced RequestRepair, SetBarrierColor, and Dialog_SpaceshipDoorAccess ({count} hooks)");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("MoreDoorVariants", "init", e);
            }
        }

        private static void PreAccessDialogDoWindowContents(object __instance, out AccessFlagsSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            var door = dialogDoorField?.GetValue(__instance) as Thing;
            var access = door == null ? null : doorAccessProp?.GetValue(door);
            if (door == null || access == null)
                return;

            currentAccessDialogDoor = door;
            __state = new AccessFlagsSnapshot
            {
                Valid = true,
                Door = door,
                Access = access,
                Visitors = (bool)allowVisitorsField.GetValue(access),
                Prisoners = (bool)allowPrisonersField.GetValue(access),
                Slaves = (bool)allowSlavesField.GetValue(access),
                Animals = (bool)allowAnimalsField.GetValue(access),
                Mechanoids = (bool)allowMechsField.GetValue(access)
            };
        }

        private static void PostAccessDialogDoWindowContents(AccessFlagsSnapshot __state)
        {
            if (!__state.Valid)
                return;
            var a = __state.Access;
            bool v = (bool)allowVisitorsField.GetValue(a);
            bool p = (bool)allowPrisonersField.GetValue(a);
            bool s = (bool)allowSlavesField.GetValue(a);
            bool an = (bool)allowAnimalsField.GetValue(a);
            bool m = (bool)allowMechsField.GetValue(a);

            if (v != __state.Visitors || p != __state.Prisoners || s != __state.Slaves || an != __state.Animals || m != __state.Mechanoids)
            {
                allowVisitorsField.SetValue(a, __state.Visitors);
                allowPrisonersField.SetValue(a, __state.Prisoners);
                allowSlavesField.SetValue(a, __state.Slaves);
                allowAnimalsField.SetValue(a, __state.Animals);
                allowMechsField.SetValue(a, __state.Mechanoids);
                SyncSetAccessFlags(__state.Door, v, p, s, an, m);
            }
        }

        private static Exception FinClearAccessDialogDoor(Exception __exception)
        {
            currentAccessDialogDoor = null;
            return __exception;
        }

        private static bool PreSetColonistAllowed(Pawn pawn, bool allowed)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || currentAccessDialogDoor == null)
                return true;
            if (pawn != null)
                SyncSetColonistAllowed(currentAccessDialogDoor, pawn, allowed);
            return false;
        }

        private static void SyncSetAccessFlags(Thing door, bool visitors, bool prisoners, bool slaves, bool animals, bool mechs)
        {
            var access = door == null ? null : doorAccessProp?.GetValue(door);
            if (access == null)
                return;
            allowVisitorsField.SetValue(access, visitors);
            allowPrisonersField.SetValue(access, prisoners);
            allowSlavesField.SetValue(access, slaves);
            allowAnimalsField.SetValue(access, animals);
            allowMechsField.SetValue(access, mechs);
            notifyAccessChangedMethod?.Invoke(door, null);
        }

        private static void SyncSetColonistAllowed(Thing door, Pawn pawn, bool allowed)
        {
            var access = door == null ? null : doorAccessProp?.GetValue(door);
            if (access == null || pawn == null)
                return;
            setColonistAllowedMethod?.Invoke(access, new object[] { pawn, allowed });
            notifyAccessChangedMethod?.Invoke(door, null);
        }
    }

    // =========================================================================
    // 20b. gabrieel1482.skipdoormenu (SkipdoorMenu.dll)
    // =========================================================================
    [MpCompatFor("gabrieel1482.skipdoormenu")]
    internal class AuditSkipdoorMenu
    {
        private static Type launcherType;
        private static FieldInfo destinationField;
        private static MethodInfo initiateMethod;

        public AuditSkipdoorMenu(ModContentPack mod)
        {
            try
            {
                launcherType = AccessTools.TypeByName("SkipdoorMenu.CompSkipdoorLauncher");
                if (launcherType == null)
                {
                    AuditTrack2UiColUtil.Warn("SkipdoorMenu", "CompSkipdoorLauncher not found");
                    return;
                }

                destinationField = AccessTools.Field(launcherType, "destination");
                initiateMethod = AccessTools.Method(launcherType, "InitiateTransportTo",
                    new[] { typeof(Thing), typeof(List<TransferableOneWay>), typeof(List<Pawn>) });

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditSkipdoorMenu), nameof(SyncInitiateTransport)),
                    "SkipdoorMenu SyncInitiateTransport", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditSkipdoorMenu), nameof(SyncCancelTransport)),
                    "SkipdoorMenu SyncCancelTransport", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(initiateMethod, typeof(AuditSkipdoorMenu),
                    prefix: nameof(PreInitiateTransportTo), label: "SkipdoorMenu InitiateTransportTo");
                AuditTrack2UiColUtil.Patch(AccessTools.Method(launcherType, "CompGetGizmosExtra"),
                    typeof(AuditSkipdoorMenu), postfix: nameof(PostCompGetGizmosExtra), label: "SkipdoorMenu CompGetGizmosExtra");

                AuditTrack2UiColUtil.Ok("SkipdoorMenu", "synced InitiateTransportTo and CancelTransport gizmo");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("SkipdoorMenu", "init", e);
            }
        }

        private static ThingComp GetLauncherComp(Thing source)
        {
            if (source is not ThingWithComps twc || launcherType == null)
                return null;
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (launcherType.IsInstanceOfType(comps[i]))
                    return comps[i];
            }
            return null;
        }

        private static bool PreInitiateTransportTo(ThingComp __instance, Thing dest, List<TransferableOneWay> transferables, List<Pawn> pawns)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__instance?.parent == null || dest == null || transferables == null)
                return false;

            var allThings = new List<Thing>();
            var groupSizes = new List<int>();
            var groupCounts = new List<int>();
            for (int i = 0; i < transferables.Count; i++)
            {
                var tr = transferables[i];
                if (tr != null && tr.CountToTransfer > 0 && tr.HasAnyThing && tr.things != null && tr.things.Count > 0)
                {
                    int added = 0;
                    for (int j = 0; j < tr.things.Count; j++)
                    {
                        if (tr.things[j] != null)
                        {
                            allThings.Add(tr.things[j]);
                            added++;
                        }
                    }
                    if (added > 0)
                    {
                        groupSizes.Add(added);
                        groupCounts.Add(tr.CountToTransfer);
                    }
                }
            }

            SyncInitiateTransport(__instance.parent, dest, allThings, groupSizes, groupCounts, pawns ?? new List<Pawn>());
            return false;
        }

        private static void SyncInitiateTransport(Thing source, Thing dest, List<Thing> allThings, List<int> groupSizes, List<int> groupCounts, List<Pawn> pawns)
        {
            var launcher = GetLauncherComp(source);
            var transporter = source?.TryGetComp<CompTransporter>();
            if (launcher == null || transporter == null || dest == null || !source.Spawned || source.Map == null)
                return;

            var rebuilt = new List<TransferableOneWay>(groupSizes.Count);
            int cursor = 0;
            for (int g = 0; g < groupSizes.Count && g < groupCounts.Count; g++)
            {
                int sz = groupSizes[g];
                var tr = new TransferableOneWay();
                for (int k = 0; k < sz && cursor < allThings.Count; k++, cursor++)
                {
                    if (allThings[cursor] != null && !allThings[cursor].Destroyed)
                        tr.things.Add(allThings[cursor]);
                }
                if (tr.things.Count > 0)
                {
                    tr.AdjustTo(Mathf.Min(groupCounts[g], tr.GetMaximumToTransfer()));
                    if (tr.CountToTransfer > 0)
                        rebuilt.Add(tr);
                }
            }

            initiateMethod?.Invoke(launcher, new object[] { dest, rebuilt, pawns ?? new List<Pawn>() });
        }

        private static IEnumerable<Gizmo> PostCompGetGizmosExtra(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            string cancelLabel = null;
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command_Action cmd && __instance?.parent != null)
                {
                    cancelLabel ??= "SkipdoorMenu_CancelTransport".Translate();
                    if (cmd.defaultLabel == cancelLabel)
                    {
                        var sourceThing = __instance.parent;
                        cmd.action = () => SyncCancelTransport(sourceThing);
                    }
                }
                yield return g;
            }
        }

        private static void SyncCancelTransport(Thing source)
        {
            var launcher = GetLauncherComp(source);
            var transporter = source?.TryGetComp<CompTransporter>();
            transporter?.CancelLoad();
            if (launcher != null)
                destinationField?.SetValue(launcher, null);
        }
    }

    // =========================================================================
    // 20c. lambdateneleven.unsmoothsurface (LambdaTenEleven.UnsmoothSurface.dll)
    // =========================================================================
    [MpCompatFor("lambdateneleven.unsmoothsurface")]
    internal class AuditUnsmoothSurface
    {
        private static MethodInfo tryUnsmoothMethod;

        public AuditUnsmoothSurface(ModContentPack mod)
        {
            try
            {
                var compType = AccessTools.TypeByName("LambdaTenEleven.UnsmoothSurface.CompUnsmoothWallGizmo");
                var utilType = AccessTools.TypeByName("LambdaTenEleven.UnsmoothSurface.UnsmoothUtility");
                if (compType == null)
                {
                    AuditTrack2UiColUtil.Warn("UnsmoothSurface", "CompUnsmoothWallGizmo not found");
                    return;
                }

                tryUnsmoothMethod = utilType == null ? null : AccessTools.Method(utilType, "TryUnsmooth", new[] { typeof(IntVec3), typeof(Map) });

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditUnsmoothSurface), nameof(SyncUnsmoothWall)),
                    "UnsmoothSurface SyncUnsmoothWall", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(AccessTools.Method(compType, "CompGetGizmosExtra"),
                    typeof(AuditUnsmoothSurface), postfix: nameof(PostCompGetGizmosExtra),
                    label: "UnsmoothSurface CompGetGizmosExtra");

                AuditTrack2UiColUtil.Ok("UnsmoothSurface", "synced CompUnsmoothWallGizmo designate/cancel gizmos");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("UnsmoothSurface", "init", e);
            }
        }

        private static IEnumerable<Gizmo> PostCompGetGizmosExtra(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command_Action cmd && __instance?.parent != null)
                {
                    var wall = __instance.parent;
                    bool isCancel = string.Equals(cmd.tutorTag, "Cancel", StringComparison.Ordinal);
                    cmd.action = () => SyncUnsmoothWall(wall, isCancel, !isCancel && DebugSettings.godMode && MP.IsHosting);
                }
                yield return g;
            }
        }

        private static void SyncUnsmoothWall(Thing wall, bool cancel, bool instantGodMode)
        {
            if (wall == null || !wall.Spawned || wall.Map == null)
                return;
            var desDef = DefDatabase<DesignationDef>.GetNamedSilentFail("UnsmoothSurfaceDes");
            if (desDef == null)
                return;

            var map = wall.Map;
            var pos = wall.Position;
            var existing = map.designationManager.DesignationAt(pos, desDef);

            if (cancel)
            {
                if (existing != null)
                    map.designationManager.RemoveDesignation(existing);
                return;
            }

            if (instantGodMode && tryUnsmoothMethod != null)
            {
                tryUnsmoothMethod.Invoke(null, new object[] { pos, map });
                var after = map.designationManager.DesignationAt(pos, desDef);
                if (after != null)
                    map.designationManager.RemoveDesignation(after);
            }
            else if (existing == null)
            {
                map.designationManager.AddDesignation(new Designation(pos, desDef));
            }
        }
    }

    // =========================================================================
    // 20d. eeg.moxasf (MedievalOverhaulAdaptiveStorage.dll - CompCorpsePile)
    // =========================================================================
    [MpCompatFor("eeg.moxasf")]
    internal class AuditMoXAsfCorpsePile
    {
        private static PropertyInfo designatedProp;

        public AuditMoXAsfCorpsePile(ModContentPack mod)
        {
            try
            {
                var compType = AccessTools.TypeByName("MedievalOverhaulAdaptiveStorage.CompCorpsePile");
                if (compType == null)
                {
                    AuditTrack2UiColUtil.Warn("MOxASF", "CompCorpsePile not found");
                    return;
                }

                designatedProp = AccessTools.Property(compType, "Designated");

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditMoXAsfCorpsePile), nameof(SyncSetBurnCorpsePile)),
                    "MOxASF SyncSetBurnCorpsePile", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(AccessTools.Method(compType, "CompGetGizmosExtra"),
                    typeof(AuditMoXAsfCorpsePile), postfix: nameof(PostCompGetGizmosExtra),
                    label: "MOxASF CompCorpsePile.CompGetGizmosExtra");

                AuditTrack2UiColUtil.Ok("MOxASF", "synced CompCorpsePile burn/cancel designation gizmos");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("MOxASF", "init", e);
            }
        }

        private static IEnumerable<Gizmo> PostCompGetGizmosExtra(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command_Action cmd && __instance?.parent != null)
                {
                    var pile = __instance.parent;
                    bool currentlyDesignated = designatedProp != null && (bool)designatedProp.GetValue(__instance);
                    bool targetDesignate = !currentlyDesignated;
                    cmd.action = () => SyncSetBurnCorpsePile(pile, targetDesignate);
                }
                yield return g;
            }
        }

        private static void SyncSetBurnCorpsePile(Thing pile, bool designate)
        {
            if (pile == null || !pile.Spawned || pile.Map == null)
                return;
            var desDef = DefDatabase<DesignationDef>.GetNamedSilentFail("EEG_BurnCorpsePile");
            if (desDef == null)
                return;

            if (designate)
            {
                if (pile.Map.designationManager.DesignationOn(pile, desDef) == null)
                    pile.Map.designationManager.AddDesignation(new Designation(pile, desDef));
            }
            else
            {
                pile.Map.designationManager.TryRemoveDesignationOn(pile, desDef);
            }
        }
    }

    // =========================================================================
    // 20e. luved.animaltraits (AnimalTraits.dll)
    // =========================================================================
    [MpCompatFor("luved.animaltraits")]
    internal class AuditAnimalTraits
    {
        private const string LockedSettingsBanner =
            "Animal Traits settings are locked during Multiplayer to prevent desyncs. Edit them from the Main Menu with matching configs.";

        private static PropertyInfo currentCompProp;
        private static MethodInfo setCullMethod;
        private static MethodInfo setSpareMethod;
        private static MethodInfo reloadAllMethod;
        private static MethodInfo rebuildTraitCacheMethod;
        private static MethodInfo removeAllMethod;
        private static PropertyInfo settingsProp;
        private static MethodInfo getTraitWeightMethod;
        private static MethodInfo getTraitNotifyTypeMethod;

        private static FieldInfo bodySizeStatField;
        private static StatDef cachedBodySizeStat;
        private static bool bodySizeStatResolved;
        private static bool bodySizeFastPath;
        private static MethodInfo bodySizeClearCacheMethod;

        private static FieldInfo pendingNewbornsField;
        private static MethodInfo getTraitHediffsMethod;
        private static MethodInfo getTraitWeightsMethod;
        private static Type animalTraitExtType;
        private static FieldInfo extDefaultWeightField;

        private static MethodInfo animalTraitsColClearMethod;
        private static FieldInfo cachedSpareTraitsField;
        private static FieldInfo cachedCullTraitsField;
        private static FieldInfo lastSpareCacheTickField;
        private static FieldInfo cachedYieldFactorField;
        private static FieldInfo shouldApplyBonusField;

        private static FieldInfo useLocalIdsOverrideField;
        private static readonly HashSet<int> localNotifiedPawns = new HashSet<int>();

        public AuditAnimalTraits(ModContentPack mod)
        {
            try
            {
                var compType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitsGameComponent");
                if (compType == null)
                {
                    AuditTrack2UiColUtil.Warn("AnimalTraits", "AnimalTraitsGameComponent not found");
                    return;
                }

                currentCompProp = AccessTools.Property(compType, "Current");
                setCullMethod = AccessTools.Method(compType, "SetCullTraits", new[] { typeof(List<string>) });
                setSpareMethod = AccessTools.Method(compType, "SetSpareTraits", new[] { typeof(List<string>) });
                reloadAllMethod = AccessTools.Method(compType, "ReloadAllAnimalTraits", Type.EmptyTypes);
                rebuildTraitCacheMethod = AccessTools.Method(compType, "RebuildTraitCache", Type.EmptyTypes);

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditAnimalTraits), nameof(SyncSetCullTraits)),
                    "AnimalTraits SyncSetCullTraits", cancelIfAnyArgNull: true);
                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditAnimalTraits), nameof(SyncSetSpareTraits)),
                    "AnimalTraits SyncSetSpareTraits", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(setCullMethod, typeof(AuditAnimalTraits),
                    prefix: nameof(PreSetCullTraits), label: "AnimalTraits SetCullTraits");
                AuditTrack2UiColUtil.Patch(setSpareMethod, typeof(AuditAnimalTraits),
                    prefix: nameof(PreSetSpareTraits), label: "AnimalTraits SetSpareTraits");

                // Host-only sync for in-game debug trait-reset buttons in Mod Settings.
                if (reloadAllMethod != null)
                {
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditAnimalTraits), nameof(SyncReloadAllAnimalTraits)),
                        "AnimalTraits SyncReloadAllAnimalTraits", hostOnly: true);
                    AuditTrack2UiColUtil.Patch(reloadAllMethod, typeof(AuditAnimalTraits),
                        prefix: nameof(PreReloadAllAnimalTraits), label: "AnimalTraits ReloadAllAnimalTraits");
                }

                var initType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitsModInitializer");
                var settingsType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitsSettings");
                settingsProp = initType == null ? null : AccessTools.Property(initType, "Settings");
                removeAllMethod = settingsType == null ? null : AccessTools.Method(settingsType, "RemoveAllAnimalTraits", Type.EmptyTypes);
                getTraitWeightMethod = settingsType == null ? null : AccessTools.Method(settingsType, "GetTraitWeight", new[] { typeof(string), typeof(int) });
                getTraitNotifyTypeMethod = settingsType == null ? null : AccessTools.Method(settingsType, "GetTraitNotificationType", new[] { typeof(string) });

                if (settingsProp != null && removeAllMethod != null)
                {
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditAnimalTraits), nameof(SyncRemoveAllAnimalTraits)),
                        "AnimalTraits SyncRemoveAllAnimalTraits", hostOnly: true);
                    AuditTrack2UiColUtil.Patch(removeAllMethod, typeof(AuditAnimalTraits),
                        prefix: nameof(PreRemoveAllAnimalTraits), label: "AnimalTraits RemoveAllAnimalTraits");
                }

                // Defect 1: Lock Mod Settings and live DefDatabase mutations during Multiplayer.
                int settingsLocks = 0;
                if (initType != null)
                {
                    var doSettings = AccessTools.Method(initType, "DoSettingsWindowContents", new[] { typeof(Rect) });
                    if (AuditTrack2UiColUtil.Patch(doSettings, typeof(AuditAnimalTraits),
                        prefix: nameof(PreDoSettingsWindowContents), label: "AnimalTraits DoSettingsWindowContents"))
                        settingsLocks++;
                }
                if (settingsType != null)
                {
                    var resetAllConfigs = AccessTools.Method(settingsType, "ResetAllTraitConfigurations", Type.EmptyTypes);
                    if (AuditTrack2UiColUtil.Patch(resetAllConfigs, typeof(AuditAnimalTraits),
                        prefix: nameof(BlockInMultiplayer), label: "AnimalTraits ResetAllTraitConfigurations"))
                        settingsLocks++;

                    var resetDefault = AccessTools.Method(settingsType, "ResetSettingsToDefault", Type.EmptyTypes);
                    if (AuditTrack2UiColUtil.Patch(resetDefault, typeof(AuditAnimalTraits),
                        prefix: nameof(BlockInMultiplayer), label: "AnimalTraits ResetSettingsToDefault"))
                        settingsLocks++;
                }
                var editorType = AccessTools.TypeByName("AnimalTraitExtension.Window_TraitEditor");
                if (editorType != null)
                {
                    var applyToDef = AccessTools.Method(editorType, "ApplyChangesToDef", Type.EmptyTypes);
                    if (AuditTrack2UiColUtil.Patch(applyToDef, typeof(AuditAnimalTraits),
                        prefix: nameof(BlockInMultiplayer), label: "AnimalTraits Window_TraitEditor.ApplyChangesToDef"))
                        settingsLocks++;

                    var resetEditor = AccessTools.Method(editorType, "ResetToDefaults", Type.EmptyTypes);
                    if (AuditTrack2UiColUtil.Patch(resetEditor, typeof(AuditAnimalTraits),
                        prefix: nameof(BlockInMultiplayer), label: "AnimalTraits Window_TraitEditor.ResetToDefaults"))
                        settingsLocks++;
                }

                // Defect 2: Keep AnimalTraitNotifications strictly local-only in MP (never mutate
                // saved traitNotifiedPawns, UniqueIDsManager, Find.Archive, or LetterStack from local settings).
                bool notifyFixed = false;
                var uniqueIdsPatchType = AccessTools.TypeByName("Multiplayer.Client.Patches.UniqueIdsPatch");
                useLocalIdsOverrideField = uniqueIdsPatchType == null ? null : AccessTools.Field(uniqueIdsPatchType, "useLocalIdsOverride");
                var notifyType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitNotifications");
                if (notifyType != null)
                {
                    var notifyMethod = AccessTools.Method(notifyType, "NotifyIfNeeded", new[] { typeof(Pawn), typeof(bool) });
                    notifyFixed = AuditTrack2UiColUtil.Patch(notifyMethod, typeof(AuditAnimalTraits),
                        prefix: nameof(PreNotifyIfNeeded), label: "AnimalTraits AnimalTraitNotifications.NotifyIfNeeded");
                }

                // Defect 3: Prevent Patch_AutoSlaughter_Cull.Postfix from mutating AutoSlaughterManager's
                // cached backing list during MP.InInterface UI reads.
                bool cullUiFixed = false;
                var cullPatchType = AccessTools.TypeByName("AnimalTraitExtension.Patch_AutoSlaughter_Cull");
                if (cullPatchType != null)
                {
                    var cullPostfix = AccessTools.Method(cullPatchType, "Postfix",
                        new[] { typeof(AutoSlaughterManager), typeof(List<Pawn>).MakeByRefType() });
                    cullUiFixed = AuditTrack2UiColUtil.Patch(cullPostfix, typeof(AuditAnimalTraits),
                        prefix: nameof(PreAutoSlaughterCullPostfix), label: "AnimalTraits Patch_AutoSlaughter_Cull.Postfix");
                }

                // Fix Patch_BodySize static 300-tick TicksGame cache desync (Desync #2 / 48811) with
                // a deterministic, fast, zero-reentrancy hediff calculation (Defect 4).
                bool bodySizeFixed = false;
                var patchBodySizeType = AccessTools.TypeByName("AnimalTraitExtension.Patch_BodySize");
                var statDefOfType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitStatDefOf");
                if (patchBodySizeType != null && statDefOfType != null)
                {
                    bodySizeStatField = AccessTools.Field(statDefOfType, "AnimalTraitsSystemBodySizeFactor");
                    bodySizeClearCacheMethod = AccessTools.Method(patchBodySizeType, "ClearCache", Type.EmptyTypes);
                    var bodySizePostfix = AccessTools.Method(patchBodySizeType, "Postfix",
                        new[] { typeof(Pawn), typeof(float).MakeByRefType() });
                    if (bodySizeStatField != null && bodySizePostfix != null)
                    {
                        bodySizeFixed = AuditTrack2UiColUtil.Patch(bodySizePostfix, typeof(AuditAnimalTraits),
                            prefix: nameof(PreBodySizePostfix), label: "AnimalTraits Patch_BodySize.Postfix");
                    }
                    else
                    {
                        AuditTrack2UiColUtil.Warn("AnimalTraits", "Patch_BodySize.Postfix or AnimalTraitsSystemBodySizeFactor not found");
                    }
                }
                else
                {
                    AuditTrack2UiColUtil.Warn("AnimalTraits", "Patch_BodySize or AnimalTraitStatDefOf type not found");
                }

                // Register static cache clears + TraitWeights sync across ClearAllMapsAndWorld / LoadGame / InitNewGame.
                var assignType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitAssignmentSystem");
                if (assignType != null)
                {
                    pendingNewbornsField = AccessTools.Field(assignType, "PendingNewborns");
                    getTraitHediffsMethod = AccessTools.Method(assignType, "GetTraitHediffs", Type.EmptyTypes);
                    getTraitWeightsMethod = AccessTools.Method(assignType, "GetTraitWeights", Type.EmptyTypes);
                }
                animalTraitExtType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitExtension");
                extDefaultWeightField = animalTraitExtType == null ? null : AccessTools.Field(animalTraitExtType, "defaultWeight");

                var colTraitsType = AccessTools.TypeByName("AnimalTraitExtension.PawnColumnWorker_AnimalTraits");
                animalTraitsColClearMethod = colTraitsType == null ? null : AccessTools.Method(colTraitsType, "ClearAllCache", Type.EmptyTypes);

                var colSpareType = AccessTools.TypeByName("AnimalTraitExtension.PawnColumnWorker_SpareTraits");
                if (colSpareType != null)
                {
                    cachedSpareTraitsField = AccessTools.Field(colSpareType, "cachedSpareTraits");
                    cachedCullTraitsField = AccessTools.Field(colSpareType, "cachedCullTraits");
                    lastSpareCacheTickField = AccessTools.Field(colSpareType, "lastCacheUpdateTick");
                }

                var gatherYieldType = AccessTools.TypeByName("AnimalTraitExtension.Patch_GatherYield");
                if (gatherYieldType != null)
                {
                    cachedYieldFactorField = AccessTools.Field(gatherYieldType, "cachedYieldFactor");
                    shouldApplyBonusField = AccessTools.Field(gatherYieldType, "shouldApplyBonus");
                }

                Track2SMF.RegisterReset(ClearStaticCaches);

                AuditTrack2UiColUtil.Ok("AnimalTraits",
                    $"synced SetCull/SetSpare/Reload/Remove, bodySizeBypass={bodySizeFixed}, notifyLocal={notifyFixed}, cullUiClone={cullUiFixed}, settingsLocks={settingsLocks}, static cache resets registered");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("AnimalTraits", "init", e);
            }
        }

        private static bool PreDoSettingsWindowContents(Rect inRect)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var prevFont = Text.Font;
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(inRect.x, inRect.y + 8f, inRect.width, 96f), LockedSettingsBanner);
            Text.Font = prevFont;
            return false;
        }

        private static bool BlockInMultiplayer()
        {
            return !MP.IsInMultiplayer;
        }

        private static void PreAutoSlaughterCullPostfix(AutoSlaughterManager __0, ref List<Pawn> __1)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __1 == null)
                return;
            __1 = new List<Pawn>(__1);
        }

        private static bool PreNotifyIfNeeded(Pawn __0, bool __1)
        {
            if (!MP.IsInMultiplayer)
                return true;

            try
            {
                if (__0 == null || __0.RaceProps == null || !__0.RaceProps.Animal)
                    return false;
                if (__0.Faction != MP.RealPlayerFaction)
                    return false;
                if (Find.UniqueIDsManager == null || useLocalIdsOverrideField == null)
                    return false;
                if (localNotifiedPawns.Contains(__0.thingIDNumber))
                    return false;

                var settings = settingsProp?.GetValue(null);
                if (settings == null || getTraitNotifyTypeMethod == null)
                    return false;

                var hediffs = __0.health?.hediffSet?.hediffs;
                if (hediffs == null)
                    return false;

                List<string> notifyLabels = null;
                for (int i = 0; i < hediffs.Count; i++)
                {
                    var h = hediffs[i];
                    var defName = h?.def?.defName;
                    if (defName == null || !defName.StartsWith("AnimalTrait_", StringComparison.Ordinal) || defName == "AnimalTrait_Common")
                        continue;

                    int notifyType = Convert.ToInt32(getTraitNotifyTypeMethod.Invoke(settings, new object[] { defName }));
                    if (notifyType == 0)
                        continue;

                    if (notifyLabels == null)
                        notifyLabels = new List<string>();
                    string label = h.def.label != null ? h.def.label.CapitalizeFirst() : defName;
                    notifyLabels.Add(label);
                }

                if (notifyLabels == null || notifyLabels.Count == 0)
                    return false;

                localNotifiedPawns.Add(__0.thingIDNumber);

                // Route both Message and Letter preferences through local-ID non-historical Messages.Message
                // so neither UniqueIDsManager, Find.Archive, LetterStack, nor ReceiveLetterPause can diverge.
                string key = __1 ? "AnimalTraits_NotifyMessageBorn" : "AnimalTraits_NotifyMessageAcquired";
                string text = key.Translate(__0.LabelShortCap, notifyLabels.ToCommaList());
                bool prevLocalIds = (bool)useLocalIdsOverrideField.GetValue(null);
                useLocalIdsOverrideField.SetValue(null, true);
                try
                {
                    Messages.Message(text, __0, MessageTypeDefOf.PositiveEvent, historical: false);
                }
                finally
                {
                    useLocalIdsOverrideField.SetValue(null, prevLocalIds);
                }
            }
            catch
            {
            }
            return false;
        }

        private static StatDef ResolveBodySizeStat()
        {
            if (bodySizeStatResolved)
                return cachedBodySizeStat;

            if (bodySizeStatField == null)
                return null;

            var stat = bodySizeStatField.GetValue(null) as StatDef;
            if (stat == null)
                return null;

            cachedBodySizeStat = stat;
            bodySizeStatResolved = true;

            bool fast = (stat.workerClass == null || stat.workerClass == typeof(StatWorker))
                && (stat.parts == null || stat.parts.Count == 0)
                && stat.postProcessCurve == null
                && (stat.postProcessStatFactors == null || stat.postProcessStatFactors.Count == 0)
                && (stat.skillNeedOffsets == null || stat.skillNeedOffsets.Count == 0)
                && (stat.skillNeedFactors == null || stat.skillNeedFactors.Count == 0)
                && (stat.capacityOffsets == null || stat.capacityOffsets.Count == 0)
                && (stat.capacityFactors == null || stat.capacityFactors.Count == 0)
                && (stat.statFactors == null || stat.statFactors.Count == 0)
                && stat.noSkillOffset == 0f
                && stat.noSkillFactor == 1f;

            if (fast)
            {
                var thingDefs = DefDatabase<ThingDef>.AllDefsListForReading;
                for (int i = 0; i < thingDefs.Count; i++)
                {
                    var td = thingDefs[i];
                    var bases = td?.statBases;
                    if (bases == null) continue;
                    for (int j = 0; j < bases.Count; j++)
                    {
                        if (bases[j]?.stat == stat)
                        {
                            fast = false;
                            break;
                        }
                    }
                    if (!fast) break;
                }
            }

            bodySizeFastPath = fast;
            return stat;
        }

        private static bool PreBodySizePostfix(Pawn __0, ref float __1)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (__0 == null || __0.RaceProps == null || !__0.RaceProps.Animal)
                return false;

            var hediffs = __0.health?.hediffSet?.hediffs;
            if (hediffs == null)
                return false;

            var stat = ResolveBodySizeStat();
            if (stat == null)
                return false;

            try
            {
                float factor;
                if (bodySizeFastPath)
                {
                    factor = stat.defaultBaseValue;
                    int count = hediffs.Count;
                    for (int i = 0; i < count; i++)
                    {
                        var h = hediffs[i];
                        var stage = h?.CurStage;
                        if (stage != null && stage.statOffsets != null)
                            factor += HediffStatsUtility.GetStatOffsetForSeverity(stat, stage, __0, h.Severity);
                    }
                    for (int i = 0; i < count; i++)
                    {
                        var h = hediffs[i];
                        var stage = h?.CurStage;
                        if (stage != null && stage.statFactors != null)
                            factor *= HediffStatsUtility.GetStatFactorForSeverity(stat, stage, __0, h.Severity);
                    }
                    if (Find.Scenario != null)
                        factor *= Find.Scenario.GetStatFactor(stat);
                    factor = Mathf.Clamp(factor, stat.minValue, stat.maxValue);
                }
                else
                {
                    factor = stat.Worker.GetValue(StatRequest.For(__0), true);
                }

                if (Math.Abs(factor - 1f) > 0.001f)
                    __1 *= factor;
            }
            catch
            {
            }
            return false;
        }

        private static void ClearStaticCaches()
        {
            localNotifiedPawns.Clear();
            try { bodySizeClearCacheMethod?.Invoke(null, null); } catch { }
            Track2SMF.ClearFieldCollection(pendingNewbornsField);
            try { animalTraitsColClearMethod?.Invoke(null, null); } catch { }
            Track2SMF.ClearFieldCollection(cachedSpareTraitsField);
            Track2SMF.ClearFieldCollection(cachedCullTraitsField);
            try { lastSpareCacheTickField?.SetValue(null, -999); } catch { }
            try { cachedYieldFactorField?.SetValue(null, 1f); } catch { }
            try { shouldApplyBonusField?.SetValue(null, false); } catch { }
            RefreshTraitWeightsFromSettings();
        }

        private static void RefreshTraitWeightsFromSettings()
        {
            try
            {
                var settings = settingsProp?.GetValue(null);
                if (settings == null || getTraitWeightMethod == null || getTraitHediffsMethod == null || getTraitWeightsMethod == null)
                    return;

                var hediffs = getTraitHediffsMethod.Invoke(null, null) as List<HediffDef>;
                var weights = getTraitWeightsMethod.Invoke(null, null) as List<int>;
                if (hediffs == null || weights == null || hediffs.Count == 0 || hediffs.Count != weights.Count)
                    return;

                for (int i = 0; i < hediffs.Count; i++)
                {
                    var def = hediffs[i];
                    if (def == null) continue;
                    int defaultWeight = 10;
                    if (animalTraitExtType != null && extDefaultWeightField != null && def.modExtensions != null)
                    {
                        for (int j = 0; j < def.modExtensions.Count; j++)
                        {
                            var ext = def.modExtensions[j];
                            if (ext != null && animalTraitExtType.IsInstanceOfType(ext))
                            {
                                defaultWeight = (int)extDefaultWeightField.GetValue(ext);
                                break;
                            }
                        }
                    }
                    weights[i] = (int)getTraitWeightMethod.Invoke(settings, new object[] { def.defName, defaultWeight });
                }
            }
            catch
            {
            }
        }

        private static void NotifyAutoSlaughterAndRefreshUi()
        {
            try
            {
                var comp = currentCompProp?.GetValue(null);
                if (comp != null)
                    rebuildTraitCacheMethod?.Invoke(comp, null);
            }
            catch { }

            try
            {
                if (Find.Maps != null)
                {
                    for (int i = 0; i < Find.Maps.Count; i++)
                        Find.Maps[i]?.autoSlaughterManager?.Notify_ConfigChanged();
                }
            }
            catch { }

            try { animalTraitsColClearMethod?.Invoke(null, null); } catch { }
            try { lastSpareCacheTickField?.SetValue(null, -999); } catch { }
        }

        private static bool PreSetCullTraits(List<string> traits)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            SyncSetCullTraits(traits ?? new List<string>());
            return false;
        }

        private static bool PreSetSpareTraits(List<string> traits)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            SyncSetSpareTraits(traits ?? new List<string>());
            return false;
        }

        private static void SyncSetCullTraits(List<string> traits)
        {
            var comp = currentCompProp?.GetValue(null);
            if (comp != null)
                setCullMethod?.Invoke(comp, new object[] { traits });
            try { lastSpareCacheTickField?.SetValue(null, -999); } catch { }
        }

        private static void SyncSetSpareTraits(List<string> traits)
        {
            var comp = currentCompProp?.GetValue(null);
            if (comp != null)
                setSpareMethod?.Invoke(comp, new object[] { traits });
            try { lastSpareCacheTickField?.SetValue(null, -999); } catch { }
        }

        private static bool PreReloadAllAnimalTraits()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            SyncReloadAllAnimalTraits();
            return false;
        }

        private static void SyncReloadAllAnimalTraits()
        {
            reloadAllMethod?.Invoke(null, null);
            NotifyAutoSlaughterAndRefreshUi();
        }

        private static bool PreRemoveAllAnimalTraits()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            SyncRemoveAllAnimalTraits();
            return false;
        }

        private static void SyncRemoveAllAnimalTraits()
        {
            var settings = settingsProp?.GetValue(null);
            if (settings != null)
                removeAllMethod?.Invoke(settings, null);
            NotifyAutoSlaughterAndRefreshUi();
        }
    }

    // =========================================================================
    // 20f. siacatty.takedrugstogether (TakeDrugsTogether.dll)
    // =========================================================================
    [MpCompatFor("siacatty.takedrugstogether")]
    internal class AuditTakeDrugsTogether
    {
        private static MethodInfo tryDropOneMethod;

        public AuditTakeDrugsTogether(ModContentPack mod)
        {
            try
            {
                var execType = AccessTools.TypeByName("TakeDrugsTogether.BatchIngestExecutor");
                tryDropOneMethod = execType == null ? null : AccessTools.Method(execType, "TryDropOneAndIngest");
                if (tryDropOneMethod == null)
                {
                    AuditTrack2UiColUtil.Warn("TakeDrugsTogether", "BatchIngestExecutor.TryDropOneAndIngest not found");
                    return;
                }

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditTakeDrugsTogether), nameof(SyncDropOneAndIngest)),
                    "TakeDrugsTogether SyncDropOneAndIngest", cancelIfAnyArgNull: true);

                AuditTrack2UiColUtil.Patch(tryDropOneMethod, typeof(AuditTakeDrugsTogether),
                    prefix: nameof(PreTryDropOneAndIngest), label: "TakeDrugsTogether TryDropOneAndIngest");

                AuditTrack2UiColUtil.Ok("TakeDrugsTogether", "synced BatchIngestExecutor.TryDropOneAndIngest");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("TakeDrugsTogether", "init", e);
            }
        }

        private static bool PreTryDropOneAndIngest(Pawn pawn, Thing source, out string whyNot, ref bool __result)
        {
            whyNot = null;
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (pawn == null || source == null || !pawn.Spawned || pawn.Map == null
                || pawn.inventory?.innerContainer == null || !pawn.inventory.innerContainer.Contains(source))
            {
                whyNot = "invalid drop source";
                __result = false;
                return false;
            }

            SyncDropOneAndIngest(pawn, source);
            __result = true;
            return false;
        }

        private static void SyncDropOneAndIngest(Pawn pawn, Thing source)
        {
            if (pawn == null || source == null || tryDropOneMethod == null)
                return;
            object[] args = { pawn, source, null };
            tryDropOneMethod.Invoke(null, args);
        }
    }

    // =========================================================================
    // 20g. odysseypatch.1trickpwnyta (OdysseyPatch.dll)
    // =========================================================================
    [MpCompatFor("odysseypatch.1trickpwnyta")]
    internal class AuditOdysseyPatch1TrickPwnyta
    {
        private static Type grabbableType;
        private static FieldInfo grabbableEnabledField;

        private static FieldInfo fishingClipboardField;
        private static FieldInfo fishingRepeatModeField;

        private static Type outfitStandType;
        private static FieldInfo outfitBodyTypeField;
        private static FieldInfo outfitBodyTypesListField;
        private static FieldInfo outfitTexCacheField;
        private static MethodInfo recacheGraphicsMethod;

        private static Type statueHeadgearType;
        private static FieldInfo statueShowHeadgearField;
        private static MethodInfo initFakePawnMethod;

        public AuditOdysseyPatch1TrickPwnyta(ModContentPack mod)
        {
            try
            {
                grabbableType = AccessTools.TypeByName("OdysseyPatch.ShuttleFood.Comp_GrabbableSupplies");
                var fishingPatchType = AccessTools.TypeByName("OdysseyPatch.FishingZoneCopy.Patch_Zone_Fishing");
                outfitStandType = AccessTools.TypeByName("OdysseyPatch.OutfitStandBodyType.Comp_OutfitStandBodyType");
                statueHeadgearType = AccessTools.TypeByName("OdysseyPatch.StatuesDontHaveHeadgear.Comp_StatueHeadgear");

                int patched = 0;

                // 1) Comp_GrabbableSupplies
                if (grabbableType != null)
                {
                    grabbableEnabledField = AccessTools.Field(grabbableType, "enabled");
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditOdysseyPatch1TrickPwnyta), nameof(SyncToggleGrabbableSupplies)),
                        "OdysseyPatch SyncToggleGrabbableSupplies", cancelIfAnyArgNull: true);
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(grabbableType, "CompGetGizmosExtra"),
                        typeof(AuditOdysseyPatch1TrickPwnyta), postfix: nameof(PostGrabbableGizmos),
                        label: "OdysseyPatch Comp_GrabbableSupplies"))
                        patched++;
                }

                // 2) Patch_Zone_Fishing Paste
                if (fishingPatchType != null)
                {
                    fishingClipboardField = AccessTools.Field(fishingPatchType, "clipboard");
                    fishingRepeatModeField = AccessTools.Field(typeof(Zone_Fishing), "repeatMode");
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditOdysseyPatch1TrickPwnyta), nameof(SyncPasteFishingZone)),
                        "OdysseyPatch SyncPasteFishingZone", cancelIfAnyArgNull: true);
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(fishingPatchType, "Postfix"),
                        typeof(AuditOdysseyPatch1TrickPwnyta), postfix: nameof(PostFishingZoneGizmos),
                        label: "OdysseyPatch Patch_Zone_Fishing"))
                        patched++;
                }

                // 3) Comp_OutfitStandBodyType
                if (outfitStandType != null)
                {
                    outfitBodyTypeField = AccessTools.Field(outfitStandType, "bodyType");
                    outfitBodyTypesListField = AccessTools.Field(outfitStandType, "bodyTypes");
                    outfitTexCacheField = AccessTools.Field(outfitStandType, "textureCache");
                    recacheGraphicsMethod = AccessTools.Method(typeof(Building_OutfitStand), "RecacheGraphics");
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditOdysseyPatch1TrickPwnyta), nameof(SyncSetOutfitStandBodyType)),
                        "OdysseyPatch SyncSetOutfitStandBodyType", cancelIfAnyArgNull: true);
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(outfitStandType, "CompGetGizmosExtra"),
                        typeof(AuditOdysseyPatch1TrickPwnyta), postfix: nameof(PostOutfitStandGizmos),
                        label: "OdysseyPatch Comp_OutfitStandBodyType"))
                        patched++;
                }

                // 4) Comp_StatueHeadgear
                if (statueHeadgearType != null)
                {
                    statueShowHeadgearField = AccessTools.Field(statueHeadgearType, "showHeadgear");
                    initFakePawnMethod = AccessTools.Method(typeof(CompStatue), "InitFakePawn");
                    AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditOdysseyPatch1TrickPwnyta), nameof(SyncToggleStatueHeadgear)),
                        "OdysseyPatch SyncToggleStatueHeadgear", cancelIfAnyArgNull: true);
                    if (AuditTrack2UiColUtil.Patch(AccessTools.Method(statueHeadgearType, "CompGetGizmosExtra"),
                        typeof(AuditOdysseyPatch1TrickPwnyta), postfix: nameof(PostStatueHeadgearGizmos),
                        label: "OdysseyPatch Comp_StatueHeadgear"))
                        patched++;
                }

                AuditTrack2UiColUtil.Ok("OdysseyPatch", $"synced Comp_GrabbableSupplies, FishingZone Paste, OutfitStandBodyType, and StatueHeadgear ({patched} patches)");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("OdysseyPatch", "init", e);
            }
        }

        private static ThingComp FindCompOfType(Thing thing, Type compType)
        {
            if (thing is not ThingWithComps twc || compType == null)
                return null;
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                if (compType.IsInstanceOfType(comps[i]))
                    return comps[i];
            }
            return null;
        }

        // --- 1. Comp_GrabbableSupplies ---
        private static IEnumerable<Gizmo> PostGrabbableGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command_Toggle toggle && __instance?.parent != null)
                {
                    var shuttle = __instance.parent;
                    toggle.toggleAction = () => SyncToggleGrabbableSupplies(shuttle);
                }
                yield return g;
            }
        }

        private static void SyncToggleGrabbableSupplies(Thing shuttle)
        {
            var comp = FindCompOfType(shuttle, grabbableType);
            if (comp == null || grabbableEnabledField == null)
                return;
            bool cur = (bool)grabbableEnabledField.GetValue(comp);
            grabbableEnabledField.SetValue(comp, !cur);
        }

        // --- 2. Patch_Zone_Fishing Paste ---
        // Target OdysseyPatch.FishingZoneCopy.Patch_Zone_Fishing.Postfix(IEnumerable<Gizmo> gizmos, Zone_Fishing __instance) is static; bind arg 1 via __1.
        private static IEnumerable<Gizmo> PostFishingZoneGizmos(IEnumerable<Gizmo> __result, Zone_Fishing __1)
        {
            string pasteLabel = null;
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command_Action cmd && __1 != null)
                {
                    pasteLabel ??= "CommandPasteZoneSettingsLabel".Translate();
                    if (cmd.defaultLabel == pasteLabel)
                    {
                        var targetZone = __1;
                        cmd.action = () =>
                        {
                            var clip = fishingClipboardField?.GetValue(null) as Zone_Fishing;
                            if (clip == null)
                                return;
                            SoundDefOf.Tick_Low.PlayOneShotOnCamera();
                            float targetPopPct = targetZone.targetPopulationPct;
                            if (clip.Map != null && Find.Maps.Contains(clip.Map) && clip.Cells != null && clip.Cells.Count > 0)
                            {
                                var clipBody = FishingUtility.GetWaterBody(clip.Cells[0], clip.Map);
                                var dstBody = targetZone.Cells != null && targetZone.Cells.Count > 0 && targetZone.Map != null
                                    ? FishingUtility.GetWaterBody(targetZone.Cells[0], targetZone.Map)
                                    : null;
                                if (clipBody != null && dstBody != null && dstBody.MaxPopulation > 0f)
                                {
                                    float maxPop = dstBody.MaxPopulation;
                                    targetPopPct = Mathf.Clamp(clip.targetPopulationPct * clipBody.MaxPopulation / maxPop, 10f / maxPop, 1f);
                                }
                            }
                            int modeInt = fishingRepeatModeField == null ? 0 : Convert.ToInt32(fishingRepeatModeField.GetValue(clip));
                            SyncPasteFishingZone(targetZone, clip.repeatCount, clip.targetCount, targetPopPct, modeInt, clip.pauseWhenSatisfied, clip.unpauseAtCount);
                        };
                    }
                }
                yield return g;
            }
        }

        private static void SyncPasteFishingZone(Zone zone, int repeatCount, int targetCount, float targetPopulationPct, int repeatMode, bool pauseWhenSatisfied, int unpauseAtCount)
        {
            if (zone is not Zone_Fishing zf)
                return;
            zf.repeatCount = repeatCount;
            zf.targetCount = targetCount;
            zf.targetPopulationPct = targetPopulationPct;
            if (fishingRepeatModeField != null)
                fishingRepeatModeField.SetValue(zf, Enum.ToObject(fishingRepeatModeField.FieldType, repeatMode));
            zf.pauseWhenSatisfied = pauseWhenSatisfied;
            zf.unpauseAtCount = unpauseAtCount;
        }

        // --- 3. Comp_OutfitStandBodyType ---
        private static IEnumerable<Gizmo> PostOutfitStandGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command_Action cmd && __instance?.parent != null)
                {
                    var parentThing = __instance.parent;
                    cmd.action = () =>
                    {
                        var bodyTypes = outfitBodyTypesListField?.GetValue(null) as List<BodyTypeDef>;
                        var texCache = outfitTexCacheField?.GetValue(null) as Dictionary<BodyTypeDef, Texture2D>;
                        if (bodyTypes == null || bodyTypes.Count == 0)
                            return;

                        Color stuffColor = parentThing.def.GetColorForStuff(parentThing.Stuff);
                        var opts = new List<FloatMenuOption>(bodyTypes.Count);
                        for (int i = 0; i < bodyTypes.Count; i++)
                        {
                            BodyTypeDef bt = bodyTypes[i];
                            Texture2D tex = null;
                            texCache?.TryGetValue(bt, out tex);
                            opts.Add(new FloatMenuOption(bt.defName, () =>
                            {
                                var stands = Find.Selector.SelectedObjects.OfType<Building_OutfitStand>().Cast<Thing>().ToList();
                                if (stands.Count == 0)
                                    stands.Add(parentThing);
                                SyncSetOutfitStandBodyType(stands, bt);
                            }, tex, stuffColor));
                        }
                        Find.WindowStack.Add(new FloatMenu(opts));
                    };
                }
                yield return g;
            }
        }

        private static void SyncSetOutfitStandBodyType(List<Thing> stands, BodyTypeDef bodyType)
        {
            if (stands == null || bodyType == null || outfitBodyTypeField == null)
                return;
            for (int i = 0; i < stands.Count; i++)
            {
                if (stands[i] is Building_OutfitStand stand)
                {
                    var comp = FindCompOfType(stand, outfitStandType);
                    if (comp != null)
                    {
                        outfitBodyTypeField.SetValue(comp, bodyType);
                        recacheGraphicsMethod?.Invoke(stand, null);
                    }
                }
            }
        }

        // --- 4. Comp_StatueHeadgear ---
        private static IEnumerable<Gizmo> PostStatueHeadgearGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command_Toggle toggle && __instance?.parent != null)
                {
                    var statue = __instance.parent;
                    toggle.toggleAction = () => SyncToggleStatueHeadgear(statue);
                }
                yield return g;
            }
        }

        private static void SyncToggleStatueHeadgear(Thing statue)
        {
            var comp = FindCompOfType(statue, statueHeadgearType);
            if (comp == null || statueShowHeadgearField == null)
                return;
            bool cur = (bool)statueShowHeadgearField.GetValue(comp);
            statueShowHeadgearField.SetValue(comp, !cur);
            var statueComp = statue?.TryGetComp<CompStatue>();
            if (statueComp != null)
                initFakePawnMethod?.Invoke(statueComp, null);
        }
    }

    // =========================================================================
    // 20h. ferny.danniedouble (DannieDouble.dll)
    // =========================================================================
    [MpCompatFor("ferny.danniedouble")]
    internal class AuditDannieDouble
    {
        private struct DannieSettingsSnapshot
        {
            public bool Valid;
            public int MojoAmount;
            public bool BadEvents;
            public bool OtherEvents;
            public bool DuplicateEvent;
            public bool EngagingNarrative;
        }

        private static FieldInfo modSettingsField;
        private static FieldInfo mojoAmountField;
        private static FieldInfo badEventsField;
        private static FieldInfo otherEventsField;
        private static FieldInfo duplicateEventField;
        private static FieldInfo engagingNarrativeField;
        private static DannieSettingsSnapshot openSnapshot;

        public AuditDannieDouble(ModContentPack mod)
        {
            try
            {
                var modType = AccessTools.TypeByName("DannieDouble.DannieDoubleMod");
                var settingsType = AccessTools.TypeByName("DannieDouble.DannieDoubleSettings");
                var dialogType = AccessTools.TypeByName("DannieDouble.Dialog_DannieSettings");
                if (modType == null || settingsType == null || dialogType == null)
                {
                    AuditTrack2UiColUtil.Warn("DannieDouble", "core types not found");
                    return;
                }

                modSettingsField = AccessTools.Field(modType, "settings");
                mojoAmountField = AccessTools.Field(settingsType, "mojoAmount");
                badEventsField = AccessTools.Field(settingsType, "badEvents");
                otherEventsField = AccessTools.Field(settingsType, "otherEvents");
                duplicateEventField = AccessTools.Field(settingsType, "duplicateEvent");
                engagingNarrativeField = AccessTools.Field(settingsType, "engagingNarrative");

                AuditTrack2UiColUtil.RegSync(AccessTools.Method(typeof(AuditDannieDouble), nameof(SyncDannieSettings)),
                    "DannieDouble SyncDannieSettings", hostOnly: true);

                var dialogCtor = AccessTools.Constructor(dialogType, new[] { typeof(Page_SelectStoryteller) });
                AuditTrack2UiColUtil.Patch(dialogCtor, typeof(AuditDannieDouble),
                    postfix: nameof(PostDialogCtor), label: "DannieDouble Dialog_DannieSettings ctor");
                AuditTrack2UiColUtil.Patch(AccessTools.Method(dialogType, "PostClose"),
                    typeof(AuditDannieDouble), prefix: nameof(PreDialogPostClose), label: "DannieDouble Dialog_DannieSettings PostClose");
                AuditTrack2UiColUtil.Patch(AccessTools.Method(modType, "DoSettingsWindowContents", new[] { typeof(Rect) }),
                    typeof(AuditDannieDouble), prefix: nameof(PreDoSettingsWindowContents), label: "DannieDouble DoSettingsWindowContents");
                AuditTrack2UiColUtil.Patch(AccessTools.Method(modType, "WriteSettings"),
                    typeof(AuditDannieDouble), prefix: nameof(PreWriteSettings), label: "DannieDouble WriteSettings");

                AuditTrack2UiColUtil.Ok("DannieDouble", "host-only synced Dialog_DannieSettings and WriteSettings in MP");
            }
            catch (Exception e)
            {
                AuditTrack2UiColUtil.Fail("DannieDouble", "init", e);
            }
        }

        private static DannieSettingsSnapshot CaptureSettings()
        {
            var s = modSettingsField?.GetValue(null);
            if (s == null) return default;
            return new DannieSettingsSnapshot
            {
                Valid = true,
                MojoAmount = (int)mojoAmountField.GetValue(s),
                BadEvents = (bool)badEventsField.GetValue(s),
                OtherEvents = (bool)otherEventsField.GetValue(s),
                DuplicateEvent = (bool)duplicateEventField.GetValue(s),
                EngagingNarrative = (bool)engagingNarrativeField.GetValue(s)
            };
        }

        private static void ApplySnapshotToSettings(DannieSettingsSnapshot snap)
        {
            var s = modSettingsField?.GetValue(null);
            if (s == null || !snap.Valid) return;
            mojoAmountField.SetValue(s, snap.MojoAmount);
            badEventsField.SetValue(s, snap.BadEvents);
            otherEventsField.SetValue(s, snap.OtherEvents);
            duplicateEventField.SetValue(s, snap.DuplicateEvent);
            engagingNarrativeField.SetValue(s, snap.EngagingNarrative);
        }

        private static void PostDialogCtor()
        {
            if (MP.IsInMultiplayer && Current.ProgramState == ProgramState.Playing)
                openSnapshot = CaptureSettings();
        }

        private static bool PreDialogPostClose()
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return true;

            var current = CaptureSettings();
            if (!MP.IsHosting)
            {
                if (openSnapshot.Valid)
                    ApplySnapshotToSettings(openSnapshot);
                openSnapshot = default;
                Messages.Message("Only the host can change Dannie Double storyteller settings in Multiplayer.",
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }

            if (current.Valid)
                SyncDannieSettings(current.MojoAmount, current.BadEvents, current.OtherEvents, current.DuplicateEvent, current.EngagingNarrative);
            openSnapshot = default;
            return false;
        }

        private static bool PreDoSettingsWindowContents(Rect inRect)
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing || MP.IsHosting)
                return true;
            Widgets.Label(inRect, "Only the host can change Dannie Double storyteller settings during Multiplayer.");
            return false;
        }

        private static bool PreWriteSettings()
        {
            if (!MP.IsInMultiplayer || Current.ProgramState != ProgramState.Playing)
                return true;

            // Always persist ModSettings XML for host and sync Find.Storyteller.Notify_DefChanged(); skip for clients.
            var current = CaptureSettings();
            if (MP.IsHosting && current.Valid)
            {
                (modSettingsField?.GetValue(null) as ModSettings)?.Write();
                SyncDannieSettings(current.MojoAmount, current.BadEvents, current.OtherEvents, current.DuplicateEvent, current.EngagingNarrative);
            }
            return false;
        }

        private static void SyncDannieSettings(int mojoAmount, bool badEvents, bool otherEvents, bool duplicateEvent, bool engagingNarrative)
        {
            var s = modSettingsField?.GetValue(null);
            if (s != null)
            {
                mojoAmountField.SetValue(s, mojoAmount);
                badEventsField.SetValue(s, badEvents);
                otherEventsField.SetValue(s, otherEvents);
                duplicateEventField.SetValue(s, duplicateEvent);
                engagingNarrativeField.SetValue(s, engagingNarrative);
            }
            Find.Storyteller?.Notify_DefChanged();
        }
    }
}
