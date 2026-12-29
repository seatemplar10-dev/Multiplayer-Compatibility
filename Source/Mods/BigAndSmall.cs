using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Big and Small - Framework by RedMattis</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2925432336"/>
    /// <see href="https://github.com/RedMattis/BigSmall_Framework"/>
    /// <remarks>
    /// Written against BigAndSmall.dll from 1.6/Base (the folder 1.7 falls back to), sha256 c774509634b8...
    /// Why the mod desyncs in Multiplayer as shipped (the join-point reload is the trigger: host and existing
    /// clients reload their own save, a joiner loads the host's save in a fresh process):
    /// 1. BS.internalTick (+Tick10/Tick100) is a process-lifetime static, advanced once per
    ///    BigAndSmallCache.GameComponentTick, never saved and never reset on load. BigAndSmallCache runs
    ///    SlowUpdate when it is a multiple of 100 (refresh queue every 5th, gene override pass every 4th,
    ///    jesus mode every 10th), so host and joiner run them at different game ticks after a join.
    ///    Fix: the counter is written into the MP save and restored on load (0 when the key is absent).
    /// 2. BigAndSmallCache.globalRandNum (set every SlowUpdate) decides raid infiltrators in
    ///    GeneratePawns_Patch.TrySetInfiltrator and whether Rand.Range is called there. Not saved either.
    ///    Fix: saved as raw float bits with the counter, default 1 (its initializer) when absent.
    /// 3. refreshQueue and frequentUpdateGenes are statics that survive the reload, so the host keeps
    ///    pre-reload Pawn/Gene objects (refresh / Notify_GenesChanged on stale objects) while a joiner
    ///    starts empty; regenerationAttempted (one-shot cache wipe on an exception) likewise.
    ///    Fix: reset in a Game.LoadGame prefix, before anything of the new game is loaded.
    /// 4. The refresh queue is filled from DictCache.Cache.Values, a ConcurrentDictionary whose order depends
    ///    on its bucket growth, which depends on its lock count = Environment.ProcessorCount by default.
    ///    Two PCs with different core counts refresh pawns in a different order (DelayedUpdate adds/removes
    ///    hediffs, drops apparel, repairs apparel by elapsed time). Fix: refill sorted by thingIDNumber.
    /// 5. HumanoidPawnScaler.GetInvalidateLater (called from simulation on every hediff add/remove, equip,
    ///    gene change and SlowUpdate) picks "refresh in N ticks" or "refresh now" from TickManager.Paused
    ///    (MP patches it to the VIEWED map's speed, vanilla when the world view is open) and
    ///    TickManager.NotPlaying (this player's escape menu is open). Fix: in MP, paused = the synced
    ///    CurTimeSpeed of the executing context and NotPlaying = false.
    /// 6. DictCache&lt;Pawn, BSCache&gt;.JunkCache is a static that is never cleared (BigAndSmallCache.ExposeData
    ///    clears DictCache.Cache only), and Pawn equality is def + thingIDNumber, so after a reload the host's
    ///    lookups for a reloaded pawn hit the cache object of the PRE-reload Pawn. GetCacheInner returns it
    ///    without "new entry", GetCache then skips CheckForScribedEntry (always for canRegenerate, and for a
    ///    junk entry that was regenerated since), so the refresh that gets scheduled is for the stale Pawn:
    ///    the host's DelayedUpdate (forced hediffs, apparel, genes, traits) runs on a ghost object, the joiner's
    ///    on the real pawn. Seen in lab run mp18: the VQE inventor (Genetron_GameComponent.inventor, gene
    ///    guy762_statgene_PsyHarmonize) got guy762_Hediff_PsyHarmonize on the arbiter 101 ticks after the join,
    ///    never on the host. Metamorphosis.pawnsQueuedForMorphing (HashSet of Pawn) has the same shape.
    ///    Fix: both cleared in the Game.LoadGame prefix.
    /// 7. Interface (render, UI) calls of HumanoidPawnScaler.GetCache create, register and refresh caches and
    ///    schedule simulation work (DelayedUpdate) on the machine that draws - a graphical host, never the
    ///    headless arbiter. Fix: in MP, while MP.InInterface, GetCache is read only (the existing cache or the
    ///    default one) and ShedueleForceRegenerate is skipped.
    /// 8. The Gene.ExposeData postfix registers every gene with a frequent-update extension into
    ///    frequentUpdateGenes with its current Active value, also when SAVING - only the host saves (join
    ///    points, autosaves). Fix: in MP, a save leaves frequentUpdateGenes as it was.
    /// 9. FIXES row 192 (26 Oct 2026): ScribedCache kept entries of pawns that exist on one PC only or no longer at all:
    ///    the multifaction starting-pawn page's pawns (generated on the joiner only, under ProgramState.Entry, so
    ///    MP.InInterface is false; GeneratePawns_Patch registers all 8) and a SendPawn pawn's junk entry made while its
    ///    command rebuilt it ("Human-4" on the host: Multiplayer renumbers the pawn only at the end of cross-ref
    ///    resolution). Lab round 1: ScribedCache 433 (host) vs 438 (joiner) at the first checkpoint after a Settle.
    ///    The page keeps B&S's normal caches (they shape the starting pawns: size, gear limits, race); in MP every save
    ///    first drops entries whose pawn has a negative thing id or no longer carries the entry's id, and entries
    ///    without a pawn whose id ends in a negative number. The set is then rebuilt sorted by the entry's id (ordinal,
    ///    stable): lab run r192_S2_1 had the same 432 entries on both PCs but the joiner's rebuilt pawns in another order
    ///    (Human33170 before Human33166). B&S finds entries by id only (CheckForScribedEntry), so the order is not read.
    /// 10. FIXES row 248 (27 Oct 2026): after the Settle pages send, the issuer still holds its page pawns (negative ids)
    ///    in DictCache.Cache / JunkCache, ScribedCache, the refresh queue (whose sorted refill puts them first) and the
    ///    scheduled refreshes. The SendPawn commands rebuild each pawn with its page id (renumbered only at the end of
    ///    cross-ref resolution), so on the issuer only its lookups hit the page pawn's entry (CheckForScribedEntry
    ///    matches ScribedCache by ThingID: lab run rgC6g_1, ScribedCache alone left, two Settle pawns still split). Lab run t6soak_1: a Settle pawn's
    ///    first refresh ran 29 ticks apart, so its saved apparent age differed in the last float bit (t4, t5).
    ///    Fix: in MP, a prefix on our Multiplayer build's FactionSidebar.RestoreGameStateAfterPages (pages sent or
    ///    closed, issuer only, before any command of the Settle runs) drops every page pawn from those places.
    /// 11. FIXES row 420 (17 Nov 2026): the Settle starting-pawn page holds a page pawn (negative id, e.g. a Character Editor
    ///    pawn with many xenogenes) on the joiner only. B&amp;S's BSCache.ScheduleUpdate(1) queues a DelayedUpdate for it, which
    ///    runs inside BigAndSmallCache.GameComponentTick (world tick), adds hediffs (new ids) and draws world Rand on that
    ///    PC only: "Wrong random state for the world". Row 248's cleanup only wins if Next is clicked before that tick.
    ///    Fix: in MP, BSCache.DelayedUpdate is skipped for a page pawn, and so is the forced GetCache(forceRefresh) of the
    ///    full-update schedule while GameComponentTick runs. One log line per pawn. LabOff row 420 = old behaviour.
    ///    v2 (17 Nov, lab run r420f2): with the skip, the HOST alone refreshed the settled pawn's genes 245 ticks after the
    ///    Settle. Whether BSCache.DelayedUpdate calls RefreshAllGenes depends on B&amp;S state that is per PC and not saved
    ///    (GeneCache.globalCache, the cache's genesActivated / genesDeactivated lists, caches made while the pawn still had
    ///    its page id). So after the synced FactionCreator.SendPawn command, on every PC, all of that is dropped for the
    ///    sent pawn and one forced GetCache builds it again: both PCs queue the same DelayedUpdate for the next BS tick.
    ///    v3 (18 Nov, lab run hc76): a pawn sent in parts (our Multiplayer's row 421, FactionCreator.SendPawnPart) gets the
    ///    same rebuild after the part command that stores it.
    /// Everything is MP only: outside a session nothing is written to saves and nothing changes.
    /// Not handled here: unsynced UI actions (drafted-pawn toggles, gene picker dialog, resource
    /// sliders, recolor window), and stale pre-reload Pawns that other mods' statics hand to Big and Small.
    /// </remarks>
    [MpCompatFor("RedMattis.BetterPrerequisites")]
    public class BigAndSmall
    {
        private const string LogPrefix = "[MPCompat - Big and Small] ";
        private const string TickKey = "MpCompat_BS_internalTick";
        private const string RandBitsKey = "MpCompat_BS_globalRandNumBits";
        // BigAndSmallCache.globalRandNum's field initializer.
        private const float DefaultGlobalRandNum = 1f;
        private static readonly int DefaultRandBits = BitConverter.SingleToInt32Bits(DefaultGlobalRandNum);

        // BigAndSmall.BS
        private static FieldInfo internalTickField;
        private static FieldInfo internalTick10Field;
        private static FieldInfo internalTick100Field;

        // BigAndSmall.BigAndSmallCache
        private static FieldInfo globalRandNumField;
        private static FieldInfo regenerationAttemptedField;
        private static FieldInfo refreshQueueField;
        private static FieldInfo frequentUpdateGenesField;

        // BigAndSmall.DictCache<Pawn, BSCache> and BigAndSmall.Metamorphosis
        private static FieldInfo junkCacheField;
        private static FieldInfo pawnsQueuedForMorphingField;

        // Interface read-only GetCache
        private static Func<object> pawnCacheGetter; // legacy layout only (DictCache<Pawn, BSCache>.Cache)
        private static Func<Pawn, object> injectedCacheReader; // 10 Dec 2026 layout only (injected field Pawn.BSPawnCache)
        private static FieldInfo defaultCacheField;
        private static ConstructorInfo bsCacheCtor;

        // Row 192 save-time purge (point 9)
        private static PropertyInfo scribedCacheProp;
        private static FieldInfo bsCachePawnField, bsCacheIdField;
        private static int purgeLogged;

        public BigAndSmall(ModContentPack mod)
        {
            PatchTickCounter();
            PatchRefreshOrder();
            PatchInvalidateLater();
            PatchStaleCaches();
            PatchInterfaceReadOnly();
            PatchRotDrawModeNullGuard();
            PatchGeneSaveHook();
            PatchSettlePages();
            PatchAutoPregnancyToggle();
            PatchDeterministicSchedules();
            PatchDelayedUpdateFaction();
            PatchWaveB1Fixes();
            // lab switch row 420 (17 Nov): off = old behaviour
            if (!LabOff.Row(420))
                PatchPagePawnTick();
            // F.80 row 422: the fork has no gene cache wipe in ClearSessionData (one wipe in BigAndSmallCache.ExposeData on load). It adds
            // no member, so it carries the marker class BigAndSmall.SeaForkRows (Rows contains "422")
            if (!ForkDetect.HasRow("Big and Small", "BigAndSmall.SeaForkRows", "422"))
                PatchGeneCacheGuard();
        }

        #region Auto Pregnancy gizmo toggle (row 494)

        // FIXES row 494 (27 Nov 2026). BigAndSmall.AutoPregnancy (a TickdownGene) yields a Command_Action whose action is
        // ToggleAutoPregnancy (AutoPregnancy.cs:129), which runs autoPregDisabled = !autoPregDisabled (:119). The field is saved (:136)
        // and read by TickEvent (:42). Nothing synced it, so a click flipped it on the clicking PC only. TickdownGene has no gizmo
        // and AutoPregnancy has no other one. Fix: the method is a registered sync method (Gene target, like
        // BMT_PollutedLands.Gene_AddHediffWithInterval:Pain). LabOff row 494 = old behaviour.
        private static void PatchAutoPregnancyToggle()
        {
            if (LabOff.Row(494))
            {
                Log.Message($"{LogPrefix}row 494: Auto Pregnancy gizmo toggle sync OFF (lab switch)");
                return;
            }
            var method = AccessTools.DeclaredMethod("BigAndSmall.AutoPregnancy:ToggleAutoPregnancy");
            if (method == null)
            {
                Log.Warning($"{LogPrefix}FIXES row 494: AutoPregnancy.ToggleAutoPregnancy not found, not synced");
                return;
            }
            MP.RegisterSyncMethod(method);
            Log.Message($"{LogPrefix}row 494: Auto Pregnancy gizmo toggle synced");
        }

        #endregion

        #region Gene cache thread guard (row 422)

        // FIXES row 422 (18 Nov 2026). Cause:
        //  - Big and Small keeps "gene turned off" state in one static table, GeneCache.globalCache
        //    (GeneCache.cs:8), read by the simulation (BSCache.cs:427-442, OverrideAllConflictingTranspiler.cs:14-19).
        //  - HumanoidPawnScaler.GetCacheUltraSpeed tests a per-THREAD int against BigAndSmallCache.gameInt (HumanoidPawnScaler.cs:38-40)
        //    and then runs ClearSessionData, whose last line is the GLOBAL wipe GeneCache.ClearCaches() (:67, GeneCache.cs:22-25).
        //  - The draw patches call it on job threads (BSCacheExtensions.cs:49, ParallelGetPreRenderResults_Patch.cs:56), up to 32 times
        //    per load, when each thread first draws a pawn: a wipe at a PC-specific moment, then a RefreshAllGenes on that PC only.
        // ClearSessionData (HumanoidPawnScaler.cs:63-68), per thread: _tDictCache?.Clear(); threadGameInt = gameInt; _tDictCache = new ...;
        // global: GeneCache.ClearCaches() (globalCache.Clear()).
        // Fix: a prefix on GetCacheUltraSpeed does the per-thread part itself and skips the global wipe; PreLoadGame does the one
        // wipe on every PC. LabOff row 422 = old behaviour (the OFF line is still logged). Sources: decomp_lab/BigAndSmall
        // HumanoidPawnScaler.cs:28-29,38-40,63-68; GeneCache.cs:8,22-25; BigAndSmallCache.cs:26,85-87.

        private const int Row422LogMax = 5;
        [ThreadStatic] private static int guardSeenGameInt;
        [ThreadStatic] private static bool guardQuiet;
        private static int guardLogCount;
        private static int guardSelfTestHits;
        private static bool guardSelfTestDone;
        private static Func<int> guardGameInt;
        private static FieldInfo guardThreadGameIntField, guardTDictCacheField;
        private static FieldInfo guardGlobalCacheField;
        private static MethodInfo guardUltraSpeed;

        private static void PatchGeneCacheGuard()
        {
            try
            {
                var cacheType = AccessTools.TypeByName("BigAndSmall.BigAndSmallCache");
                var scalerType = AccessTools.TypeByName("BigAndSmall.HumanoidPawnScaler");
                var geneCacheType = AccessTools.TypeByName("BigAndSmall.GeneCache");
                var gameIntField = cacheType == null ? null : AccessTools.Field(cacheType, "gameInt");
                if (gameIntField == null || gameIntField.FieldType != typeof(int) || !gameIntField.IsStatic)
                {
                    Log.Warning("[MPCompat] FIXES row 422: BigAndSmallCache.gameInt not found, gene cache thread guard skipped");
                    return;
                }
                guardThreadGameIntField = scalerType == null ? null : AccessTools.Field(scalerType, "threadGameInt");
                if (guardThreadGameIntField == null || guardThreadGameIntField.FieldType != typeof(int))
                {
                    Log.Warning("[MPCompat] FIXES row 422: HumanoidPawnScaler.threadGameInt not found, gene cache thread guard skipped");
                    return;
                }
                guardGlobalCacheField = geneCacheType == null ? null : AccessTools.Field(geneCacheType, "globalCache");
                guardTDictCacheField = AccessTools.Field(scalerType, "_tDictCache");
                if (guardTDictCacheField == null || !typeof(IDictionary).IsAssignableFrom(guardTDictCacheField.FieldType))
                {
                    // 10 Dec 2026 layout (cache = injected pawn field): no _tDictCache and no caller of ClearSessionData, so no thread wipe to guard.
                    // guardGlobalCacheField is still resolved above so PreLoadGame clears GeneCache.globalCache on /joinpoint reloads.
                    Log.Message("[MPCompat] FIXES row 422: HumanoidPawnScaler._tDictCache not found (injected pawn cache layout), gene cache thread guard not needed");
                    return;
                }
                if (guardGlobalCacheField == null || guardGlobalCacheField.GetValue(null) is not IDictionary)
                {
                    Log.Warning("[MPCompat] FIXES row 422: GeneCache.globalCache not found, gene cache thread guard skipped");
                    return;
                }
                guardUltraSpeed = scalerType == null ? null
                    : AccessTools.DeclaredMethod(scalerType, "GetCacheUltraSpeed", new[] { typeof(Pawn), typeof(bool) });
                if (guardUltraSpeed == null)
                {
                    Log.Warning("[MPCompat] FIXES row 422: HumanoidPawnScaler.GetCacheUltraSpeed(Pawn, bool) not found, gene cache thread guard skipped");
                    return;
                }
                var tickMethod = AccessTools.DeclaredMethod(cacheType, nameof(GameComponent.GameComponentTick));
                if (tickMethod == null)
                {
                    Log.Warning("[MPCompat] FIXES row 422: BigAndSmallCache.GameComponentTick not found, gene cache thread guard skipped");
                    return;
                }
                guardGameInt = System.Linq.Expressions.Expression.Lambda<Func<int>>(
                    System.Linq.Expressions.Expression.Field(null, gameIntField)).Compile();

                MpCompat.harmony.Patch(guardUltraSpeed, prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreGetCacheUltraSpeed)));
                MpCompat.harmony.Patch(tickMethod, prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreGuardSelfTest)));
            }
            catch (Exception e)
            {
                guardGameInt = null;
                Log.Warning($"[MPCompat] FIXES row 422: gene cache thread guard not installed: {e}");
            }
        }

        // Runs on every thread that draws a pawn. Never throws.
        private static bool PreGetCacheUltraSpeed()
        {
            var getGameInt = guardGameInt;
            if (getGameInt == null)
                return true;
            try
            {
                bool off = LabOff.Row(422);
                int gameInt = getGameInt();
                if (guardSeenGameInt == gameInt || !MP.IsInMultiplayer)
                    return true;

                guardSeenGameInt = gameInt;
                if ((int)guardThreadGameIntField.GetValue(null) == gameInt)
                    return true; // Big and Small already reset this thread: the original skips the wipe anyway

                var table = (IDictionary)guardGlobalCacheField.GetValue(null);
                int entries = table.Count;
                int thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                int tick = Find.TickManager?.TicksGame ?? -1;
                if (off)
                {
                    LogGuardOff(thread, entries, tick); // the original runs ClearSessionData including the global wipe
                    return true;
                }

                // The per-thread part of ClearSessionData, without GeneCache.ClearCaches().
                var oldDict = guardTDictCacheField.GetValue(null) as IDictionary;
                oldDict?.Clear();
                guardThreadGameIntField.SetValue(null, gameInt);
                guardTDictCacheField.SetValue(null, Activator.CreateInstance(guardTDictCacheField.FieldType));

                if (guardQuiet)
                    System.Threading.Interlocked.Increment(ref guardSelfTestHits);
                else if (System.Threading.Interlocked.Increment(ref guardLogCount) <= Row422LogMax)
                    Log.Message($"FIXES row 422: gene cache wipe by thread {thread} stopped (entries kept {entries}, tick {tick})");
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat] FIXES row 422: gene cache thread guard fault: {e.Message}");
            }
            return true;
        }

        // Row 422 OFF: the wipe is left to Big and Small, one line for the first few.
        private static void LogGuardOff(int thread, int entries, int tick)
        {
            if (System.Threading.Interlocked.Increment(ref guardLogCount) <= Row422LogMax)
                Log.Warning($"FIXES row 422 OFF: gene cache wiped by thread {thread} (entries lost {entries}, tick {tick})");
        }

        // Once per game load on each PC, from the first BigAndSmallCache.GameComponentTick that finds a spawned pawn.
        private static void PreGuardSelfTest()
        {
            if (guardGameInt == null || guardSelfTestDone || !MP.IsInMultiplayer || LabOff.Row(422))
                return;
            try
            {
                Pawn pawn = null;
                foreach (var map in Find.Maps)
                {
                    foreach (var p in map.mapPawns.AllPawnsSpawned)
                    {
                        pawn = p;
                        break;
                    }
                    if (pawn != null) break;
                }
                if (pawn == null)
                    return; // try again next tick
                guardSelfTestDone = true;

                var table = (IDictionary)guardGlobalCacheField.GetValue(null);
                var marker = new Gene();
                table[marker] = null;
                string why = null;
                try
                {
                    guardSelfTestHits = 0;
                    Exception fault = null;
                    var thread = new System.Threading.Thread(() =>
                    {
                        guardQuiet = true;
                        try { guardUltraSpeed.Invoke(null, new object[] { pawn, false }); }
                        catch (Exception e) { fault = e; }
                    });
                    thread.IsBackground = true;
                    thread.Start();
                    if (!thread.Join(10000)) why = "test thread did not finish in 10 s";
                    else if (fault != null) why = "test thread threw " + (fault.InnerException ?? fault).GetType().Name;
                    else if (!table.Contains(marker)) why = "marker entry was wiped";
                    else if (guardSelfTestHits != 1) why = $"guard ran {guardSelfTestHits} times on the test thread, expected 1";
                }
                finally
                {
                    table.Remove(marker);
                }
                if (why == null)
                    Log.Message("FIXES row 422: gene cache thread guard self-test PASS");
                else
                    Log.Warning($"FIXES row 422: gene cache thread guard self-test FAIL ({why})");
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat] FIXES row 422: gene cache thread guard self-test fault: {e.Message}");
            }
        }

        #endregion

        #region Page pawn in tick (point 11, row 420)

        [ThreadStatic] private static bool inBsTick;
        private static readonly HashSet<int> pagePawnSkipLogged = new HashSet<int>();
        private static int pagePawnSkipCount;

        private static void PatchPagePawnTick()
        {
            var cacheType = FindType("BigAndSmall.BigAndSmallCache");
            var bsCacheType = FindType("BigAndSmall.BSCache");
            var scalerType = FindType("BigAndSmall.HumanoidPawnScaler");
            var getCache = AccessTools.DeclaredMethod(scalerType, "GetCache",
                               new[] { typeof(Pawn), typeof(bool), typeof(bool), typeof(int), typeof(bool) })
                           ?? throw new MissingMethodException(scalerType.FullName, "GetCache(Pawn, bool, bool, int, bool)");
            MpCompat.harmony.Patch(GetDeclaredMethod(bsCacheType, "DelayedUpdate"),
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreDelayedUpdate)));
            MpCompat.harmony.Patch(GetDeclaredMethod(cacheType, nameof(GameComponent.GameComponentTick)),
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreBsTick)),
                finalizer: new HarmonyMethod(typeof(BigAndSmall), nameof(FinalBsTick)));
            MpCompat.harmony.Patch(getCache, prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreGetCacheInTick)));

            // v2: the same B&S state for a Settle pawn on every PC, right after the synced SendPawn command.
            bsGetCache = getCache;
            geneGlobalCacheField = AccessTools.Field(FindType("BigAndSmall.GeneCache"), "globalCache");
            scalerTCacheField = AccessTools.Field(scalerType, "_tCache");
            scalerTDictCacheField = AccessTools.Field(scalerType, "_tDictCache");
            var sendPawn = AccessTools.Method("Multiplayer.Client.Factions.FactionCreator:SendPawn")
                           ?? AccessTools.Method("Multiplayer.Client.FactionCreator:SendPawn");
            if (sendPawn == null || geneGlobalCacheField?.GetValue(null) is not IDictionary)
            {
                Log.Warning("[MPCompat] FIXES row 420: FactionCreator.SendPawn or GeneCache.globalCache not found: Settle pawns keep their per-PC Big and Small state");
                return;
            }
            MpCompat.harmony.Patch(sendPawn, postfix: new HarmonyMethod(typeof(BigAndSmall), nameof(PostSendPawn)));

            // v3 (18 Nov, lab run hc76): our Multiplayer's row 421 sends a pawn over one command's size as SendPawnPart commands.
            // The last part reads the pawn and stores it without SendPawn, so the v2 rebuild never ran for it: the client alone
            // refreshed the Character Editor pawn's genes 1 s after the Settle ("Wrong random state for the world", trace 722).
            // Same rebuild after the part command that stored a new pawn.
            var sendPawnPart = AccessTools.Method("Multiplayer.Client.Factions.FactionCreator:SendPawnPart");
            pawnStoreField = AccessTools.Field(sendPawn.DeclaringType, "pawnStore");
            if (sendPawnPart == null)
                return; // a Multiplayer build without row 421: every pawn goes through SendPawn
            if (pawnStoreField == null)
            {
                Log.Warning("[MPCompat] FIXES row 420 v3: FactionCreator.pawnStore not found: a Settle pawn sent in parts keeps its per-PC Big and Small state");
                return;
            }
            MpCompat.harmony.Patch(sendPawnPart,
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreSendPawnPart)),
                postfix: new HarmonyMethod(typeof(BigAndSmall), nameof(PostSendPawnPart)));
        }

        private static FieldInfo pawnStoreField;

        private static IList StoredPawns(int playerId) => (pawnStoreField.GetValue(null) as IDictionary)?[playerId] as IList;

        private static void PreSendPawnPart(int playerId, out int __state) => __state = StoredPawns(playerId)?.Count ?? 0;

        // Runs on every PC for each part command; only the part that stored a new pawn (the last one, in order) acts.
        // The issuer's intercepted call stores nothing, so the count does not change there.
        private static void PostSendPawnPart(int playerId, int __state)
        {
            var pawns = StoredPawns(playerId);
            if (pawns != null && pawns.Count == __state + 1 && pawns[pawns.Count - 1] is Pawn p)
                PostSendPawn(p);
        }

        private static MethodInfo bsGetCache;
        private static FieldInfo geneGlobalCacheField, scalerTCacheField, scalerTDictCacheField;
        private static FieldInfo injectedBsPawnCacheField;
        private static bool injectedFieldSearched;

        private static int ClearInjectedPawnCache(Pawn p)
        {
            if (!injectedFieldSearched)
            {
                injectedFieldSearched = true;
                foreach (var f in typeof(Pawn).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (f.Name.IndexOf("BSPawnCache", StringComparison.Ordinal) >= 0)
                    {
                        injectedBsPawnCacheField = f;
                        break;
                    }
                }
            }
            if (injectedBsPawnCacheField != null && injectedBsPawnCacheField.GetValue(p) != null)
            {
                injectedBsPawnCacheField.SetValue(p, null);
                return 1;
            }
            return 0;
        }

        // Runs on every PC when the synced command executes (p = the pawn read from the command, already renumbered).
        // The issuer's own intercepted call (page pawn, not executing a command) is left alone.
        private static void PostSendPawn(Pawn p)
        {
            if (p == null || !MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return;
            try
            {
                int caches = pawnCacheGetter == null
                    ? ClearInjectedPawnCache(p)
                    : DropPawnKeys((IDictionary)pawnCacheGetter(), p) + DropPawnKeys((IDictionary)junkCacheField?.GetValue(null), p);
                int scribed = DropCachesOf(scribedCacheProp?.GetValue(null), p);
                int sched = DropFromScheduleOf(scheduleFullUpdateField, p) + DropFromScheduleOf(schedulePostUpdateField, p)
                            + DropCachesOf(currentlyQueuedField.GetValue(null), p);
                int genes = 0;
                var geneStates = (IDictionary)geneGlobalCacheField.GetValue(null);
                var frequent = (IDictionary)frequentUpdateGenesField?.GetValue(null);
                foreach (var gene in p.genes?.GenesListForReading ?? new List<Gene>())
                {
                    if (geneStates.Contains(gene))
                    {
                        geneStates.Remove(gene);
                        genes++;
                    }
                    if (frequent != null && frequent.Contains(gene))
                        frequent.Remove(gene);
                }
                // B&S's per-thread shortcut (last pawn + id table) may still point at a dropped cache.
                if (scalerTCacheField != null)
                    scalerTCacheField.SetValue(null, Activator.CreateInstance(scalerTCacheField.FieldType));
                (scalerTDictCacheField?.GetValue(null) as IDictionary)?.Clear();

                bsGetCache.Invoke(null, new object[] { p, true, true, -1, false });
                Log.Message($"[MPCompat] FIXES row 420: Settle pawn {p} ({p.ThingID}) Big and Small state rebuilt " +
                            $"(caches {caches}, scribed {scribed}, scheduled {sched}, gene states {genes}), update queued at BS tick {internalTickField?.GetValue(null)} + 1");
            }
            catch (Exception e)
            {
                Log.Error($"[MPCompat] FIXES row 420: Settle pawn {p} state rebuild failed: {e}");
            }
        }

        // Drops the entries of this pawn. An entry made while the pawn still had its page id sits under the old
        // hash (Thing.GetHashCode is the id), so for those the old id (from BSCache.id) is put back for the Remove.
        private static int DropPawnKeys(IDictionary dict, Pawn p)
        {
            if (dict == null)
                return 0;
            int dropped = 0;
            if (dict.Contains(p))
            {
                dict.Remove(p);
                dropped++;
            }
            var stale = new List<object>();
            foreach (DictionaryEntry entry in dict)
                if (ReferenceEquals(entry.Key, p) && entry.Value != null)
                    stale.Add(entry.Value);
            int id = p.thingIDNumber;
            try
            {
                foreach (var cache in stale)
                {
                    if (bsCacheIdField.GetValue(cache) is not string oldId || !oldId.StartsWith(p.def.defName))
                        continue;
                    if (!int.TryParse(oldId.Substring(p.def.defName.Length), out var oldNumber))
                        continue;
                    p.thingIDNumber = oldNumber;
                    if (dict.Contains(p))
                    {
                        dict.Remove(p);
                        dropped++;
                    }
                }
            }
            finally
            {
                p.thingIDNumber = id;
            }
            return dropped;
        }

        // A HashSet<BSCache>: drops the caches of this pawn.
        private static int DropCachesOf(object set, Pawn p)
        {
            if (set == null)
                return 0;
            var drop = ((IEnumerable)set).Cast<object>()
                .Where(c => c != null && ReferenceEquals(bsCachePawnField.GetValue(c), p)).ToList();
            var remove = set.GetType().GetMethod("Remove");
            foreach (var c in drop)
                remove.Invoke(set, new[] { c });
            return drop.Count;
        }

        private static int DropFromScheduleOf(FieldInfo field, Pawn p)
        {
            var dict = (IDictionary)field.GetValue(null);
            int dropped = 0;
            foreach (var tick in dict.Keys.Cast<object>().ToList())
            {
                dropped += DropCachesOf(dict[tick], p);
                if (!((IEnumerable)dict[tick]).Cast<object>().Any())
                    dict.Remove(tick);
            }
            return dropped;
        }

        private static void PreBsTick() => inBsTick = true;

        private static void FinalBsTick() => inBsTick = false;

        private static void LogPageSkip(Pawn pawn)
        {
            pagePawnSkipCount++;
            if (pagePawnSkipLogged.Add(pawn.thingIDNumber))
                Log.Message($"[MPCompat] FIXES row 420: skipped page pawn update {pawn} (count {pagePawnSkipCount})");
        }

        private static bool PreDelayedUpdate(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var pawn = bsCachePawnField.GetValue(__instance) as Pawn;
            if (!IsPagePawn(pawn))
                return true;
            LogPageSkip(pawn);
            return false;
        }

        private static bool PreGetCacheInTick(Pawn pawn, bool forceRefresh, ref object __result)
        {
            if (!inBsTick || !forceRefresh || !MP.IsInMultiplayer || !IsPagePawn(pawn))
                return true;
            LogPageSkip(pawn);
            __result = CachedOrNull(pawn) ?? bsCacheCtor.Invoke(new object[] { pawn });
            return false;
        }

        #endregion

        #region Tick counter, globalRandNum, stale statics

        private static void PatchTickCounter()
        {
            var bsType = FindType("BigAndSmall.BS");
            var cacheType = FindType("BigAndSmall.BigAndSmallCache");

            internalTickField = GetStaticField(bsType, "internalTick", typeof(int));
            internalTick10Field = GetStaticField(bsType, "internalTick10", typeof(int));
            internalTick100Field = GetStaticField(bsType, "internalTick100", typeof(int));
            globalRandNumField = GetStaticField(cacheType, "globalRandNum", typeof(float));
            regenerationAttemptedField = GetStaticField(cacheType, "regenerationAttempted", typeof(bool));
            refreshQueueField = GetStaticField(cacheType, "refreshQueue", typeof(Queue<Pawn>));
            frequentUpdateGenesField = GetStaticField(cacheType, "frequentUpdateGenes", null);
            if (!typeof(IDictionary).IsAssignableFrom(frequentUpdateGenesField.FieldType))
                throw new MissingFieldException($"{LogPrefix}BigAndSmallCache.frequentUpdateGenes is {frequentUpdateGenesField.FieldType}, expected a dictionary");

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.LoadGame)),
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreLoadGame)));
            MpCompat.harmony.Patch(GetDeclaredMethod(cacheType, nameof(GameComponent.ExposeData)),
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreCacheExposeData)),
                postfix: new HarmonyMethod(typeof(BigAndSmall), nameof(PostCacheExposeData)));

            var bsCacheType = FindType("BigAndSmall.BSCache");
            // Optional: the 10 Dec 2026 layout saves each cache with its pawn (injected field Pawn.BSPawnCache) and has no ScribedCache.
            scribedCacheProp = AccessTools.Property(cacheType, "ScribedCache");
            if (scribedCacheProp == null)
                Log.Message($"{LogPrefix}BigAndSmallCache.ScribedCache not found (injected pawn cache layout): the row 192 / 248 / 420 ScribedCache steps are off");
            bsCachePawnField = AccessTools.Field(bsCacheType, "pawn");
            bsCacheIdField = AccessTools.Field(bsCacheType, "id");
            if (bsCachePawnField?.FieldType != typeof(Pawn) || bsCacheIdField?.FieldType != typeof(string))
                throw new MissingFieldException($"{LogPrefix}BSCache.pawn (Pawn) / BSCache.id (string) not found");
        }

        // Point 9: before the cache component writes ScribedCache, drop the entries of pawns that are not (or no longer) the entry's pawn.
        private static void PreCacheExposeData()
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving)
                return;

            if (scribedCacheProp?.GetValue(null) is not IEnumerable set)
                return;

            var keep = new List<object>();
            var dropped = new List<string>();
            foreach (var entry in set)
            {
                if (entry == null) continue;
                var pawn = (Pawn)bsCachePawnField.GetValue(entry);
                var id = (string)bsCacheIdField.GetValue(entry);
                bool ghost = pawn != null
                    ? pawn.thingIDNumber < 0 || id != pawn.ThingID
                    : id != null && System.Text.RegularExpressions.Regex.IsMatch(id, @"-\d+$");
                if (ghost) dropped.Add(id); else keep.Add(entry);
            }

            // Rebuilt sorted by id (stable, ordinal): Clear resets the set's slots, so the entries are written in exactly this order.
            var sorted = keep.OrderBy(e => (string)bsCacheIdField.GetValue(e), StringComparer.Ordinal).ToList();
            var setType = set.GetType();
            setType.GetMethod("Clear")!.Invoke(set, null);
            var add = setType.GetMethod("Add")!;
            foreach (var entry in sorted)
                add.Invoke(set, new[] { entry });

            if (dropped.Count > 0 && purgeLogged < 20)
            {
                purgeLogged++;
                Log.Message($"{LogPrefix}row 192: {dropped.Count} ScribedCache entr(ies) of page / pre-renumber pawns not saved: {string.Join(", ", dropped)}");
            }
        }

        // Runs before Game.ExposeSmallComponents, so everything the new game registers while loading is kept.
        private static void PreLoadGame()
        {
            if (!MP.IsInMultiplayer)
                return;

            SetCounter(0);
            globalRandNumField.SetValue(null, DefaultGlobalRandNum);
            regenerationAttemptedField.SetValue(null, false);
            RefreshQueue.Clear();
            ((IDictionary)frequentUpdateGenesField.GetValue(null))?.Clear();
            // Point 6: no cache object (or queued morph) of a pre-reload Pawn may answer for a reloaded one.
            ((IDictionary)junkCacheField?.GetValue(null))?.Clear();
            ClearPawnSet(pawnsQueuedForMorphingField?.GetValue(null));

            // Row 422: the one gene cache wipe, at the same point on every PC (the draw threads no longer wipe it).
            // Also clear on the 10 Dec injected-field layout (where guardGameInt is null) so /joinpoint doesn't leak old Gene -> Pawn graphs.
            guardLogCount = 0;
            guardSelfTestDone = false;
            if ((guardGameInt != null && !LabOff.Row(422)) || (guardGameInt == null && guardGlobalCacheField != null))
                (guardGlobalCacheField?.GetValue(null) as IDictionary)?.Clear();
        }

        private static void PostCacheExposeData()
        {
            if (!MP.IsInMultiplayer)
                return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var tick = (int)internalTickField.GetValue(null);
                var randBits = BitConverter.SingleToInt32Bits((float)globalRandNumField.GetValue(null));
                Scribe_Values.Look(ref tick, TickKey, 0);
                Scribe_Values.Look(ref randBits, RandBitsKey, DefaultRandBits);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var tick = 0;
                var randBits = DefaultRandBits;
                Scribe_Values.Look(ref tick, TickKey, 0);
                Scribe_Values.Look(ref randBits, RandBitsKey, DefaultRandBits);

                SetCounter(tick);
                var rand = BitConverter.Int32BitsToSingle(randBits);
                globalRandNumField.SetValue(null, rand);
                Log.Message($"{LogPrefix}load: BS tick = {tick}, globalRandNum bits = {randBits:X8} ({rand:R})");
            }
        }

        // Same derived values BS.IncrementTick writes.
        private static void SetCounter(int tick)
        {
            internalTickField.SetValue(null, tick);
            internalTick10Field.SetValue(null, tick / 10);
            internalTick100Field.SetValue(null, tick / 100);
        }

        #endregion

        #region Stale pawn caches (point 6)

        private static void PatchStaleCaches()
        {
            var bsCacheType = FindType("BigAndSmall.BSCache");
            // Optional: the 10 Dec 2026 layout has no DictCache<,> (no JunkCache to go stale); junkCacheField stays null there.
            var dictCacheOpen = AccessTools.TypeByName("BigAndSmall.DictCache`2");
            if (dictCacheOpen != null)
            {
                var dictCacheType = dictCacheOpen.MakeGenericType(typeof(Pawn), bsCacheType);
                junkCacheField = GetStaticField(dictCacheType, "JunkCache", null);
                if (!typeof(IDictionary).IsAssignableFrom(junkCacheField.FieldType))
                    throw new MissingFieldException($"{LogPrefix}DictCache<Pawn, BSCache>.JunkCache is {junkCacheField.FieldType}, expected a dictionary");
            }

            pawnsQueuedForMorphingField = GetStaticField(FindType("BigAndSmall.Metamorphosis"), "pawnsQueuedForMorphing", typeof(HashSet<Pawn>));
        }

        private static void ClearPawnSet(object set)
        {
            if (set is ICollection<Pawn> pawns)
                pawns.Clear();
        }

        #endregion

        #region Interface calls are read only (point 7)

        private static void PatchInterfaceReadOnly()
        {
            var scalerType = FindType("BigAndSmall.HumanoidPawnScaler");
            var bsCacheType = FindType("BigAndSmall.BSCache");
            var dictCacheOpen = AccessTools.TypeByName("BigAndSmall.DictCache`2");
            if (dictCacheOpen != null)
            {
                // Legacy layout: the pawn -> cache table.
                var dictCacheType = dictCacheOpen.MakeGenericType(typeof(Pawn), bsCacheType);
                var cacheGetter = AccessTools.PropertyGetter(dictCacheType, "Cache")
                                  ?? throw new MissingMethodException(dictCacheType.FullName, "get_Cache");
                if (!typeof(IDictionary).IsAssignableFrom(cacheGetter.ReturnType))
                    throw new MissingMethodException($"{LogPrefix}DictCache<Pawn, BSCache>.Cache is {cacheGetter.ReturnType}, expected a dictionary");
                pawnCacheGetter = (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), cacheGetter);
            }
            else
            {
                // 10 Dec 2026 layout: the cache is the Waylith-injected field Pawn.BSPawnCache. Both readers below are plain
                // (non-ref) statics that return the field as is: no create, no register, no refresh.
                var plainReader = AccessTools.DeclaredMethod(AccessTools.TypeByName("BigAndSmall.BSCacheExtensions"), "GetCache", new[] { typeof(Pawn) });
                var ultraSpeed = AccessTools.DeclaredMethod(scalerType, "GetCacheUltraSpeed", new[] { typeof(Pawn), typeof(bool) });
                if (plainReader != null && plainReader.IsStatic && plainReader.ReturnType == bsCacheType)
                {
                    injectedCacheReader = (Func<Pawn, object>)Delegate.CreateDelegate(typeof(Func<Pawn, object>), plainReader);
                }
                else if (ultraSpeed != null && ultraSpeed.IsStatic && ultraSpeed.ReturnType == bsCacheType)
                {
                    var read = (Func<Pawn, bool, object>)Delegate.CreateDelegate(typeof(Func<Pawn, bool, object>), ultraSpeed);
                    injectedCacheReader = p => read(p, false);
                }
                else
                {
                    throw new MissingMethodException($"{LogPrefix}neither DictCache<Pawn, BSCache>.Cache nor BSCacheExtensions.GetCache(Pawn) / HumanoidPawnScaler.GetCacheUltraSpeed(Pawn, bool) found");
                }
                Log.Message($"{LogPrefix}injected pawn cache layout: interface reads go through {(plainReader != null && plainReader.IsStatic && plainReader.ReturnType == bsCacheType ? "BSCacheExtensions.GetCache" : "HumanoidPawnScaler.GetCacheUltraSpeed")}");
            }
            defaultCacheField = GetStaticField(bsCacheType, "defaultCache", bsCacheType);
            // An uncached pawn gets an UNREGISTERED temp cache bound to it (what GetCacheInner builds on a
            // canRegenerate:false miss, minus JunkCache/ScribedCache inserts and scheduling). Never defaultCache:
            // its pawn is null and B&S render helpers dereference cache.pawn (round-4 review must-fix).
            // GetConstructor, not AccessTools.Constructor: the latter walks base types to object..ctor on a miss.
            bsCacheCtor = bsCacheType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                              null, new[] { typeof(Pawn) }, null)
                          ?? throw new MissingMethodException(bsCacheType.FullName, ".ctor(Pawn)");
            var getCache = AccessTools.DeclaredMethod(scalerType, "GetCache",
                               new[] { typeof(Pawn), typeof(bool), typeof(bool), typeof(int), typeof(bool) })
                           ?? throw new MissingMethodException(scalerType.FullName, "GetCache(Pawn, bool, bool, int, bool)");
            if (getCache.ReturnType != bsCacheType)
                throw new MissingMethodException($"{LogPrefix}HumanoidPawnScaler.GetCache returns {getCache.ReturnType}, expected BSCache");
            var schedule = AccessTools.DeclaredMethod(scalerType, "ShedueleForceRegenerate", new[] { bsCacheType, typeof(int) })
                           ?? throw new MissingMethodException(scalerType.FullName, "ShedueleForceRegenerate(BSCache, int)");

            MpCompat.harmony.Patch(getCache, prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreGetCache)));
            MpCompat.harmony.Patch(schedule, prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreShedueleForceRegenerate)));
        }

        // Render threads and UI of the drawing machine only. Ticks, synced commands, loading and reloading are
        // not MP.InInterface and keep the mod's own behaviour on every machine.
        private static bool PreGetCache(Pawn pawn, ref object __result)
        {
            if (pawn == null || !MP.IsInMultiplayer || !MP.InInterface)
                return true;

            __result = CachedOrNull(pawn) ?? bsCacheCtor.Invoke(new object[] { pawn });
            return false;
        }

        // The pawn's existing cache or null. Legacy layout: the DictCache entry. 10 Dec 2026 layout: the injected pawn field.
        private static object CachedOrNull(Pawn p)
            => pawnCacheGetter != null ? ((IDictionary)pawnCacheGetter())[p] : injectedCacheReader(p);

        private static bool PreShedueleForceRegenerate() => !MP.IsInMultiplayer || !MP.InInterface;

        // BigAndSmall.RotDrawModePatch.CurRotDrawModePostfix reads Pawn.BSPawnCache and dereferences
        // cache.forcedRotDrawMode without a null check. During PawnGenerator.GenerateGenes (e.g. random
        // book author or pawn generation triggering Notify_GenesChanged -> FacialAnimation -> CurRotDrawMode),
        // the injected Pawn.BSPawnCache field is still null, throwing NRE and leaving threadStaticCache stale.
        private static void PatchRotDrawModeNullGuard()
        {
            if (injectedCacheReader == null)
                return;
            var rotPostfix = AccessTools.DeclaredMethod("BigAndSmall.RotDrawModePatch:CurRotDrawModePostfix");
            if (rotPostfix == null)
                return;
            var rotParams = rotPostfix.GetParameters();
            if (rotParams.Length < 3 || rotParams[2].ParameterType != typeof(Pawn))
                return;
            MpCompat.harmony.Patch(rotPostfix,
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreCurRotDrawModePostfix)));
        }

        private static bool PreCurRotDrawModePostfix(Pawn __2)
            => __2 != null && injectedCacheReader(__2) != null;

        #endregion

        #region Gene.ExposeData while saving (point 8)

        private static void PatchGeneSaveHook()
        {
            frequentUpdateGenesField ??= GetStaticField(FindType("BigAndSmall.BigAndSmallCache"), "frequentUpdateGenes", null);
            var exposeData = AccessTools.DeclaredMethod(typeof(Gene), nameof(Gene.ExposeData))
                             ?? throw new MissingMethodException(typeof(Gene).FullName, nameof(Gene.ExposeData));
            // The prefix runs before, the postfix after every other patch (Big and Small's postfix included).
            MpCompat.harmony.Patch(exposeData,
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreGeneExposeData)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(BigAndSmall), nameof(PostGeneExposeData)) { priority = Priority.Last });
        }

        // __state: null = nothing to restore; otherwise the entry as it was before the save (Present, Value).
        private static void PreGeneExposeData(Gene __instance, out object __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null)
                return;

            var genes = (IDictionary)frequentUpdateGenesField.GetValue(null);
            __state = genes.Contains(__instance) ? new SavedGeneEntry(true, genes[__instance]) : new SavedGeneEntry(false, null);
        }

        private static void PostGeneExposeData(Gene __instance, object __state)
        {
            if (__state is not SavedGeneEntry saved)
                return;

            var genes = (IDictionary)frequentUpdateGenesField.GetValue(null);
            if (saved.Present)
                genes[__instance] = saved.Value;
            else
                genes.Remove(__instance);
        }

        private sealed record SavedGeneEntry(bool Present, object Value);

        #endregion

        #region Refresh queue order

        private static void PatchRefreshOrder()
        {
            var cacheType = FindType("BigAndSmall.BigAndSmallCache");
            refreshQueueField ??= GetStaticField(cacheType, "refreshQueue", typeof(Queue<Pawn>));

            MpCompat.harmony.Patch(GetDeclaredMethod(cacheType, "SlowUpdate"),
                prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreSlowUpdate)),
                postfix: new HarmonyMethod(typeof(BigAndSmall), nameof(PostSlowUpdate)));
        }

        // SlowUpdate fills the queue only when it is empty, and does nothing else with it in that call.
        private static void PreSlowUpdate(out bool __state) => __state = MP.IsInMultiplayer && RefreshQueue.Count == 0;

        private static void PostSlowUpdate(bool __state)
        {
            if (!__state)
                return;

            var queue = RefreshQueue;
            if (queue.Count < 2)
                return;

            // Stable sort: the same pawn twice keeps its relative order (identical work either way).
            var ordered = queue.OrderBy(p => p == null ? int.MinValue : p.thingIDNumber).ToList();
            queue.Clear();
            foreach (var pawn in ordered)
                queue.Enqueue(pawn);
        }

        #endregion

        #region Pause checks in GetInvalidateLater

        private static void PatchInvalidateLater()
        {
            var type = FindType("BigAndSmall.HumanoidPawnScaler");
            MpCompat.harmony.Patch(GetDeclaredMethod(type, "GetInvalidateLater"),
                transpiler: new HarmonyMethod(typeof(BigAndSmall), nameof(ReplacePauseChecks)));
        }

        private static IEnumerable<CodeInstruction> ReplacePauseChecks(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var paused = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.Paused));
            var notPlaying = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.NotPlaying));
            var syncedPaused = AccessTools.DeclaredMethod(typeof(BigAndSmall), nameof(SyncedPaused));
            var syncedNotPlaying = AccessTools.DeclaredMethod(typeof(BigAndSmall), nameof(SyncedNotPlaying));
            var replacedPaused = 0;
            var replacedNotPlaying = 0;

            var list = instr.ToList();
            foreach (var ci in list)
            {
                if ((ci.opcode != System.Reflection.Emit.OpCodes.Call && ci.opcode != System.Reflection.Emit.OpCodes.Callvirt) || ci.operand is not MethodInfo method)
                    continue;

                if (method == paused)
                {
                    ci.opcode = System.Reflection.Emit.OpCodes.Call;
                    ci.operand = syncedPaused;
                    replacedPaused++;
                }
                else if (method == notPlaying)
                {
                    ci.opcode = System.Reflection.Emit.OpCodes.Call;
                    ci.operand = syncedNotPlaying;
                    replacedNotPlaying++;
                }
            }

            // The decompiled method reads each property once; anything else means the mod changed.
            if (replacedPaused != 1 || replacedNotPlaying != 1)
                throw new Exception($"{LogPrefix}{baseMethod.DeclaringType?.FullName}.{baseMethod.Name}: replaced Paused x{replacedPaused}, NotPlaying x{replacedNotPlaying}, expected 1 and 1");

            return list;
        }

        // MP's PreContext sets CurTimeSpeed to the synced speed of the map/world being ticked or executing a command.
        private static bool SyncedPaused(TickManager tickManager)
            => MP.IsInMultiplayer ? tickManager.CurTimeSpeed == TimeSpeed.Paused : tickManager.Paused;

        // The escape menu does not pause Multiplayer; it is local UI state.
        private static bool SyncedNotPlaying(TickManager tickManager)
            => !MP.IsInMultiplayer && tickManager.NotPlaying;

        #endregion

        #region Settle pages done (point 10)

        private static FieldInfo currentlyQueuedField, scheduleFullUpdateField, schedulePostUpdateField;
        private static int pageDropLogged;

        private static void PatchSettlePages()
        {
            var cacheType = FindType("BigAndSmall.BigAndSmallCache");
            currentlyQueuedField = GetStaticField(cacheType, "currentlyQueued", null);
            scheduleFullUpdateField = GetStaticField(cacheType, "scheduleFullUpdate", null);
            schedulePostUpdateField = GetStaticField(cacheType, "schedulePostUpdate", null);

            // An MP build without the method gets no cleanup; every other fix here still applies.
            var restore = AccessTools.Method("Multiplayer.Client.FactionSidebar:RestoreGameStateAfterPages");
            if (restore == null)
            {
                Log.Warning($"{LogPrefix}FactionSidebar.RestoreGameStateAfterPages not found: page pawns stay in the caches (FIXES row 248)");
                return;
            }
            MpCompat.harmony.Patch(restore, prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreRestoreGameStateAfterPages)));
        }

        #region Deterministic schedules & multifaction DelayedUpdate (Field v2)

        private static Func<object, int> bsHashSetCountFn;
        private static Action<object> bsHashSetClearFn;
        private static Func<object, object, bool> bsHashSetAddFn;

        private static void PatchDeterministicSchedules()
        {
            try
            {
                var bsType = FindType("BigAndSmall.BS");
                var cacheType = FindType("BigAndSmall.BigAndSmallCache");
                var bsCacheType = FindType("BigAndSmall.BSCache");

                internalTickField ??= GetStaticField(bsType, "internalTick", typeof(int));
                schedulePostUpdateField ??= GetStaticField(cacheType, "schedulePostUpdate", null);
                scheduleFullUpdateField ??= GetStaticField(cacheType, "scheduleFullUpdate", null);
                bsCachePawnField ??= AccessTools.Field(bsCacheType, "pawn");
                bsCacheIdField ??= AccessTools.Field(bsCacheType, "id");

                if (bsCachePawnField == null || bsCacheIdField == null)
                {
                    Log.Warning($"{LogPrefix}Field v2: BSCache.pawn or BSCache.id missing, deterministic schedule sort skipped");
                    return;
                }

                var setType = typeof(HashSet<>).MakeGenericType(bsCacheType);
                var countGetter = AccessTools.PropertyGetter(setType, "Count");
                var clearMethod = AccessTools.DeclaredMethod(setType, "Clear", Type.EmptyTypes);
                var addMethod = AccessTools.DeclaredMethod(setType, "Add", new[] { bsCacheType });
                if (countGetter == null || clearMethod == null || addMethod == null)
                {
                    Log.Warning($"{LogPrefix}Field v2: HashSet<BSCache> Count/Clear/Add missing, deterministic schedule sort skipped");
                    return;
                }

                var pSet = Expression.Parameter(typeof(object), "set");
                var castSet = Expression.Convert(pSet, setType);
                bsHashSetCountFn = Expression.Lambda<Func<object, int>>(
                    Expression.Call(castSet, countGetter), pSet).Compile();
                bsHashSetClearFn = Expression.Lambda<Action<object>>(
                    Expression.Call(castSet, clearMethod), pSet).Compile();
                var pItem = Expression.Parameter(typeof(object), "item");
                bsHashSetAddFn = Expression.Lambda<Func<object, object, bool>>(
                    Expression.Call(castSet, addMethod, Expression.Convert(pItem, bsCacheType)), pSet, pItem).Compile();

                var tickMethod = GetDeclaredMethod(cacheType, nameof(GameComponent.GameComponentTick));
                MpCompat.harmony.Patch(tickMethod,
                    prefix: new HarmonyMethod(typeof(BigAndSmall), nameof(PreBsTickSortSchedules)) { priority = Priority.First });
                Log.Message($"{LogPrefix}Field v2: deterministic schedulePostUpdate/scheduleFullUpdate ordering active");
            }
            catch (Exception e)
            {
                Log.Warning($"{LogPrefix}Field v2: deterministic schedule sort patch failed: {e}");
            }
        }

        private static void PreBsTickSortSchedules()
        {
            if (!MP.IsInMultiplayer || internalTickField == null)
                return;

            int cur = (int)internalTickField.GetValue(null);
            int nextTick = cur == int.MaxValue ? 1 : cur + 1;

            SortScheduleBucket(schedulePostUpdateField?.GetValue(null) as IDictionary, nextTick);
            SortScheduleBucket(scheduleFullUpdateField?.GetValue(null) as IDictionary, nextTick);
        }

        private static void SortScheduleBucket(IDictionary dict, int tick)
        {
            if (dict == null || dict.Count == 0 || !dict.Contains(tick))
                return;

            var set = dict[tick];
            if (set == null || bsHashSetCountFn(set) <= 1)
                return;

            var sorted = ((IEnumerable)set)
                .Cast<object>()
                .OrderBy(c => c == null ? int.MinValue : (bsCachePawnField.GetValue(c) as Pawn)?.thingIDNumber ?? int.MinValue)
                .ThenBy(c => c == null ? null : bsCacheIdField.GetValue(c) as string, StringComparer.Ordinal)
                .ToList();

            bsHashSetClearFn(set);
            for (int i = 0; i < sorted.Count; i++)
                bsHashSetAddFn(set, sorted[i]);
        }

        private static void PatchDelayedUpdateFaction()
        {
            try
            {
                var bsCacheType = FindType("BigAndSmall.BSCache");
                var delayedUpdate = GetDeclaredMethod(bsCacheType, "DelayedUpdate");
                MpCompat.harmony.Patch(delayedUpdate,
                    transpiler: new HarmonyMethod(typeof(BigAndSmall), nameof(TranspileDelayedUpdateFaction)));
                Log.Message($"{LogPrefix}Field v2: BSCache.DelayedUpdate multifaction apparel-drop transpiler applied");
            }
            catch (Exception e)
            {
                Log.Warning($"{LogPrefix}Field v2: BSCache.DelayedUpdate faction transpiler failed: {e}");
            }
        }

        public static bool IsAnyRealPlayerFactionOrLocal(Faction f)
        {
            if (MP.IsInMultiplayer)
                return Track2SMF.IsRealPlayerFaction(f);
            return f == Faction.OfPlayerSilentFail;
        }

        private static IEnumerable<CodeInstruction> TranspileDelayedUpdateFaction(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.ToList();
            var ofPlayerSilentFail = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayerSilentFail));
            var helper = AccessTools.DeclaredMethod(typeof(BigAndSmall), nameof(IsAnyRealPlayerFactionOrLocal), new[] { typeof(Faction) });
            if (ofPlayerSilentFail == null || helper == null)
            {
                Log.Warning($"{LogPrefix}Field v2: DelayedUpdate faction transpiler could not resolve OfPlayerSilentFail or helper; leaving original IL");
                return codes;
            }

            var matches = new List<int>();
            for (int i = 0; i < codes.Count - 1; i++)
            {
                if (codes[i].Calls(ofPlayerSilentFail)
                    && (codes[i + 1].opcode == OpCodes.Beq || codes[i + 1].opcode == OpCodes.Beq_S))
                {
                    matches.Add(i);
                }
            }

            if (matches.Count != 1)
            {
                Log.Warning($"{LogPrefix}Field v2: BSCache.DelayedUpdate expected 1 OfPlayerSilentFail+beq match, found {matches.Count}; keeping original instructions");
                return codes;
            }

            int idx = matches[0];
            codes[idx].opcode = OpCodes.Call;
            codes[idx].operand = helper;
            codes[idx + 1].opcode = codes[idx + 1].opcode == OpCodes.Beq_S ? OpCodes.Brtrue_S : OpCodes.Brtrue;

            // Wave B1: also replace Pawn.get_IsColonist and Pawn.get_IsPrisonerOfColony in DelayedUpdate so
            // multifaction GameComponentTick (Spectator) drops rather than destroys player weapons/apparel.
            var getIsColonist = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsColonist));
            var getIsPrisoner = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsPrisonerOfColony));
            var helperColonist = AccessTools.DeclaredMethod(typeof(BigAndSmall), nameof(IsRealPlayerColonistOrLocal), new[] { typeof(Pawn) });
            var helperPrisoner = AccessTools.DeclaredMethod(typeof(BigAndSmall), nameof(IsRealPlayerPrisonerOrLocal), new[] { typeof(Pawn) });
            int colReplaced = 0;
            int prisReplaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (getIsColonist != null && helperColonist != null && codes[i].Calls(getIsColonist))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = helperColonist;
                    colReplaced++;
                }
                else if (getIsPrisoner != null && helperPrisoner != null && codes[i].Calls(getIsPrisoner))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = helperPrisoner;
                    prisReplaced++;
                }
            }
            if (colReplaced == 0 || prisReplaced == 0)
                Log.Warning($"{LogPrefix}Wave B1: DelayedUpdate replaced {colReplaced} IsColonist and {prisReplaced} IsPrisonerOfColony calls.");
            return codes;
        }

        public static bool IsRealPlayerColonistOrLocal(Pawn p)
        {
            if (!MP.IsInMultiplayer)
                return p != null && p.IsColonist;
            return p != null && Track2SMF.IsRealPlayerFaction(p.Faction) && p.RaceProps.Humanlike && !p.IsSlave;
        }

        public static bool IsRealPlayerPrisonerOrLocal(Pawn p)
        {
            if (!MP.IsInMultiplayer)
                return p != null && p.IsPrisonerOfColony;
            return p != null && p.IsPrisoner && Track2SMF.IsRealPlayerFaction(p.HostFaction);
        }

        // Wave B1 (Class 1 P0/P1 + Class 2 P0-19):
        // - Piloted: reset static forcePilotableUpdate, guard ExposeData saving, keep CapMods_Postfix read-only in UI.
        // - StatWorker_MaxNutritionFromSize.SetTemporaryStatCache: remove pawn entry instead of writing positive-tick raw value.
        // - BSCache.SetPawnHeadAndBodyTextures: wrap entire method in Rand.PushState(pawnRNGSeed) so list2/3/4 never consume live Rand.
        // - TickdownHediffComp.CompExposeData: scribe tickDown in MP so ProductionHediff does not fire on tick 1 after reload.
        private static Type pilotedType;
        private static FieldInfo pilotedForceUpdateField;
        private static FieldInfo pilotedCachedCapModsField;
        private static FieldInfo pilotedSeverityField;
        private static Type tickdownHediffCompType;
        private static FieldInfo tickdownField;

        private static void PatchWaveB1Fixes()
        {
            var me = typeof(BigAndSmall);
            try
            {
                pilotedType = AccessTools.TypeByName("BigAndSmall.Piloted");
                if (pilotedType != null)
                {
                    pilotedForceUpdateField = AccessTools.DeclaredField(pilotedType, "forcePilotableUpdate");
                    pilotedCachedCapModsField = AccessTools.DeclaredField(pilotedType, "cachedCapMods");
                    pilotedSeverityField = AccessTools.DeclaredField(pilotedType, "severity");
                    if (pilotedForceUpdateField != null)
                        Track2SMF.RegisterReset(() => pilotedForceUpdateField.SetValue(null, false));

                    var pilotedExpose = AccessTools.DeclaredMethod(pilotedType, "ExposeData", Type.EmptyTypes);
                    Track2SMF.Patch(pilotedExpose, me, prefix: nameof(PrePilotedExposeData), finalizer: nameof(FinPilotedExposeData), label: "BigAndSmall Piloted.ExposeData");

                    var capModsPost = AccessTools.DeclaredMethod(pilotedType, "CapMods_Postfix");
                    Track2SMF.Patch(capModsPost, me, prefix: nameof(PrePilotedCapModsUi), finalizer: nameof(FinPilotedCapModsUi), label: "BigAndSmall Piloted.CapMods_Postfix");
                }

                var maxNutType = AccessTools.TypeByName("BigAndSmall.StatWorker_MaxNutritionFromSize");
                if (maxNutType != null)
                {
                    var setTempM = AccessTools.DeclaredMethod(maxNutType, "SetTemporaryStatCache", new[] { typeof(Pawn), typeof(float) });
                    Track2SMF.Patch(setTempM, me, prefix: nameof(PreSetMaxNutritionTempCache), label: "BigAndSmall StatWorker_MaxNutritionFromSize.SetTemporaryStatCache");
                }

                var bsCacheType = AccessTools.TypeByName("BigAndSmall.BSCache");
                if (bsCacheType != null)
                {
                    var setTexM = AccessTools.DeclaredMethod(bsCacheType, "SetPawnHeadAndBodyTextures");
                    if (setTexM != null)
                        Track2SMF.Patch(setTexM, me, prefix: nameof(PreSetTexturesRand), finalizer: nameof(FinSetTexturesRand), label: "BigAndSmall BSCache.SetPawnHeadAndBodyTextures");
                }

                tickdownHediffCompType = AccessTools.TypeByName("BigAndSmall.TickdownHediffComp");
                if (tickdownHediffCompType != null)
                {
                    tickdownField = AccessTools.DeclaredField(tickdownHediffCompType, "tickDown");
                    var compExpose = AccessTools.DeclaredMethod(typeof(HediffComp), nameof(HediffComp.CompExposeData), Type.EmptyTypes);
                    if (tickdownField != null && compExpose != null)
                        Track2SMF.Patch(compExpose, me, postfix: nameof(PostTickdownHediffCompExposeData), label: "BigAndSmall TickdownHediffComp.CompExposeData");
                }

                Log.Message($"{LogPrefix}Wave B1: Piloted, StatWorker_MaxNutritionFromSize, BSCache texture Rand, and TickdownHediffComp patches active.");
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}Wave B1 init failed: {e}");
            }
        }

        private struct PilotedSaveState
        {
            public bool Restore;
            public bool PrevForce;
        }

        private static void PrePilotedExposeData(out PilotedSaveState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || pilotedForceUpdateField == null)
                return;
            __state.Restore = true;
            __state.PrevForce = (bool)pilotedForceUpdateField.GetValue(null);
        }

        private static void FinPilotedExposeData(PilotedSaveState __state)
        {
            if (__state.Restore && pilotedForceUpdateField != null)
                pilotedForceUpdateField.SetValue(null, __state.PrevForce);
        }

        private struct PilotedUiState
        {
            public bool Restore;
            public bool PrevForce;
            public object PrevCached;
            public float PrevSeverity;
        }

        private static void PrePilotedCapModsUi(Hediff __0, out PilotedUiState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || __0 == null || pilotedType == null || !pilotedType.IsInstanceOfType(__0))
                return;
            __state.Restore = true;
            if (pilotedForceUpdateField != null)
                __state.PrevForce = (bool)pilotedForceUpdateField.GetValue(null);
            if (pilotedCachedCapModsField != null)
                __state.PrevCached = pilotedCachedCapModsField.GetValue(__0);
            if (pilotedSeverityField != null)
                __state.PrevSeverity = (float)pilotedSeverityField.GetValue(__0);
        }

        private static void FinPilotedCapModsUi(Hediff __0, PilotedUiState __state)
        {
            if (!__state.Restore || __0 == null)
                return;
            if (pilotedForceUpdateField != null)
                pilotedForceUpdateField.SetValue(null, __state.PrevForce);
            if (pilotedCachedCapModsField != null)
                pilotedCachedCapModsField.SetValue(__0, __state.PrevCached);
            if (pilotedSeverityField != null)
                pilotedSeverityField.SetValue(__0, __state.PrevSeverity);
        }

        private static bool PreSetMaxNutritionTempCache(StatWorker __instance, Pawn pawn)
        {
            if (!MP.IsInMultiplayer)
                return true;
            // Council MPC-H1: only clear stat caches from main-thread simulation (never UI or Waylith off-thread workers).
            if (UnityData.IsInMainThread && !MP.InInterface && __instance != null && pawn != null)
                __instance.ClearCacheForThing(pawn);
            return false;
        }

        private static void PreSetTexturesRand(int __2, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer)
                return;
            Rand.PushState(__2);
            __state = true;
        }

        private static void FinSetTexturesRand(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static void PostTickdownHediffCompExposeData(HediffComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || tickdownHediffCompType == null || !tickdownHediffCompType.IsInstanceOfType(__instance))
                return;
            FieldV2NewModsUtil.ExposeIntField(__instance, tickdownField, "mp_bs_tickDown", 0);
        }

        #endregion

        private static void PreRestoreGameStateAfterPages()
        {
            if (!MP.IsInMultiplayer)
                return;
            try
            {
                int cache = pawnCacheGetter == null ? 0 : DropPagePawnKeys((IDictionary)pawnCacheGetter());
                int junk = junkCacheField == null ? 0 : DropPagePawnKeys((IDictionary)junkCacheField.GetValue(null));
                int full = DropFromSchedule(scheduleFullUpdateField), post = DropFromSchedule(schedulePostUpdateField);
                int queued = DropPageCaches(currentlyQueuedField.GetValue(null));
                // A Settle copy keeps its page id until MP renumbers it, and CheckForScribedEntry matches by that ThingID:
                // left here, the issuer's copy takes the page pawn's entry (no regen) while every other PC makes a new one.
                int scribed = DropPageCaches(scribedCacheProp?.GetValue(null));
                var queue = RefreshQueue;
                var kept = queue.Where(p => !IsPagePawn(p)).ToList();
                int refresh = queue.Count - kept.Count;
                queue.Clear();
                foreach (var pawn in kept)
                    queue.Enqueue(pawn);
                int morph = (pawnsQueuedForMorphingField.GetValue(null) as HashSet<Pawn>)?.RemoveWhere(IsPagePawn) ?? 0;
                if (pageDropLogged++ < 3)
                    Log.Message($"{LogPrefix}FIXES row 248: Settle pages done, page pawns dropped (cache {cache}, junk {junk}, " +
                                $"refresh queue {refresh}, full {full}, post {post}, queued {queued}, scribed {scribed}, morph {morph})");
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}FIXES row 248: page pawn cleanup failed: {e}");
            }
        }

        private static bool IsPagePawn(Pawn pawn) => pawn != null && pawn.thingIDNumber < 0;

        private static int DropPagePawnKeys(IDictionary dict)
        {
            var keys = dict.Keys.OfType<Pawn>().Where(IsPagePawn).ToList();
            foreach (var key in keys)
                dict.Remove(key);
            return keys.Count;
        }

        // A HashSet<BSCache>: drops the caches whose pawn is a page pawn.
        private static int DropPageCaches(object set)
        {
            if (set == null)
                return 0;
            var drop = ((IEnumerable)set).Cast<object>()
                .Where(c => c != null && IsPagePawn((Pawn)bsCachePawnField.GetValue(c))).ToList();
            var remove = set.GetType().GetMethod("Remove");
            foreach (var c in drop)
                remove.Invoke(set, new[] { c });
            return drop.Count;
        }

        // Dictionary<int, HashSet<BSCache>> keyed by BS tick: a tick left without caches is removed too.
        private static int DropFromSchedule(FieldInfo field)
        {
            var dict = (IDictionary)field.GetValue(null);
            int dropped = 0;
            foreach (var tick in dict.Keys.Cast<object>().ToList())
            {
                dropped += DropPageCaches(dict[tick]);
                if (!((IEnumerable)dict[tick]).Cast<object>().Any())
                    dict.Remove(tick);
            }
            return dropped;
        }

        #endregion

        #region Helpers

        private static Queue<Pawn> RefreshQueue => (Queue<Pawn>)refreshQueueField.GetValue(null);

        private static Type FindType(string name)
            => AccessTools.TypeByName(name) ?? throw new TypeLoadException($"{LogPrefix}type {name} not found");

        private static MethodInfo GetDeclaredMethod(Type type, string name)
            => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);

        private static FieldInfo GetStaticField(Type type, string name, Type expectedType)
        {
            var field = AccessTools.DeclaredField(type, name);
            if (field == null || !field.IsStatic)
                throw new MissingFieldException(type.FullName, name);
            if (expectedType != null && field.FieldType != expectedType)
                throw new MissingFieldException($"{LogPrefix}{type.FullName}.{name} is {field.FieldType}, expected {expectedType}");
            return field;
        }

        #endregion
    }
}
