using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Nice Bill Tab by Andromeda</summary>
    /// <remarks>
    /// FIXES row 143 (20 Oct 2026, lab R7): <c>StatMechanoidWorker.GetMechStats</c> builds a real mech pawn (with its gear,
    /// CE ammo and turret guns) per craftable mech kind to read its DPS. It runs once per process from
    /// <c>ModIntegration.LoadedGame</c> -> <c>StatRequestWorker.PostScan</c> (static <c>PostScanFinished</c>) and again from
    /// the bill UI for kinds not cached yet. The host ran it at its first load before hosting, a joiner after loading the join
    /// point: 334 thing ids (plus hediff and other ids) taken on the joiner only, so the next new thing got another id on
    /// each PC (R7: a wild MonitorLizard 31742 on the host, 32076 on the arbiter) and the map split 545 ticks after the join.
    /// The stat pawns are never spawned or saved, so every unique-id counter and the random state are put back after the
    /// call, on every PC and in single player too (the host's first load is not in a session yet).
    /// FIXES row 159 (21 Oct 2026, live save-state checksum run SS-A1): the stat pawns also leave state in other mods on the
    /// PC that made them - Big and Small (a saved <c>BS_scribedCache</c> entry per pawn, and the static caches / queues its
    /// refresh pass walks, so DelayedUpdate ran on ghost pawns on one PC) and PsiTech (a tracker per pawn in the manager's
    /// <c>trackers</c>, and <c>nextTrackerId</c> +1 each: the tracker id sets its refresh phase, so every later tracker got
    /// another id and phase on that PC). The pawns made inside the call are collected and removed from both mods afterwards,
    /// and <c>nextTrackerId</c> is put back. Each mod is optional (reflection, skipped when not loaded).
    /// </remarks>
    [MpCompatFor("Andromeda.NiceBillTab")]
    internal class NiceBillTab
    {
        private sealed class State
        {
            public int[] ids;
            public int psiNextTrackerId = int.MinValue;
            public bool setLocalIds;
            public bool prevLocalIds;
            public bool pushedRand;
        }

        private static FieldInfo[] idFields;
        private static FieldInfo useLocalIdsOverrideField;
        [ThreadStatic] private static int depth;
        private static bool logged, otherModsLogged, otherModsResolved;
        [ThreadStatic] private static List<Pawn> ghosts;

        // PsiTech
        private static Type psiManagerType;
        private static FieldInfo psiNextTrackerIdField, psiTrackersField;

        // Big and Small
        private static PropertyInfo bsScribedCacheProp, bsDictCacheProp;
        private static FieldInfo bsJunkCacheField, bsRefreshQueueField, bsCurrentlyQueuedField, bsSchedulePostField, bsScheduleFullField, bsCachePawnField;

        // F.80: the local Nice Bill Tab fork (rows 143 277 275) has StatMechanoidWorker.GetMechStatsUncounted (private static, the old
        // GetMechStats body, added in its row 143 commit); the stock dll has none.
        private static bool forkLoaded;

        public NiceBillTab(ModContentPack mod)
        {
            forkLoaded = ForkDetect.HasMethod("Nice Bill Tab", "NiceBillTab.StatMechanoidWorker", "GetMechStatsUncounted");
            idFields = AccessTools.GetDeclaredFields(typeof(UniqueIDsManager))
                .Where(f => !f.IsStatic && f.FieldType == typeof(int))
                .ToArray();
            var mpUniqueIdsType = AccessTools.TypeByName("Multiplayer.Client.Patches.UniqueIdsPatch");
            useLocalIdsOverrideField = mpUniqueIdsType == null ? null : AccessTools.Field(mpUniqueIdsType, "useLocalIdsOverride");

            var getMechStats = AccessTools.DeclaredMethod("NiceBillTab.StatMechanoidWorker:GetMechStats")
                ?? throw new MissingMethodException("NiceBillTab.StatMechanoidWorker", "GetMechStats");
            MpCompat.harmony.Patch(getMechStats,
                prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(SaveIds)),
                finalizer: new HarmonyMethod(typeof(NiceBillTab), nameof(RestoreIds)));

            var generatePawn = AccessTools.DeclaredMethod(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn), [typeof(PawnGenerationRequest)])
                ?? throw new MissingMethodException(nameof(PawnGenerator), "GeneratePawn(PawnGenerationRequest)");
            MpCompat.harmony.Patch(generatePawn, postfix: new HarmonyMethod(typeof(NiceBillTab), nameof(CollectGhost)));

            PatchBillAdds();
            PatchBillCardWatch();
            PatchBillReorder();
        }

        // FIXES row 277 (29 Oct 2026, found while fixing row 275): dragging a bill card to another position in this tab ends in
        // TabBillsDrawer.HandleBillDrop, which does 'LastSelTable.BillStack.Bills.Remove(item); LastSelTable.BillStack.Bills.Insert(dropIndex, item);'
        // directly on the clicking PC. The bill order is read by the work givers (WorkGiver_DoBill walks the stack in order), so one PC
        // then offers a different bill first and the game splits. Now, in interface code, the Remove call is skipped and the Insert call
        // is sent as a synced command with the work table (the bill holder), the bill (synced by holder + loadID) and the drop index;
        // the command runs the same Remove + Insert on every PC, with the index clamped to the list (the mod's own drop index counts
        // the filtered list, so a stale or filtered index is possible). The mod's filter cache is told to refresh on every PC.
        // Done as a transpiler on the two List<Bill> calls so the mod's drag and drop-index logic stays as it is.
        private static FieldInfo shouldRefreshFilterField;

        private static void PatchBillReorder()
        {
            try
            {
                var handleDrop = AccessTools.DeclaredMethod("NiceBillTab.TabBillsDrawer:HandleBillDrop");
                shouldRefreshFilterField = AccessTools.DeclaredField("NiceBillTab.TabBillsDrawer:shouldRefreshFilter");
                if (handleDrop == null)
                {
                    Log.Error("MPCompat - Nice Bill Tab: TabBillsDrawer.HandleBillDrop not found - dragging bills to reorder stays unsynced (FIXES row 277)");
                    return;
                }

                // lab switch row 277 (wave 3, 17 Nov): off = old behaviour
                if (LabOff.Row(277)) return;
                // F.80 row 277: the fork's HandleBillDrop calls BillStack.Reorder (MP syncs it) and has no List<Bill>.Remove / Insert left
                if (forkLoaded) return;
                MP.RegisterSyncMethod(typeof(NiceBillTab), nameof(SyncedReorderBill));
                MpCompat.harmony.Patch(handleDrop, transpiler: new HarmonyMethod(typeof(NiceBillTab), nameof(HandleBillDropTranspiler)));
            }
            catch (Exception e)
            {
                Log.Error($"MPCompat - Nice Bill Tab: patching the bill reorder failed (FIXES row 277): {e}");
            }
        }

        private static IEnumerable<CodeInstruction> HandleBillDropTranspiler(IEnumerable<CodeInstruction> insts)
        {
            var listRemove = AccessTools.DeclaredMethod(typeof(List<Bill>), nameof(List<Bill>.Remove), [typeof(Bill)]);
            var listInsert = AccessTools.DeclaredMethod(typeof(List<Bill>), nameof(List<Bill>.Insert), [typeof(int), typeof(Bill)]);
            var removeStub = AccessTools.DeclaredMethod(typeof(NiceBillTab), nameof(RemoveBillStub));
            var insertStub = AccessTools.DeclaredMethod(typeof(NiceBillTab), nameof(InsertBillStub));
            int removed = 0, inserted = 0;

            foreach (var inst in insts)
            {
                if ((inst.opcode == System.Reflection.Emit.OpCodes.Callvirt || inst.opcode == System.Reflection.Emit.OpCodes.Call) && inst.operand is MethodInfo m)
                {
                    if (m == listRemove)
                    {
                        inst.opcode = System.Reflection.Emit.OpCodes.Call;
                        inst.operand = removeStub;
                        removed++;
                    }
                    else if (m == listInsert)
                    {
                        inst.opcode = System.Reflection.Emit.OpCodes.Call;
                        inst.operand = insertStub;
                        inserted++;
                    }
                }
                yield return inst;
            }

            if (removed != 1 || inserted != 1)
                Log.Error($"MPCompat - Nice Bill Tab: HandleBillDrop has {removed} List<Bill>.Remove and {inserted} List<Bill>.Insert calls, expected 1 and 1 (FIXES row 277)");
        }

        // Both stubs must take the same decision, so it is one function of the bill alone.
        private static bool SyncReorder(Bill bill)
            => MP.IsInMultiplayer && MP.InInterface && bill?.billStack?.billGiver is Building_WorkTable;

        private static bool RemoveBillStub(List<Bill> list, Bill bill)
            => SyncReorder(bill) || list.Remove(bill); // synced: leave the list alone, the command does the move

        private static void InsertBillStub(List<Bill> list, int index, Bill bill)
        {
            if (SyncReorder(bill))
                SyncedReorderBill((Building_WorkTable)bill.billStack.billGiver, bill, index);
            else
                list.Insert(index, bill);
        }

        // Synced: runs on every PC inside the command. The work table names the bill holder, the bill is found in its stack.
        private static void SyncedReorderBill(Building_WorkTable table, Bill bill, int index)
        {
            var bills = table?.billStack?.Bills;
            if (bills == null || bill == null || !bills.Contains(bill))
                return;

            bills.Remove(bill);
            bills.Insert(Math.Max(0, Math.Min(index, bills.Count)), bill);
            shouldRefreshFilterField?.SetValue(null, true);
        }

        // FIXES row 283 (28 Oct 2026, live co-op: "the bill for stone blocks, whenever he shift clicks, desyncs us"): Nice Bill Tab
        // draws each bill card itself (TabBillsDrawer.DrawBillPreview) instead of vanilla Bill.DoInterface, so Multiplayer's watch on
        // the bill fields (SyncFields.BillInterfaceCard, a prefix on Bill.DoInterface) never runs for it. The card's +/- buttons
        // (PlusAction / MinusAction) write repeatMode, repeatCount, targetCount and unpauseWhenYouHave on the clicking PC only, by
        // GenUI.CurrentAdjustmentMultiplier() steps: shift = x10, so one shift-click moves a 'do until you have X' bill far enough to
        // turn it on (or off) on one PC, a pawn takes the job there only, and the game splits. The pause/play button and the classic
        // suspend button (SuspendBill) write bill.suspended the same way. Now every bill card is a watch scope for those fields:
        // a change is reverted locally and sent as a field command with the final value (the shift multiplier is read on the
        // clicking PC only, so no PC needs the key state).
        private static ISyncField syncSuspended;
        private static ISyncField[] syncProduction;

        private static void PatchBillCardWatch()
        {
            try
            {
                var drawBillPreview = AccessTools.DeclaredMethod("NiceBillTab.TabBillsDrawer:DrawBillPreview");
                if (drawBillPreview == null)
                {
                    Log.Error("MPCompat - Nice Bill Tab: TabBillsDrawer.DrawBillPreview not found - bill card +/- and suspend stay unsynced (FIXES row 283)");
                    return;
                }

                syncSuspended = SharedSyncFields.Get(typeof(Bill), nameof(Bill.suspended)); // shared: Dubs Mint Menus watches it too (27 Nov)
                syncProduction =
                [
                    MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.repeatMode)),
                    MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.repeatCount)),
                    MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.targetCount)),
                    MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.unpauseWhenYouHave)),
                ];

                MpCompat.harmony.Patch(drawBillPreview,
                    prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreDrawBillPreview)),
                    finalizer: new HarmonyMethod(typeof(NiceBillTab), nameof(PostDrawBillPreview)));
            }
            catch (Exception e)
            {
                Log.Error($"MPCompat - Nice Bill Tab: patching the bill card watch failed (FIXES row 283): {e}");
            }
        }

        private static void PreDrawBillPreview(Bill bill, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || bill == null)
                return;

            MP.WatchBegin();
            __state = true;
            syncSuspended.Watch(bill);
            if (bill is Bill_Production)
                foreach (var field in syncProduction)
                    field.Watch(bill);
        }

        private static void PostDrawBillPreview(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }

        // FIXES row 275 (28 Oct 2026, live co-op): Nice Bill Tab adds bills outside Multiplayer's sync.
        // (1) Paste from the vanilla clipboard into a position ('Paste bill here' float menu, TabBillsDrawer.cs:421 and :784) goes through
        //     the private static InsertBill(SelTable, bill, index): 'bill.billStack = SelTable.billStack; SelTable.billStack.Bills.Insert(index, bill);'
        //     - a direct list insert on the clicking PC only. Now, in interface code, the cloned bill is sent BY VALUE (exposed, like
        //     Multiplayer's own synced BillStack.AddBill for pastes) with the table and the index; the command adds it on every PC
        //     through AddBill (Multiplayer gives the bill a real loadID there) and moves it to the index.
        // (2) 'Add recipe' (TryAddBillToQueue) calls 'selection.workTable.billStack.AddBill(val)' and only then SetMaterialToBill and
        //     AutoRenameBill on 'val'. Multiplayer sends the bill at the AddBill call, so the material filter and the name stayed on the
        //     clicking PC's local object, and SelectBill(val) selected that object, which no stack holds: its 'Details...' button
        //     (Bill_Production.GetBillDialog reads billStack.billGiver) threw the NRE of 19:56:13. Now, in interface code, that AddBill call
        //     is held back and sent when TryAddBillToQueue ends (material and name included), and a selection that points at the
        //     local object is removed; the real bill appears in the list when the command runs.
        // BWM pastes started from this tab go through BetterWorkbenchManagement.cs. Not covered: drag-reordering bills in this tab
        // (HandleBillDrop does Bills.Remove + Bills.Insert directly, also unsynced).
        private static FieldInfo selectionsField, selectedBillField;
        private static MethodInfo addBillMethod;
        [ThreadStatic] private static BillStack pendingStack;
        [ThreadStatic] private static Bill pendingBill;

        private static void PatchBillAdds()
        {
            try
            {
                var insertBill = AccessTools.DeclaredMethod("NiceBillTab.TabBillsDrawer:InsertBill", [typeof(Building_WorkTable), typeof(Bill), typeof(int)]);
                if (insertBill != null)
                {
                    // F.80 row 275 (InsertBill): the fork adds through BillStack.AddBill + Reorder, both synced by MP. The TryAddBillToQueue
                    // defer below stays with the fork: the fork only sets material and name before AddBill, it does not drop the selection
                    // of the local bill
                    if (!forkLoaded)
                    {
                        MpCompat.harmony.Patch(insertBill, prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreInsertBill)));
                        MP.RegisterSyncMethod(typeof(NiceBillTab), nameof(SyncedInsertBill)).ExposeParameter(1);
                    }
                }
                else
                    Log.Error("MPCompat - Nice Bill Tab: TabBillsDrawer.InsertBill not found - 'paste bill here' stays unsynced (FIXES row 275)");

                var tryAdd = AccessTools.DeclaredMethod("NiceBillTab.TabBillsDrawer:TryAddBillToQueue");
                addBillMethod = AccessTools.DeclaredMethod(typeof(BillStack), nameof(BillStack.AddBill), [typeof(Bill)]);
                selectionsField = AccessTools.DeclaredField("NiceBillTab.TabBillsDrawer:Selections");
                selectedBillField = AccessTools.DeclaredField("NiceBillTab.RecipeSelection:SelectedBill");
                if (tryAdd != null && addBillMethod != null)
                    MpCompat.harmony.Patch(tryAdd,
                        transpiler: new HarmonyMethod(typeof(NiceBillTab), nameof(DeferAddBillTranspiler)),
                        finalizer: new HarmonyMethod(typeof(NiceBillTab), nameof(SendDeferredBill)));
                else
                    Log.Error("MPCompat - Nice Bill Tab: TabBillsDrawer.TryAddBillToQueue not found - 'add recipe' keeps sending the bill before its material is set (FIXES row 275)");

                // Wave 2B: Utils.InsertBillBizarre (BWM PasteBillHere/PasteLinkTip) + Utils.TryAddBillToQueue (QueryCraft)
                var utilsInsertBizarre = AccessTools.DeclaredMethod("NiceBillTab.Utils:InsertBillBizarre",
                    new[] { typeof(Building_WorkTable), typeof(Action), typeof(int) });
                if (utilsInsertBizarre != null)
                {
                    MP.RegisterSyncMethod(typeof(NiceBillTab), nameof(SyncedMoveNewBillsTo));
                    MpCompat.harmony.Patch(utilsInsertBizarre,
                        prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreInsertBillBizarre)));
                }

                var utilsTryAdd = AccessTools.DeclaredMethod("NiceBillTab.Utils:TryAddBillToQueue",
                    new[] { typeof(ThingWithComps), typeof(RecipeDef), typeof(int), typeof(Map) });
                if (utilsTryAdd != null && addBillMethod != null)
                {
                    MpCompat.harmony.Patch(utilsTryAdd,
                        transpiler: new HarmonyMethod(typeof(NiceBillTab), nameof(DeferAddBillTranspiler)),
                        finalizer: new HarmonyMethod(typeof(NiceBillTab), nameof(SendDeferredBill)));
                }
            }
            catch (Exception e)
            {
                Log.Error($"MPCompat - Nice Bill Tab: patching the bill adds failed (FIXES row 275): {e}");
            }
        }

        private static bool PreInsertBillBizarre(Building_WorkTable workTable, Action act, int index)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (workTable == null || act == null)
                return false;
            // Run BWM paste action (which sends synced AddBill(s)) WITHOUT local pop/re-add, then sync moving newly appended bill(s) to index.
            int beforeCount = workTable.billStack?.Count ?? 0;
            act();
            SyncedMoveNewBillsTo(workTable, beforeCount, index);
            return false;
        }

        private static void SyncedMoveNewBillsTo(Building_WorkTable table, int beforeCount, int targetIndex)
        {
            var bills = table?.billStack?.Bills;
            if (bills == null || beforeCount < 0 || bills.Count <= beforeCount)
                return;
            int insertAt = Math.Max(0, Math.Min(targetIndex, beforeCount));
            if (insertAt == beforeCount)
            {
                shouldRefreshFilterField?.SetValue(null, true);
                return;
            }
            int addedCount = bills.Count - beforeCount;
            var added = new List<Bill>(addedCount);
            for (int i = beforeCount; i < bills.Count; i++)
                added.Add(bills[i]);
            bills.RemoveRange(beforeCount, addedCount);
            bills.InsertRange(insertAt, added);
            shouldRefreshFilterField?.SetValue(null, true);
        }

        private static bool PreInsertBill(Building_WorkTable SelTable, Bill bill, int index)
        {
            // lab switch row 275 (package G, 17 Nov): off = old behaviour
            if (LabOff.Row(275) || !MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (SelTable?.billStack != null && bill != null)
                SyncedInsertBill(SelTable, bill, index);
            return false;
        }

        // Synced (bill exposed): runs on every PC inside the command.
        private static void SyncedInsertBill(Building_WorkTable table, Bill bill, int index)
        {
            var stack = table?.billStack;
            if (stack == null || bill == null)
                return;

            stack.AddBill(bill); // inside a command: runs directly, Multiplayer's AddBill prefix replaces the negative interface loadID
            var bills = stack.Bills;
            bills.Remove(bill);
            bills.Insert(index < 0 ? 0 : index > bills.Count ? bills.Count : index, bill);
        }

        private static IEnumerable<CodeInstruction> DeferAddBillTranspiler(IEnumerable<CodeInstruction> insts)
        {
            var replacement = AccessTools.DeclaredMethod(typeof(NiceBillTab), nameof(DeferAddBill));
            var replaced = 0;
            foreach (var inst in insts)
            {
                if ((inst.opcode == System.Reflection.Emit.OpCodes.Callvirt || inst.opcode == System.Reflection.Emit.OpCodes.Call) && inst.operand is MethodInfo m && m == addBillMethod)
                {
                    inst.opcode = System.Reflection.Emit.OpCodes.Call;
                    inst.operand = replacement;
                    replaced++;
                }
                yield return inst;
            }

            if (replaced != 1)
                Log.Error($"MPCompat - Nice Bill Tab: TryAddBillToQueue has {replaced} BillStack.AddBill calls, expected 1 (FIXES row 275)");
        }

        private static void DeferAddBill(BillStack stack, Bill bill)
        {
            // lab switch row 275 (package G, 17 Nov): off = old behaviour
            if (!LabOff.Row(275) && MP.IsInMultiplayer && MP.InInterface && pendingBill == null)
            {
                pendingStack = stack;
                pendingBill = bill;
                return;
            }
            stack.AddBill(bill);
        }

        private static void SendDeferredBill()
        {
            var stack = pendingStack;
            var bill = pendingBill;
            pendingStack = null;
            pendingBill = null;
            if (stack == null || bill == null)
                return;

            stack.AddBill(bill); // synced by Multiplayer (bill exposed), now with the material filter and the name

            if (selectionsField?.GetValue(null) is IList selections && selectedBillField != null)
                for (var i = selections.Count - 1; i >= 0; i--)
                    if (selections[i] != null && ReferenceEquals(selectedBillField.GetValue(selections[i]), bill))
                        selections.RemoveAt(i);
        }

        private static void CollectGhost(Pawn __result)
        {
            if (depth > 0 && __result != null)
                (ghosts ??= new List<Pawn>()).Add(__result);
        }

        private static void SaveIds(out State __state)
        {
            __state = null;
            if (depth++ > 0) return;
            (ghosts ??= new List<Pawn>()).Clear();
            var ids = Current.Game?.uniqueIDsManager;
            if (ids == null) return;
            // F.80 row 143: the fork's GetMechStats restores the unique-id counters and the random state itself, so with it only the
            // row 159 part (ghost pawns out of PsiTech / Big and Small, nextTrackerId) stays here. LabOff row 143 on the stock dll = control arm
            var idsToo = !forkLoaded && !LabOff.Row(143);
            var state = new State { ids = idsToo ? idFields.Select(f => (int)f.GetValue(ids)).ToArray() : null };
            // Live Gauntlet Run 2 fix (28 Dec 2026): during Game.LoadGame() on a joining client, GetMechStats creates throwaway
            // stat pawns whose equipped gear got positive synced IDs and registered into Multiplayer.game.thingsById &
            // ScribeUtil.sharedCrossRefs via ThingOwnerAdd.Postfix, leaving phantom collisions after counter rollback.
            // Routing GetMechStats allocations to local negative IDs in MP keeps ThingsById/sharedCrossRefs 100% clean (stock + fork).
            if (MP.IsInMultiplayer && !LabOff.Row(143) && useLocalIdsOverrideField != null)
            {
                state.prevLocalIds = (bool)useLocalIdsOverrideField.GetValue(null);
                useLocalIdsOverrideField.SetValue(null, true);
                state.setLocalIds = true;
            }
            __state = state;
            ResolveOtherMods();
            var psiManager = PsiManager();
            if (psiManager != null)
                __state.psiNextTrackerId = (int)psiNextTrackerIdField.GetValue(psiManager);
            if (idsToo)
            {
                Rand.PushState();
                __state.pushedRand = true;
            }
        }

        private static void RestoreIds(State __state)
        {
            depth--;
            if (__state == null) return;
            try
            {
                if (__state.pushedRand && (UnityData.IsInMainThread || MP.IsInMultiplayer))
                    Rand.PopState();
                var ids = Current.Game?.uniqueIDsManager;
                if (ids == null) return;
                int thingIdsTaken = 0;
                for (int i = 0; __state.ids != null && i < idFields.Length; i++)
                {
                    if (idFields[i].Name == "nextThingID")
                        thingIdsTaken = (int)idFields[i].GetValue(ids) - __state.ids[i];
                    idFields[i].SetValue(ids, __state.ids[i]);
                }

                if (!logged && thingIdsTaken > 0)
                {
                    logged = true;
                    Log.Message($"MPCompat - Nice Bill Tab: a mech stat pawn took {thingIdsTaken} thing id(s); every unique-id counter and the random state were put back (FIXES row 143)");
                }

                if (ghosts == null || ghosts.Count == 0) return;
                try
                {
                    var ghostSet = new HashSet<Pawn>(ghosts, ReferenceEqualityComparer<Pawn>.Instance);
                    int psiTrackers = 0, psiIds = 0, bsEntries = 0;
                    var psiManager = PsiManager();
                    if (psiManager != null)
                    {
                        if (psiTrackersField.GetValue(psiManager) is IDictionary trackers)
                            psiTrackers = RemoveKeys(trackers, ghostSet);
                        if (__state.psiNextTrackerId != int.MinValue)
                        {
                            psiIds = (int)psiNextTrackerIdField.GetValue(psiManager) - __state.psiNextTrackerId;
                            psiNextTrackerIdField.SetValue(psiManager, __state.psiNextTrackerId);
                        }
                    }

                    if (bsCachePawnField != null)
                        bsEntries = RemoveBigAndSmall(ghostSet);

                    if (!otherModsLogged && (psiTrackers > 0 || psiIds != 0 || bsEntries > 0))
                    {
                        otherModsLogged = true;
                        Log.Message($"MPCompat - Nice Bill Tab: {ghosts.Count} mech stat pawn(s) removed from other mods: PsiTech {psiTrackers} tracker(s), nextTrackerId put back by {psiIds}; Big and Small {bsEntries} cache / queue entr(ies) (FIXES row 159)");
                    }
                }
                catch (Exception e)
                {
                    if (!otherModsLogged)
                    {
                        otherModsLogged = true;
                        Log.Error($"MPCompat - Nice Bill Tab: removing the mech stat pawns from other mods failed (FIXES row 159): {e}");
                    }
                }
                finally
                {
                    ghosts.Clear();
                }
            }
            finally
            {
                if (__state.setLocalIds && useLocalIdsOverrideField != null)
                    useLocalIdsOverrideField.SetValue(null, __state.prevLocalIds);
            }
        }

        private static void ResolveOtherMods()
        {
            if (otherModsResolved) return;
            otherModsResolved = true;

            psiManagerType = AccessTools.TypeByName("PsiTech.Utility.PsiTechManager");
            if (psiManagerType != null)
            {
                psiNextTrackerIdField = AccessTools.Field(psiManagerType, "nextTrackerId");
                psiTrackersField = AccessTools.Field(psiManagerType, "trackers");
                if (psiNextTrackerIdField?.FieldType != typeof(int) || psiTrackersField == null)
                {
                    Log.Error("MPCompat - Nice Bill Tab: PsiTech.Utility.PsiTechManager has no int nextTrackerId / trackers - PsiTech part of FIXES row 159 off");
                    psiManagerType = null;
                }
            }

            var bsCacheType = AccessTools.TypeByName("BigAndSmall.BSCache");
            var bsComponentType = AccessTools.TypeByName("BigAndSmall.BigAndSmallCache");
            var dictCacheOpen = AccessTools.TypeByName("BigAndSmall.DictCache`2");
            if (bsCacheType != null && bsComponentType != null)
            {
                bsCachePawnField = AccessTools.Field(bsCacheType, "pawn");
                // Legacy layout only. Big and Small of 10 Dec 2026 keeps the cache in an injected pawn field: it has no
                // DictCache<,> / JunkCache / ScribedCache, so these three stay null there and RemoveBigAndSmall skips them.
                if (dictCacheOpen != null)
                {
                    var dictCacheType = dictCacheOpen.MakeGenericType(typeof(Pawn), bsCacheType);
                    bsScribedCacheProp = AccessTools.Property(bsComponentType, "ScribedCache");
                    bsDictCacheProp = AccessTools.Property(dictCacheType, "Cache");
                    bsJunkCacheField = AccessTools.Field(dictCacheType, "JunkCache");
                }
                bsRefreshQueueField = AccessTools.Field(bsComponentType, "refreshQueue");
                bsCurrentlyQueuedField = AccessTools.Field(bsComponentType, "currentlyQueued");
                bsSchedulePostField = AccessTools.Field(bsComponentType, "schedulePostUpdate");
                bsScheduleFullField = AccessTools.Field(bsComponentType, "scheduleFullUpdate");
                bool legacyMissing = dictCacheOpen != null && (bsScribedCacheProp == null || bsDictCacheProp == null || bsJunkCacheField == null);
                if (bsCachePawnField == null || legacyMissing
                    || bsRefreshQueueField == null || bsCurrentlyQueuedField == null || bsSchedulePostField == null || bsScheduleFullField == null)
                {
                    Log.Error("MPCompat - Nice Bill Tab: a Big and Small member is missing - Big and Small part of FIXES row 159 off");
                    bsCachePawnField = null;
                }
            }
        }

        private static object PsiManager()
        {
            if (psiManagerType == null || Current.Game?.components == null) return null;
            foreach (var component in Current.Game.components)
                if (psiManagerType.IsInstanceOfType(component))
                    return component;
            return null;
        }

        private static int RemoveKeys(IDictionary dict, HashSet<Pawn> ghostSet)
        {
            var remove = dict.Keys.OfType<Pawn>().Where(ghostSet.Contains).ToList();
            foreach (var pawn in remove)
                dict.Remove(pawn);
            return remove.Count;
        }

        private static bool IsGhostCache(object cache, HashSet<Pawn> ghostSet) =>
            cache != null && bsCachePawnField.GetValue(cache) is Pawn p && ghostSet.Contains(p);

        private static int RemoveFromSet(object set, HashSet<Pawn> ghostSet)
        {
            if (set == null) return 0;
            var remove = ((IEnumerable)set).Cast<object>().Where(c => IsGhostCache(c, ghostSet)).ToList();
            var removeMethod = set.GetType().GetMethod("Remove");
            foreach (var cache in remove)
                removeMethod.Invoke(set, [cache]);
            return remove.Count;
        }

        private static int RemoveBigAndSmall(HashSet<Pawn> ghostSet)
        {
            int n = 0;
            n += RemoveFromSet(bsScribedCacheProp?.GetValue(null), ghostSet);
            if (bsDictCacheProp?.GetValue(null) is IDictionary cache) n += RemoveKeys(cache, ghostSet);
            if (bsJunkCacheField?.GetValue(null) is IDictionary junk) n += RemoveKeys(junk, ghostSet);
            n += RemoveFromSet(bsCurrentlyQueuedField.GetValue(null), ghostSet);
            foreach (var field in new[] { bsSchedulePostField, bsScheduleFullField })
                if (field.GetValue(null) is IDictionary byTick)
                    foreach (var set in byTick.Values)
                        n += RemoveFromSet(set, ghostSet);
            if (bsRefreshQueueField.GetValue(null) is Queue<Pawn> queue)
            {
                var keep = queue.Where(p => !ghostSet.Contains(p)).ToList();
                n += queue.Count - keep.Count;
                queue.Clear();
                foreach (var p in keep) queue.Enqueue(p);
            }
            return n;
        }

        private sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
        {
            public static readonly ReferenceEqualityComparer<T> Instance = new();
            public bool Equals(T x, T y) => ReferenceEquals(x, y);
            public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
    }
}
