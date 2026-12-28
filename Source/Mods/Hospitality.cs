using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace Multiplayer.Compat
{
    /// <summary>Hospitality by Orion</summary>
    /// <see href="https://github.com/OrionFive/Hospitality"/>
    /// <see href="https://steamcommunity.com/workshop/filedetails/?id=753498552"/>
    [MpCompatFor("Orion.Hospitality")]
    public class Hospitality
    {
        // CompUtility
        private static AccessTools.FieldRef<object> guestCompsField;
        // RelationUtility
        private static AccessTools.FieldRef<object> relationCacheField;
        // GenericUtility
        private static AccessTools.FieldRef<object> travelDaysCacheField;
        // GuestUtility
        private static AccessTools.FieldRef<object> relatedCacheField;
        private static AccessTools.FieldRef<int> relatedCacheNextClearTickField;

        // CompUtility
        private static FastInvokeHandler compGuestMethod;
        // Multiplayer
        private static AccessTools.FieldRef<ISyncField[]> syncFields;

        // Wave B1 (Vlad 190351/219931 root cause + Hospitality caches/multifaction/timers)
        private static Type lordJobVisitColonyType;
        private static Type lordToilVisitPointType;
        private static Type lordToilCustomTravelType;
        private static AccessTools.FieldRef<object, bool> lordJobLeavingField;
        private static NeedDef hospDefJoy;
        private static NeedDef hospDefComfort;
        private static NeedDef hospDefBeauty;
        private static NeedDef hospDefSpace;

        private sealed class FailedCharmsLoadState
        {
            public List<Pawn> Keys;
            public List<int> Vals;
        }

        private static readonly ConditionalWeakTable<object, FailedCharmsLoadState> failedCharmsLoadStates = new();

        private static Type hospMapCompType;
        private static AccessTools.FieldRef<object, HashSet<Pawn>> hospPresentGuestsField;
        private static FieldInfo hospNextGuestListCheckField;
        private static FieldInfo hospNextRogueGuestCheckField;
        private static AccessTools.FieldRef<object, object> hospRelationsCachePropGetter;
        private static FastInvokeHandler hospThoughtCacheReset;

        private static FieldInfo relCacheMapField;
        private static FieldInfo relCacheLastUpdateTickField;
        private static FastInvokeHandler relCacheTryUpdateMethod;
        private static FieldInfo relCacheSetLastUpdateTickField;

        private sealed class UiRelThrottle
        {
            public bool HasRefreshed;
            public int LastUiTick;
        }

        private static readonly ConditionalWeakTable<object, UiRelThrottle> uiRelThrottles = new();

        private static FieldInfo compGuestLastBedCheckField;
        private static FieldInfo compGuestLastFoodCheckField;
        private static FieldInfo compGuestSentAwayField;
        private static FieldInfo compGuestFailedCharmsField;

        private static readonly Func<bool> IsForeignThread = ResolveForeignThreadGetter();

        private static Func<bool> ResolveForeignThreadGetter()
        {
            try
            {
                var ftType = AccessTools.TypeByName("Multiplayer.Client.Util.ForeignThread");
                var prop = ftType == null ? null : AccessTools.Property(ftType, "Now");
                var getter = prop?.GetGetMethod(true);
                if (getter != null && getter.IsStatic && getter.ReturnType == typeof(bool) && getter.GetParameters().Length == 0)
                    return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - Hospitality] ForeignThread.Now resolve failed, falling back to !UnityData.IsInMainThread: " + ex.Message);
            }
            return () => !UnityData.IsInMainThread;
        }

        public Hospitality(ModContentPack mod)
        {
            // TODO: Check Hospitality.Patches.MinifiedThing_Patch.DrawAt:Prefix, specifically the HospitalityModBase.RegisterTickAction call

            LongEventHandler.ExecuteWhenFinished(LatePatch);

            // Alerts
            {
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod("Hospitality.Alert_Guest:GetReport"),
                    prefix: new HarmonyMethod(typeof(Hospitality), nameof(NoAlertInMp)));
            }

            // Gizmos
            {
                MP.RegisterSyncMethod(AccessTools.DeclaredMethod("Hospitality.CompVendingMachine:SetEmptyThreshold"));
            }

            // Wave 2A: Strip DebugSettings.instantVisitorsGift in LordToil_VisitPoint.Leave
            // (Note: IncidentWorker_VisitorGroup.ShowAskMayComeDialog uses Dialog_NodeTree, which MP17 PersistentDialogs already syncs.)
            PatchWave2AHospitality();

            // Wave B1: Preserve saved guest Needs on LoadGame (exact 190351/219931 root cause), isolate ThoughtResultCache /
            // RelationsCache / relatedCache from UI-to-Sim drift, push Map.ParentFaction for multifaction GuestUtility,
            // and serialize Hospitality_MapComponent + CompGuest scheduling timers.
            PatchWaveB1Hospitality();
        }

        private static readonly FieldInfo InstantVisitorsGiftField = AccessTools.Field(typeof(DebugSettings), nameof(DebugSettings.instantVisitorsGift));
        private static readonly MethodInfo EffectiveInstantGiftMethod = AccessTools.Method(typeof(Hospitality), nameof(EffectiveInstantVisitorsGift));

        private static void PatchWave2AHospitality()
        {
            try
            {
                var leaveM = AccessTools.DeclaredMethod("Hospitality.LordToil_VisitPoint:Leave", Type.EmptyTypes);
                if (leaveM != null && InstantVisitorsGiftField != null)
                {
                    if (Track2SMF.Patch(leaveM, typeof(Hospitality), transpiler: nameof(TranspileLordToilVisitPointLeave),
                        label: "Hospitality LordToil_VisitPoint.Leave"))
                        Log.Message("[MPCompat - Hospitality] Wave 2A: stripped DebugSettings.instantVisitorsGift in LordToil_VisitPoint.Leave.");
                }
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Hospitality] Wave 2A init failed: " + ex);
            }
        }

        internal static bool EffectiveInstantVisitorsGift()
            => MP.IsInMultiplayer ? false : DebugSettings.instantVisitorsGift;

        private static IEnumerable<CodeInstruction> TranspileLordToilVisitPointLeave(IEnumerable<CodeInstruction> instructions)
        {
            int n = 0;
            foreach (var ci in instructions)
            {
                if (InstantVisitorsGiftField != null && ci.LoadsField(InstantVisitorsGiftField))
                {
                    yield return new CodeInstruction(OpCodes.Call, EffectiveInstantGiftMethod).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    n++;
                }
                else yield return ci;
            }
            if (n == 0)
                Log.Warning("[MPCompat - Hospitality] LordToil_VisitPoint.Leave: 0 DebugSettings.instantVisitorsGift reads replaced.");
        }

        private static void PatchWaveB1Hospitality()
        {
            var me = typeof(Hospitality);
            try
            {
                // 1. Exact 190351/219931 root cause (Vlad proof): during Game.LoadGame -> Map.FinalizeLoading,
                // PawnComponentsUtility calls Pawn_NeedsTracker.ShouldHaveNeed BEFORE Hospitality_MapComponent.OnWorldLoaded
                // populates PresentGuests. Lord.ExposeData (PostLoadInit) has ALREADY bound pawn.lord, so recognizing
                // non-leaving LordJob_VisitColony guests here preserves saved Need_Joy/Comfort/Beauty/RoomSize and tolerances.
                lordJobVisitColonyType = AccessTools.TypeByName("Hospitality.LordJob_VisitColony");
                lordToilVisitPointType = AccessTools.TypeByName("Hospitality.LordToil_VisitPoint");
                lordToilCustomTravelType = AccessTools.TypeByName("Hospitality.LordToil_CustomTravel");
                if (lordJobVisitColonyType != null)
                {
                    lordJobLeavingField = AccessTools.FieldRefAccess<bool>(lordJobVisitColonyType, "leaving");
                    var shouldHaveNeed = AccessTools.DeclaredMethod(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.ShouldHaveNeed), new[] { typeof(NeedDef) });
                    Track2SMF.Patch(shouldHaveNeed, me, prefix: nameof(PreShouldHaveNeed), prefixPriority: Priority.Low, label: "Hospitality Pawn_NeedsTracker.ShouldHaveNeed");
                }

                // 2. Belt-and-suspenders: deterministic sorted + per-pawn seeded AddOrRemoveNeedsAsAppropriate on OnWorldLoaded,
                // plus ExposeData timer persistence on Hospitality_MapComponent.
                hospMapCompType = AccessTools.TypeByName("Hospitality.Hospitality_MapComponent");
                if (hospMapCompType != null)
                {
                    var presentBacking = AccessTools.DeclaredField(hospMapCompType, "<PresentGuests>k__BackingField");
                    if (presentBacking != null)
                        hospPresentGuestsField = AccessTools.FieldRefAccess<HashSet<Pawn>>(hospMapCompType, "<PresentGuests>k__BackingField");
                    hospNextGuestListCheckField = AccessTools.DeclaredField(hospMapCompType, "nextGuestListCheck");
                    hospNextRogueGuestCheckField = AccessTools.DeclaredField(hospMapCompType, "nextRogueGuestCheck");
                    var relCacheBacking = AccessTools.DeclaredField(hospMapCompType, "<RelationsCache>k__BackingField");
                    if (relCacheBacking != null)
                        hospRelationsCachePropGetter = AccessTools.FieldRefAccess<object>(hospMapCompType, "<RelationsCache>k__BackingField");

                    var addNeedsM = AccessTools.DeclaredMethod(hospMapCompType, "AddOrRemoveNeedsAsAppropriate", Type.EmptyTypes);
                    Track2SMF.Patch(addNeedsM, me, prefix: nameof(PreAddOrRemoveNeedsAsAppropriate), label: "Hospitality Hospitality_MapComponent.AddOrRemoveNeedsAsAppropriate");

                    var exposeM = AccessTools.DeclaredMethod(hospMapCompType, "ExposeData", Type.EmptyTypes);
                    Track2SMF.Patch(exposeM, me, postfix: nameof(PostHospitalityMapCompExposeData), label: "Hospitality Hospitality_MapComponent.ExposeData");
                }

                // 3. CompGuest unsaved reload timers / flags / failedCharms (Class 2 P0-15).
                var compGuestType = AccessTools.TypeByName("Hospitality.CompGuest");
                if (compGuestType != null)
                {
                    compGuestLastBedCheckField = AccessTools.DeclaredField(compGuestType, "lastBedCheckTick");
                    compGuestLastFoodCheckField = AccessTools.DeclaredField(compGuestType, "lastFoodCheckTick");
                    compGuestSentAwayField = AccessTools.DeclaredField(compGuestType, "sentAway");
                    compGuestFailedCharmsField = AccessTools.DeclaredField(compGuestType, "failedCharms");
                    var postExposeM = AccessTools.DeclaredMethod(compGuestType, "PostExposeData", Type.EmptyTypes);
                    Track2SMF.Patch(postExposeM, me, postfix: nameof(PostCompGuestExposeData), label: "Hospitality CompGuest.PostExposeData");
                }

                // 4. ThoughtResultCache: disable 2000-tick UI/Sim shared thought cache in MP and reset on load.
                var thoughtCacheType = AccessTools.TypeByName("Hospitality.Utilities.ThoughtResultCache");
                if (thoughtCacheType != null)
                {
                    var needsNewM = AccessTools.DeclaredMethod(thoughtCacheType, "NeedsNewState");
                    var cacheResM = AccessTools.DeclaredMethod(thoughtCacheType, "CacheThoughtResult");
                    var resetM = AccessTools.DeclaredMethod(thoughtCacheType, "Reset", Type.EmptyTypes);
                    if (resetM != null)
                    {
                        hospThoughtCacheReset = MethodInvoker.GetHandler(resetM);
                        Track2SMF.RegisterReset(() => hospThoughtCacheReset?.Invoke(null));
                    }
                    Track2SMF.Patch(needsNewM, me, prefix: nameof(PreThoughtCacheNeedsNewState), label: "Hospitality ThoughtResultCache.NeedsNewState");
                    Track2SMF.Patch(cacheResM, me, prefix: nameof(PreThoughtCacheStore), label: "Hospitality ThoughtResultCache.CacheThoughtResult");
                }

                // 5. RelationsCache & RelationsCacheSet: always recompute fresh in simulation (zero stale/joinpoint/AsyncTime drift),
                // skip off-thread mutations, throttle UI refreshes to 50 ticks with lastUpdateTick restored in Finalizer,
                // and push Map.ParentFaction around UpdateColonistsFromBase.
                var relCacheType = AccessTools.TypeByName("Hospitality.Utilities.RelationsCache");
                if (relCacheType != null)
                {
                    relCacheMapField = AccessTools.DeclaredField(relCacheType, "<Map>k__BackingField");
                    relCacheLastUpdateTickField = AccessTools.DeclaredField(relCacheType, "lastUpdateTick");
                    var tryUpdM = AccessTools.DeclaredMethod(relCacheType, "TryUpdate", new[] { typeof(bool) });
                    if (tryUpdM != null)
                    {
                        relCacheTryUpdateMethod = MethodInvoker.GetHandler(tryUpdM);
                        Track2SMF.Patch(tryUpdM, me, prefix: nameof(PreRelCacheTryUpdate), finalizer: nameof(FinRelCacheTryUpdate), label: "Hospitality RelationsCache.TryUpdate");
                    }
                    var updColM = AccessTools.DeclaredMethod(relCacheType, "UpdateColonistsFromBase", Type.EmptyTypes);
                    Track2SMF.Patch(updColM, me, prefix: nameof(PreUpdateColonistsFromBase), finalizer: nameof(FinPopMapFaction), label: "Hospitality RelationsCache.UpdateColonistsFromBase");

                    var relSetType = AccessTools.TypeByName("Hospitality.Utilities.RelationsCache+RelationsCacheSet");
                    if (relSetType != null)
                    {
                        relCacheSetLastUpdateTickField = AccessTools.DeclaredField(relSetType, "lastUpdateTick");
                        var setUpdM = AccessTools.DeclaredMethod(relSetType, "TryUpdate", new[] { typeof(bool) });
                        Track2SMF.Patch(setUpdM, me, prefix: nameof(PreRelCacheSetTryUpdate), finalizer: nameof(FinRelCacheSetTryUpdate), label: "Hospitality RelationsCacheSet.TryUpdate");
                    }
                }

                // 6. GuestUtility: bypass 7500-tick relatedCache in MP, ensure FriendsRequired refreshes in sim,
                // and push map owner faction around multifaction Faction.OfPlayer methods.
                var guestUtilType = AccessTools.TypeByName("Hospitality.Utilities.GuestUtility");
                if (guestUtilType != null)
                {
                    var isRelM = AccessTools.DeclaredMethod(guestUtilType, "IsRelated", new[] { typeof(Pawn), typeof(Pawn) });
                    Track2SMF.Patch(isRelM, me, prefix: nameof(PreGuestIsRelated), label: "Hospitality GuestUtility.IsRelated");

                    var friendsReqM = AccessTools.DeclaredMethod(guestUtilType, "FriendsRequired", new[] { typeof(Map) });
                    Track2SMF.Patch(friendsReqM, me, prefix: nameof(PreFriendsRequired), label: "Hospitality GuestUtility.FriendsRequired");

                    var isValidM = AccessTools.DeclaredMethod(guestUtilType, "IsValidPawn", new[] { typeof(Pawn) });
                    var arriveM = AccessTools.DeclaredMethod(guestUtilType, "Arrive", new[] { typeof(Pawn) });
                    var recruitM = AccessTools.DeclaredMethod(guestUtilType, "RecruitingSuccess", new[] { typeof(Pawn), typeof(int) });
                    var adoptM = AccessTools.DeclaredMethod(guestUtilType, "Adopt", new[] { typeof(Pawn) });
                    var lostGrpM = AccessTools.DeclaredMethod(guestUtilType, "OnLostEntireGroup", new[] { typeof(Lord) });

                    Track2SMF.Patch(isValidM, me, prefix: nameof(PrePushPawnMapFaction), finalizer: nameof(FinPopMapFaction), label: "Hospitality GuestUtility.IsValidPawn");
                    Track2SMF.Patch(arriveM, me, prefix: nameof(PrePushPawnMapFaction), finalizer: nameof(FinPopMapFaction), label: "Hospitality GuestUtility.Arrive");
                    Track2SMF.Patch(recruitM, me, prefix: nameof(PrePushPawnMapFaction), finalizer: nameof(FinPopMapFaction), label: "Hospitality GuestUtility.RecruitingSuccess");
                    Track2SMF.Patch(adoptM, me, prefix: nameof(PrePushPawnMapFaction), finalizer: nameof(FinPopMapFaction), label: "Hospitality GuestUtility.Adopt");
                    Track2SMF.Patch(lostGrpM, me, prefix: nameof(PrePushLordMapFaction), finalizer: nameof(FinPopMapFaction), label: "Hospitality GuestUtility.OnLostEntireGroup");
                }

                Log.Message("[MPCompat - Hospitality] Wave B1: LoadGame guest Need preservation, Thought/Relations/relatedCache isolation, multifaction GuestUtility, and timer scribe active.");
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Hospitality] Wave B1 init failed: " + ex);
            }
        }

        private static bool IsVisitingGuestByLord(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || !pawn.Spawned)
                return false;
            var lord = pawn.lord;
            var job = lord?.LordJob;
            if (job == null || lordJobVisitColonyType == null || !lordJobVisitColonyType.IsInstanceOfType(job) || lordJobLeavingField(job))
                return false;
            var toil = lord.CurLordToil;
            if (toil != null && lordToilVisitPointType != null && lordToilCustomTravelType != null
                && !lordToilVisitPointType.IsInstanceOfType(toil) && !lordToilCustomTravelType.IsInstanceOfType(toil))
                return false;
            var hostFaction = pawn.MapHeld?.ParentFaction ?? FullCust3.LowestRealPlayer();
            if (hostFaction != null && pawn.HostileTo(hostFaction))
                return false;
            return true;
        }

        private static bool PreShouldHaveNeed(ref bool __result, NeedDef nd, Pawn ___pawn)
        {
            // Only bridge the Game.LoadGame -> Map.FinalizeLoading window (Current.ProgramState == MapInitializing)
            // before Hospitality_MapComponent.OnWorldLoaded populates PresentGuests. During Playing, Hospitality's own patch handles it.
            if (!MP.IsInMultiplayer || Current.ProgramState == ProgramState.Playing || nd == null || ___pawn == null)
                return true;
            if (hospDefJoy == null)
            {
                hospDefJoy = DefDatabase<NeedDef>.GetNamedSilentFail("Joy");
                hospDefComfort = DefDatabase<NeedDef>.GetNamedSilentFail("Comfort");
                hospDefBeauty = DefDatabase<NeedDef>.GetNamedSilentFail("Beauty");
                hospDefSpace = DefDatabase<NeedDef>.GetNamedSilentFail("RoomSize");
            }
            if ((nd == hospDefJoy || nd == hospDefComfort || nd == hospDefBeauty || nd == hospDefSpace) && IsVisitingGuestByLord(___pawn))
            {
                __result = true;
                return false;
            }
            return true;
        }

        private static bool PreAddOrRemoveNeedsAsAppropriate(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || hospPresentGuestsField == null)
                return true;
            var guests = hospPresentGuestsField(__instance);
            if (guests == null || guests.Count == 0)
                return false;

            var ordered = new List<Pawn>(guests.Count);
            foreach (var p in guests)
            {
                if (p?.needs != null)
                    ordered.Add(p);
            }
            ordered.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));

            for (int i = 0; i < ordered.Count; i++)
            {
                var p = ordered[i];
                Rand.PushState(Gen.HashCombineInt(p.thingIDNumber, 0x484F5350));
                try
                {
                    p.needs.AddOrRemoveNeedsAsAppropriate();
                }
                catch (Exception ex)
                {
                    Log.Error($"[Hospitality] Failed to update needs for {p}: {ex}");
                }
                finally
                {
                    Rand.PopState();
                }
            }
            return false;
        }

        private static void PostHospitalityMapCompExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2NewModsUtil.ExposeIntField(__instance, hospNextGuestListCheckField, "mp_hosp_nextGuestListCheck", 0);
            FieldV2NewModsUtil.ExposeIntField(__instance, hospNextRogueGuestCheckField, "mp_hosp_nextRogueGuestCheck", 0);
        }

        private static void PostCompGuestExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2NewModsUtil.ExposeIntField(__instance, compGuestLastBedCheckField, "mp_hosp_lastBedCheckTick", 0);
            FieldV2NewModsUtil.ExposeIntField(__instance, compGuestLastFoodCheckField, "mp_hosp_lastFoodCheckTick", 0);
            if (compGuestSentAwayField != null)
            {
                bool sent = (bool)compGuestSentAwayField.GetValue(__instance);
                Scribe_Values.Look(ref sent, "mp_hosp_sentAway", false);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                    compGuestSentAwayField.SetValue(__instance, sent);
            }
            if (compGuestFailedCharmsField?.GetValue(__instance) is Dictionary<Pawn, int> dict)
            {
                if (Scribe.mode == LoadSaveMode.Saving)
                {
                    var keys = new List<Pawn>();
                    var vals = new List<int>();
                    foreach (var kv in dict)
                    {
                        if (kv.Key != null && !kv.Key.Destroyed)
                            keys.Add(kv.Key);
                    }
                    keys.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
                    for (int i = 0; i < keys.Count; i++)
                        vals.Add(dict[keys[i]]);
                    Scribe_Collections.Look(ref keys, "mp_hosp_failedCharmKeys", LookMode.Reference);
                    Scribe_Collections.Look(ref vals, "mp_hosp_failedCharmVals", LookMode.Value);
                }
                else if (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.ResolvingCrossRefs)
                {
                    var box = failedCharmsLoadStates.GetOrCreateValue(__instance);
                    Scribe_Collections.Look(ref box.Keys, "mp_hosp_failedCharmKeys", LookMode.Reference);
                    Scribe_Collections.Look(ref box.Vals, "mp_hosp_failedCharmVals", LookMode.Value);
                }
                else if (Scribe.mode == LoadSaveMode.PostLoadInit)
                {
                    if (failedCharmsLoadStates.TryGetValue(__instance, out var box))
                    {
                        failedCharmsLoadStates.Remove(__instance);
                        if (box.Keys != null && box.Vals != null)
                        {
                            dict.Clear();
                            int count = Math.Min(box.Keys.Count, box.Vals.Count);
                            for (int i = 0; i < count; i++)
                            {
                                if (box.Keys[i] != null)
                                    dict[box.Keys[i]] = box.Vals[i];
                            }
                        }
                    }
                }
            }
        }

        private static bool PreThoughtCacheNeedsNewState(ref ThoughtState existingState, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            existingState = ThoughtState.Inactive;
            __result = true;
            return false;
        }

        private static bool PreThoughtCacheStore() => !MP.IsInMultiplayer;

        private struct RelTickState
        {
            public bool Restore;
            public int PrevTick;
        }

        private static bool PreRelCacheTryUpdate(object __instance, ref bool force, out RelTickState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null)
                return true;
            if (IsForeignThread())
                return false;
            if (!MP.InInterface)
            {
                force = true;
                return true;
            }
            // UI path: allow immediate first refresh (so new maps/guests show accurate friendsRequired/friends),
            // throttle repeat UI recomputes to 50 ticks, and restore lastUpdateTick in Finalizer.
            int now = Current.Game?.tickManager?.TicksGame ?? 0;
            var throttle = uiRelThrottles.GetOrCreateValue(__instance);
            if (!force && throttle.HasRefreshed && Math.Abs(now - throttle.LastUiTick) < 50)
                return false;
            throttle.HasRefreshed = true;
            throttle.LastUiTick = now;
            if (relCacheLastUpdateTickField != null)
            {
                __state.Restore = true;
                __state.PrevTick = (int)relCacheLastUpdateTickField.GetValue(__instance);
            }
            force = true;
            return true;
        }

        private static void FinRelCacheTryUpdate(object __instance, RelTickState __state)
        {
            if (__state.Restore && __instance != null && relCacheLastUpdateTickField != null)
                relCacheLastUpdateTickField.SetValue(__instance, __state.PrevTick);
        }

        private static bool PreRelCacheSetTryUpdate(object __instance, ref bool force, out RelTickState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null)
                return true;
            if (IsForeignThread())
                return false;
            if (!MP.InInterface)
            {
                force = true;
                return true;
            }
            int now = Current.Game?.tickManager?.TicksGame ?? 0;
            var throttle = uiRelThrottles.GetOrCreateValue(__instance);
            if (!force && throttle.HasRefreshed && Math.Abs(now - throttle.LastUiTick) < 50)
                return false;
            throttle.HasRefreshed = true;
            throttle.LastUiTick = now;
            if (relCacheSetLastUpdateTickField != null)
            {
                __state.Restore = true;
                __state.PrevTick = (int)relCacheSetLastUpdateTickField.GetValue(__instance);
            }
            force = true;
            return true;
        }

        private static void FinRelCacheSetTryUpdate(object __instance, RelTickState __state)
        {
            if (__state.Restore && __instance != null && relCacheSetLastUpdateTickField != null)
                relCacheSetLastUpdateTickField.SetValue(__instance, __state.PrevTick);
        }

        private static void PreFriendsRequired(Map map)
        {
            if (!MP.IsInMultiplayer || IsForeignThread() || map == null || hospMapCompType == null || hospRelationsCachePropGetter == null || relCacheTryUpdateMethod == null)
                return;
            var comp = map.GetComponent(hospMapCompType);
            var rc = comp == null ? null : hospRelationsCachePropGetter(comp);
            if (rc != null)
                relCacheTryUpdateMethod(rc, !MP.InInterface);
        }

        private static bool PreGuestIsRelated(Pawn pawn, Pawn guest, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = false;
            var rels = guest?.relations;
            if (rels != null && pawn != null)
            {
                foreach (var rel in rels.RelatedPawns)
                {
                    if (rel == pawn)
                    {
                        __result = true;
                        break;
                    }
                }
            }
            return false;
        }

        private struct FactionPushState
        {
            public bool Pushed;
            public Map Map;
        }

        private static void PreUpdateColonistsFromBase(object __instance, out FactionPushState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null || relCacheMapField == null)
                return;
            var map = relCacheMapField.GetValue(__instance) as Map;
            if (map != null && FieldV2NewModsUtil.TryPushOwner(map.ParentFaction, map, out var pushedMap))
            {
                __state.Pushed = true;
                __state.Map = pushedMap;
            }
        }

        private static void PrePushPawnMapFaction(Pawn __0, out FactionPushState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null)
                return;
            var map = __0.MapHeld;
            if (map != null && FieldV2NewModsUtil.TryPushOwner(map.ParentFaction, map, out var pushedMap))
            {
                __state.Pushed = true;
                __state.Map = pushedMap;
            }
        }

        private static void PrePushLordMapFaction(Lord __0, out FactionPushState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null)
                return;
            var map = __0.Map;
            if (map != null && FieldV2NewModsUtil.TryPushOwner(map.ParentFaction, map, out var pushedMap))
            {
                __state.Pushed = true;
                __state.Map = pushedMap;
            }
        }

        private static void FinPopMapFaction(FactionPushState __state)
        {
            FieldV2NewModsUtil.SafePop(__state.Pushed, __state.Map);
        }

        private static void LatePatch()
        {
            // Cache
            {
                var type = AccessTools.TypeByName("Hospitality.Utilities.CompUtility");
                guestCompsField = CacheRef(type, "guestComps");

                type = AccessTools.TypeByName("Hospitality.Utilities.RelationUtility");
                relationCacheField = CacheRef(type, "relationCache");

                type = AccessTools.TypeByName("Hospitality.Utilities.GenericUtility");
                travelDaysCacheField = CacheRef(type, "travelDaysCache", "travelTicksCache");

                type = AccessTools.TypeByName("Hospitality.Utilities.GuestUtility");
                relatedCacheField = CacheRef(type, "relatedCache");
                relatedCacheNextClearTickField = AccessTools.StaticFieldRefAccess<int>(AccessTools.DeclaredField(type, "relatedCacheNextClearTick"));

                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
                    postfix: new HarmonyMethod(typeof(Hospitality), nameof(ClearCache)));
            }

            // Sync fields
            {
                // Hospitality starts watching the fields way too late (inside of PawnColumnWorker_Relationship.DoCell),
                // causing it to fail syncing in some situations. For example, shift-clicking on the header of make friends/entertain guests checkboxes.
                syncFields = AccessTools.StaticFieldRefAccess<ISyncField[]>(AccessTools.DeclaredField("Hospitality.Multiplayer:guestFields"));

                // Basically an extension method to pawn.GetComp<CompGuest>, but with extra caching and null.
                compGuestMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod("Hospitality.Utilities.CompUtility:CompGuest"));

                // Hospitality starts watching in this DoHeader is called before DoCell, so it should be good enough of a place to put it in.
                var type = AccessTools.TypeByName("Hospitality.MainTab.PawnColumnWorker_Relationship");

                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(PawnColumnWorker.DoHeader)),
                    prefix: new HarmonyMethod(typeof(Hospitality), nameof(PreHeader)));
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(PawnColumnWorker.DoCell)),
                    prefix: new HarmonyMethod(typeof(Hospitality), nameof(PreCell)),
                    finalizer: new HarmonyMethod(typeof(Hospitality), nameof(PostCell)));
            }
        }

        private static bool NoAlertInMp(ref AlertReport __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = AlertReport.Inactive;
            return false;
        }

        // Hospitality 1.2.0 keeps some caches in a ConditionalWeakTable (guestComps, relationCache), older versions in an IDictionary,
        // and renamed travelDaysCache to travelTicksCache. The first name that exists is used, a missing field is skipped.
        private static AccessTools.FieldRef<object> CacheRef(Type type, params string[] names)
        {
            foreach (var name in names)
            {
                var field = AccessTools.DeclaredField(type, name);
                if (field != null) return AccessTools.StaticFieldRefAccess<object>(field);
            }
            Log.Warning($"[MPCompat] Hospitality: {type?.Name}.{names[0]} not found, that cache will not be cleared on load");
            return null;
        }

        private static void ClearCacheObject(AccessTools.FieldRef<object> field)
        {
            var cache = field?.Invoke();
            if (cache is IDictionary dict) dict.Clear();
            else if (cache != null)
            {
                var clear = AccessTools.DeclaredMethod(cache.GetType(), "Clear", Type.EmptyTypes);
                if (clear != null) clear.Invoke(cache, null);
                else field() = Activator.CreateInstance(cache.GetType());
            }
        }

        private static void ClearCache()
        {
            // CompUtility
            ClearCacheObject(guestCompsField);

            // RelationUtility
            ClearCacheObject(relationCacheField);

            // GenericUtility
            // This one probably doesn't need clearing, but it will just keep on filling up with
            // more data each time someone desyncs, or a game is loaded, etc.
            ClearCacheObject(travelDaysCacheField);

            // GuestUtility
            ClearCacheObject(relatedCacheField);
            relatedCacheNextClearTickField() = 0;

            // Hospitality.Patches.ThingFilter_Patch.Allows:bedNameToThing doesn't look like it needs clearing
            // Hospitality.Utilities.ThoughtResultCache clears the caches on load (but not when hosting new game).
        }

        // When making the PR to Hospitality, put it after MP WatchBegin in Hospitality.MainTab.MainTabWindow_Hospitality:DoWindowContents.
        // Also remember to remove the sync field watch from Hospitality.MainTab.PawnColumnWorker_Relationship:DoCell.
        private static void PreHeader(PawnTable table)
        {
            if (!MP.IsInMultiplayer)
                return;
            ref var fields = ref syncFields();
            if (fields == null)
                return;

            foreach (var pawn in table.PawnsListForReading)
            {
                var comp = compGuestMethod(null, pawn);

                if (comp != null)
                {
                    foreach (var field in fields)
                        field.Watch(comp);
                }
            }
        }

        // Stop watching sync fields for the second time, as it breaks syncing area syncing.
        private static void PreCell(ref ISyncField[] __state)
        {
            if (MP.IsInMultiplayer)
            {
                // Hospitality doesn't sync those if the field is null, so temporarily change it to null
                __state = syncFields();
                syncFields() = null;
            }
        }

        private static void PostCell(ISyncField[] __state)
        {
            // Restore data to the state it was beforehand
            if (__state != null)
                syncFields() = __state;
        }
    }
}