using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Rows 525-529 (27 Nov 2026), VFE Tribals, part 3 of the per-faction era store (TribalsEraStore.cs). The store swaps the live fields of
    /// GameComponent_Tribals on every FactionContext Push/Pop; this file makes the mod's own entry points run under the right faction:
    /// 525 GameComponentTick looped over the non-spectator player factions (the world tick runs under the spectator, MP AsyncWorldTimeComp.cs:154),
    /// 526 FinalizeInit looped, 527 the five AdvanceTo* ritual Apply and the research-finish patch, 528 one clock for the large fire counter,
    /// 529 a faction created mid-game (MP FactionCreator.InitNewGame skips the VFET game start path).
    /// </summary>
    public static class TribalsEraTick
    {
        const string logPrefix = "[MPCompat - VFE Tribals] ";

        // ---- seams (default: real MP internals; the D2 replaces them) ----
        internal static Func<List<Faction>> TickFactions = DefaultFactions;
        internal static Action<Faction> PushF = DefaultPush;
        internal static Action PopF = DefaultPop;
        internal static Func<int> MpClock = DefaultClock;
        static bool clockLogged, clockLookupDone, idsLookupDone;
        static MethodInfo asyncWorldTimeGet, worldCompGet;
        static FieldInfo worldTicksField, factionDataField;
        static FastInvokeHandler worldCompGetHandler;
        static Func<object, IDictionary> factionDataGetter;
        /// <summary>Known-false switch for the D2 only: the loop also runs the body for the spectator (the 525 arm must FAIL with it). Never set in the game.</summary>
        internal static bool testIncludeSpectator;
        /// <summary>Row 528: the component tick resets the fire counter only when the last fire tick is more than this many world ticks old.</summary>
        internal const int FireTolerance = 60;

        static bool inLoop;
        static bool loopStarted;     // set by RunPerFaction once the faction list is known: an error before it runs the stock body, never skips it
        static bool errorLogged;
        static MethodInfo researchAll, tryRegister, tryGrantCultureChain;
        static FieldInfo cultureField, fFireUpdate, instanceField;
        static Type compType;
        static FieldInfo classicField;

        public static void Install(Harmony harmony, Type comp)
        {
            compType = comp;
            fFireUpdate = AccessTools.DeclaredField(comp, "lastLargeFireUpdate");
            instanceField = AccessTools.DeclaredField(comp, "Instance");
            researchAll = AccessTools.DeclaredMethod(comp, "ResearchAllAnimalProjects");
            tryGrantCultureChain = AccessTools.Method("ProgressionCore.AnimalResearchGrant:TryGrantCultureChain");
            tryRegister = AccessTools.DeclaredMethod(comp, "TryRegisterAdvancementObligation");
            cultureField = AccessTools.Field("VFETribals.VFET_DefOf:VFET_Culture");
            var tick = AccessTools.DeclaredMethod(comp, "GameComponentTick");
            var fin = AccessTools.DeclaredMethod(comp, "FinalizeInit");
            var incr = AccessTools.DeclaredMethod(comp, "IncrementLargeFireCounter");

            if (!LabOff.Row(525) && tick != null)
            {
                harmony.Patch(tick, prefix: new HarmonyMethod(typeof(TribalsEraTick), nameof(TickPrefix)));
                Log.Message(logPrefix + "row 525: the component tick runs once per player faction in multifaction, never for the spectator");
            }
            else if (tick == null) Log.Error(logPrefix + "row 525: GameComponent_Tribals.GameComponentTick not found");

            if (!LabOff.Row(526) && fin != null)
            {
                harmony.Patch(fin, prefix: new HarmonyMethod(typeof(TribalsEraTick), nameof(FinalizePrefix)));
                Log.Message(logPrefix + "row 526: FinalizeInit runs once per player faction in multifaction (animal research via " + (tryGrantCultureChain != null ? "ProgressionCore.AnimalResearchGrant" : "ResearchAllAnimalProjects") + ", obligations, classicMode sync)");
            }

            if (!LabOff.Row(527))
            {
                var n = 0;
                foreach (var era in new[] { "Neolithic", "Medieval", "Industrial", "Spacer", "Ultra" })
                {
                    var apply = AccessTools.DeclaredMethod(AccessTools.TypeByName("VFETribals.RitualOutcomeEffectWorker_AdvanceTo" + era), "Apply");
                    if (apply == null) continue;
                    harmony.Patch(apply, prefix: new HarmonyMethod(typeof(TribalsEraTick), nameof(ApplyPrefix)),
                        finalizer: new HarmonyMethod(typeof(TribalsEraTick), nameof(ApplyFinalizer)));
                    n++;
                }
                // VFET-5: TribalGathering.Apply also reads/writes Find.ResearchManager and spawns VFET_Wildperson with Faction.OfPlayer.
                var gatheringApply = AccessTools.DeclaredMethod(AccessTools.TypeByName("VFETribals.RitualOutcomeEffectWorker_TribalGathering"), "Apply");
                if (gatheringApply != null)
                {
                    harmony.Patch(gatheringApply, prefix: new HarmonyMethod(typeof(TribalsEraTick), nameof(ApplyPrefix)),
                        finalizer: new HarmonyMethod(typeof(TribalsEraTick), nameof(ApplyFinalizer)));
                    n++;
                }
                var fp = AccessTools.DeclaredMethod(AccessTools.TypeByName("VFETribals.ResearchManager_FinishProject_Patch"), "Postfix");
                if (fp != null) { harmony.Patch(fp, prefix: new HarmonyMethod(typeof(TribalsEraTick), nameof(FinishPrefix))); n++; }
                Log.Message(logPrefix + "row 527: ritual Apply (AdvanceTo* + TribalGathering) runs under the ritual's player faction and research bookkeeping skips the spectator (" + n + " methods)");
            }

            if (!LabOff.Row(528))
            {
                if (incr != null) harmony.Patch(incr, transpiler: new HarmonyMethod(typeof(TribalsEraTick), nameof(FireTranspiler)));
                else Log.Warning(logPrefix + "row 528: GameComponent_Tribals.IncrementLargeFireCounter not found, fire counter transpiler skipped");
                if (tick != null) harmony.Patch(tick, transpiler: new HarmonyMethod(typeof(TribalsEraTick), nameof(TickTranspiler)));
                if (incr != null || tick != null)
                    Log.Message(logPrefix + "row 528: the large fire counter uses the world tick (AsyncWorldTimeComp.worldTicks) on both sides in multiplayer");
            }

            if (!LabOff.Row(529))
            {
                // 27 Nov field fault: the class is Multiplayer.Client.Factions.FactionCreator in MP 1.7 (the old name found nothing)
                var init = AccessTools.DeclaredMethod("Multiplayer.Client.Factions.FactionCreator:InitNewGame")
                           ?? AccessTools.DeclaredMethod("Multiplayer.Client.FactionCreator:InitNewGame");
                if (init != null)
                {
                    harmony.Patch(init, postfix: new HarmonyMethod(typeof(TribalsEraTick), nameof(NewFactionPostfix)));
                    Log.Message(logPrefix + "row 529: a new faction starts at its pristine era with its animal research and obligations");
                }
                else Log.Warning(logPrefix + "row 529: FactionCreator.InitNewGame not found, a new faction gets no animal research from this module");
            }
        }

        static void LogOnce(string text)
        {
            if (errorLogged) return;
            errorLogged = true;
            Log.Error(logPrefix + text);
        }

        // ---------------- row 525 ----------------
        /// <summary>The loadIDs of MultiplayerWorldComp.factionData (all player factions incl. the spectator).</summary>
        internal static Func<List<int>> FactionDataIds = DefaultIds;
        static List<int> DefaultIds()
        {
            var ids = new List<int>();
            if (!idsLookupDone)
            {
                idsLookupDone = true;   // 27 Nov hang: string lookups scan every mod's types, so look up once per session (this runs every tick)
                // AccessTools.Field(string) throws NullReferenceException when the type is missing, so each lookup gets its own try
                try { worldCompGet = AccessTools.Method("Multiplayer.Client.Multiplayer:get_WorldComp"); } catch (Exception) { worldCompGet = null; }
                try { factionDataField = AccessTools.Field("Multiplayer.Client.MultiplayerWorldComp:factionData"); } catch (Exception) { factionDataField = null; }
                if (worldCompGet != null) worldCompGetHandler = MethodInvoker.GetHandler(worldCompGet);
                factionDataGetter = FastField.MakeGetter<IDictionary>(factionDataField);
            }
            var world = worldCompGetHandler != null ? worldCompGetHandler(null) : worldCompGet?.Invoke(null, null);
            var data = world == null ? null : (factionDataGetter != null ? factionDataGetter(world) : factionDataField?.GetValue(world) as IDictionary);
            if (data != null) foreach (var k in data.Keys) ids.Add((int)k);
            return ids;
        }

        static List<Faction> DefaultFactions()
        {
            var result = new List<Faction>();
            var ids = FactionDataIds();
            ids.Sort();
            var spectator = TribalsEraStore.Spectator();
            foreach (var id in ids)
            {
                if (!testIncludeSpectator && TribalsEraStore.IsSpectatorId(id, spectator)) continue;
                var f = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(x => x.loadID == id);
                if (f != null && f.IsPlayer && (testIncludeSpectator || !TribalsEraStore.IsSpectator(f, spectator))) result.Add(f);
            }
            return result;
        }

        static MethodInfo pushM, popM;
        static Action<Map, Faction, bool> pushFn;
        static Func<Map, Faction> popFn;
        static void DefaultPush(Faction f)
        {
            if (pushFn == null && pushM == null)
            {
                var t = AccessTools.TypeByName("Multiplayer.Client.Factions.FactionExtensions");
                pushM = AccessTools.Method(t, "PushFaction", new[] { typeof(Map), typeof(Faction), typeof(bool) });
                popM = AccessTools.Method(t, "PopFaction", new[] { typeof(Map) });
                if (pushM != null)
                {
                    try { pushFn = AccessTools.MethodDelegate<Action<Map, Faction, bool>>(pushM); } catch { }
                }
                if (popM != null)
                {
                    try { popFn = AccessTools.MethodDelegate<Func<Map, Faction>>(popM); } catch { }
                }
            }
            if (pushFn != null) pushFn(null, f, true);
            else pushM.Invoke(null, new object[] { null, f, true });
        }
        static void DefaultPop()
        {
            if (popFn != null) popFn(null);
            else popM.Invoke(null, new object[] { null });
        }

        /// <summary>Runs <paramref name="body"/> once per faction, each under PushFaction(force) / PopFaction. Returns false when there is nothing to loop.</summary>
        internal static bool RunPerFaction(Action<Faction> body)
        {
            loopStarted = false;
            if (!MP.IsInMultiplayer || !TribalsEraStore.IsActive()) return false;
            var list = TickFactions();
            if (list == null || list.Count == 0) return false;
            loopStarted = true;
            foreach (var f in list)
            {
                PushF(f);
                try { body(f); }
                finally { PopF(); }
            }
            return true;
        }

        static bool TickPrefix(GameComponent __instance)
        {
            if (inLoop) return true;                    // the looped call below: run the stock body
            try
            {
                inLoop = true;
                try { return !RunPerFaction(f => __instance.GameComponentTick()); }
                finally { inLoop = false; }
            }
            catch (Exception e) { LogOnce("row 525: looped tick failed (logged once): " + e); return !loopStarted; }   // failed before the loop (single player, MP check): run stock
        }

        static bool GrantAnimalProjects()
        {
            // Progression Core's prefix on GameComponent_Tribals.ResearchAllAnimalProjects returns false whenever
            // TicksGame > 0, skipping mid-game joiners (row 529) and loaded saves (row 526). Call Progression Core's
            // tick-free idempotent AnimalResearchGrant.TryGrantCultureChain() directly under the active faction,
            // falling back to ResearchAllAnimalProjects only if Progression Core is absent or returns false.
            if (tryGrantCultureChain != null)
            {
                try
                {
                    if (tryGrantCultureChain.Invoke(null, null) is bool granted && granted)
                        return true;
                }
                catch (Exception e)
                {
                    LogOnce("row 526/529: ProgressionCore.AnimalResearchGrant.TryGrantCultureChain failed (logged once): " + e);
                    return false;
                }
            }
            researchAll?.Invoke(null, null);
            return true;
        }

        // ---------------- row 526 ----------------
        static bool FinalizePrefix(GameComponent __instance)
        {
            if (inLoop) return true;
            try
            {
                var anyCulture = false;
                var cultured = new HashSet<Ideo>();
                var uncultured = new HashSet<Ideo>();
                var recovered = new HashSet<Ideo>();
                inLoop = true;
                bool ran;
                try
                {
                    ran = RunPerFaction(f =>
                    {
                        // stock body, under f: FinalizeInit :221-233 without the def write (the def mirror of part 1 owns def.techLevel)
                        var culture = cultureField?.GetValue(null) as ResearchProjectDef;
                        bool hadCulture = culture != null && culture.IsFinished;
                        var era = TribalsEraStore.GetFactionEra(f) ?? f.def.techLevel;
                        bool nonAnimal = era > TechLevel.Animal;
                        bool grantOk = !nonAnimal || GrantAnimalProjects();
                        if (culture != null)
                        {
                            var ideo = f?.ideos?.PrimaryIdeo;
                            if (culture.IsFinished)
                            {
                                anyCulture = true;
                                if (ideo != null)
                                {
                                    cultured.Add(ideo);
                                    // Only ideos whose faction was missing VFET_Culture before this load and just received it
                                    // via GrantAnimalProjects are eligible for one-time classicMode recovery.
                                    if (nonAnimal && !hadCulture)
                                        recovered.Add(ideo);
                                }
                            }
                            else if (grantOk && ideo != null)
                            {
                                uncultured.Add(ideo);
                            }
                        }
                        tryRegister?.Invoke(__instance, null);
                    });
                }
                finally { inLoop = false; }
                if (!ran) return true;

                // Two-pass order-independent classicMode update across distinct ideos (Culture wins on shared ideos).
                foreach (var ideo in uncultured)
                {
                    if (!cultured.Contains(ideo))
                        ideo.classicMode = true;
                }
                if (Find.IdeoManager == null || !Find.IdeoManager.classicMode)
                {
                    foreach (var ideo in recovered)
                    {
                        if (!uncultured.Contains(ideo) && ideo.classicMode)
                        {
                            ideo.classicMode = false;
                            Log.Message(logPrefix + "row 526: cleared classicMode on " + ideo.name + " after granting Animal Culture chain");
                        }
                    }
                }
                if (!anyCulture && Find.IdeoManager != null) Find.IdeoManager.classicMode = true;
                TribalsEraStore.ForceRefresh();
                return false;
            }
            catch (Exception e) { LogOnce("row 526: looped FinalizeInit failed (logged once): " + e); return !loopStarted; }   // failed before the loop: run stock
        }

        // ---------------- row 527 ----------------
        static void ApplyPrefix(object jobRitual, ref bool __state)
        {
            __state = false;
            try
            {
                if (!MP.IsInMultiplayer || !TribalsEraStore.IsActive()) return;
                var f = RitualFaction(jobRitual);
                if (f == null) return;
                PushF(f);
                __state = true;
            }
            catch (Exception e) { LogOnce("row 527: ritual push failed (logged once): " + e); }
        }

        static void ApplyFinalizer(bool __state)
        {
            if (!__state) return;
            try { PopF(); } catch (Exception e) { LogOnce("row 527: ritual pop failed (logged once): " + e); }
        }

        internal static Func<object, Faction> RitualFactionSeam;
        static Faction RitualFaction(object jobRitual)
        {
            if (RitualFactionSeam != null) return RitualFactionSeam(jobRitual);
            var lj = jobRitual as LordJob_Ritual;
            var spectator = TribalsEraStore.Spectator();
            var org = lj?.Organizer?.Faction;
            if (org != null && org.IsPlayer && !TribalsEraStore.IsSpectator(org, spectator)) return org;
            var f = PlayerFactionForTick.ForMap(lj?.Map);
            return f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f, spectator) ? f : null;
        }

        static bool FinishPrefix()
        {
            if (!MP.IsInMultiplayer || !TribalsEraStore.IsActive()) return true;
            var spectator = TribalsEraStore.Spectator();
            var of = Faction.OfPlayer;
            return !TribalsEraStore.IsSpectator(of, spectator);
        }

        // ---------------- row 528 ----------------
        // MP AsyncTimeComp.cs:123 `Find.TickManager.ticksGameInt = mapTicks;` makes TicksGame the MAP clock inside a map tick (LargeFire.Tick calls
        // IncrementLargeFireCounter there), while GameComponentTick runs in the world tick where TicksGame is the world clock. One clock for both:
        // AsyncWorldTimeComp.worldTicks (AsyncWorldTimeComp.cs:69, the world's own count, ++ at :111 after DoSingleTick; the same value in both places).
        static int DefaultClock()
        {
            if (!clockLookupDone)
            {
                clockLookupDone = true;   // 27 Nov hang: string lookups scan every mod's types, so look up once per session (this runs every tick)
                try { asyncWorldTimeGet = AccessTools.Method("Multiplayer.Client.Multiplayer:get_AsyncWorldTime"); } catch (Exception) { asyncWorldTimeGet = null; }
                // 27 Nov field fault: the class is Multiplayer.Client.AsyncTime.AsyncWorldTimeComp in MP 1.7 (the old name found nothing, so TicksGame was used)
                try { worldTicksField = AccessTools.Field("Multiplayer.Client.AsyncTime.AsyncWorldTimeComp:worldTicks"); } catch (Exception) { worldTicksField = null; }
            }
            var w = asyncWorldTimeGet?.Invoke(null, null);
            var f = w == null ? null : worldTicksField;
            if (w != null && f == null) LogOnce("row 528: AsyncWorldTimeComp.worldTicks not found, the large fire counter uses TicksGame");
            if (f != null && !clockLogged)
            {
                clockLogged = true;   // 27 Nov: proof line for Player.log, once per session
                Log.Message(logPrefix + "row 528: ACTIVE in this game: the large fire counter reads AsyncWorldTimeComp.worldTicks");
            }
            return f == null ? Find.TickManager.TicksGame : (int)f.GetValue(w);
        }

        public static int FireClock() => MP.IsInMultiplayer ? MpClock() : Find.TickManager.TicksGame;

        /// <summary>Value the stock `lastLargeFireUpdate != TicksGame` compares with in the component tick: the stored value while the fire ticked
        /// within FireTolerance world ticks (map and world clocks run at different speeds and in any order), the clock otherwise (reset).</summary>
        public static int CompClock(object comp)
        {
            if (!MP.IsInMultiplayer) return Find.TickManager.TicksGame;
            var now = MpClock();
            var last = (int)fFireUpdate.GetValue(comp);
            return last <= now && now - last <= FireTolerance ? last : now;
        }

        static IEnumerable<CodeInstruction> FireTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var get = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksGame));
            var clock = AccessTools.Method(typeof(TribalsEraTick), nameof(FireClock));
            var n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(get)) { n++; yield return new CodeInstruction(OpCodes.Pop) { labels = ci.labels }; yield return new CodeInstruction(OpCodes.Call, clock); }
                else yield return ci;
            }
            if (n != 2) Log.Error(logPrefix + "row 528: IncrementLargeFireCounter has " + n + " TicksGame reads, expected 2");
        }

        static IEnumerable<CodeInstruction> TickTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var get = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksGame));
            var clock = AccessTools.Method(typeof(TribalsEraTick), nameof(CompClock));
            var n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(get))
                {
                    n++;
                    yield return new CodeInstruction(OpCodes.Pop) { labels = ci.labels };
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, clock);
                }
                else yield return ci;
            }
            if (n != 1) Log.Error(logPrefix + "row 528: GameComponentTick has " + n + " TicksGame reads, expected 1");
        }

        // ---------------- row 529 ----------------
        /// <summary>Under the new faction (FactionCreator.cs:95-98 pushes it with force around InitNewGame): the push seeded its store entry from the
        /// pristine era of its def (TribalsEraStore.Swap, missing record), here the game start part of VFET that MP skipped.</summary>
        static void NewFactionPostfix()
        {
            try
            {
                if (!MP.IsInMultiplayer || !TribalsEraStore.IsActive()) return;
                TribalsEraStore.Ensure();
                var spectator = TribalsEraStore.Spectator();
                var of = Faction.OfPlayer;
                if (of == null || TribalsEraStore.IsSpectator(of, spectator)) return;
                var era = TribalsEraStore.GetFactionEra(of) ?? of.def.techLevel;
                if (era > TechLevel.Animal) GrantAnimalProjects();
                var comp = instanceField?.GetValue(null);
                if (comp != null) tryRegister?.Invoke(comp, null);
            }
            catch (Exception e) { LogOnce("row 529: new faction setup failed (logged once): " + e); }
        }
    }
}
