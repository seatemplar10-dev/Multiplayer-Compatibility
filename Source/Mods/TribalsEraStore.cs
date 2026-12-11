using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Row 523 (27 Nov 2026), VFE Tribals: one era (tech level, cornerstone points, cornerstones, ethos, large fire counters, research bookkeeping)
    /// per non-spectator player faction in multifaction MP. Design: pack_tools/ERA_DESIGN.md option (c), changed by the Twin review (q_era523).
    /// The mod keeps ONE set of fields in GameComponent_Tribals and writes the era into the shared FactionDef.techLevel. Here the store is the
    /// truth: a record per faction id, bound to the GameComponent_Tribals instance (a new game or load makes a new instance, so nothing leaks
    /// through a static). Swap(faction) writes the live fields into the record of the faction that was current, loads the record of the new
    /// one into the live fields (in place, so no list is shared between records) and mirrors the defs.
    /// Def mirror (desync 1): every def used by a non-spectator player faction gets the era of the lowest-loadID faction using it, then the new
    /// faction's own def gets its own era. The result depends only on the current faction, so every PC holds the same def values at every tick.
    /// def.techLevel is never copied back into the store (desync 2). The spectator never owns a record: it sees a pristine one each time.
    /// Part 1 only: save/load, old saves and joiners are part 2 (see TODO(part 2)); looped tick, FinalizeInit, Apply and LargeFire are part 3.
    /// </summary>
    public static class TribalsEraStore
    {
        const string logPrefix = "[MPCompat - VFE Tribals] ";

        public sealed class Record
        {
            public TechLevel? playerTechLevel;
            public int availableCornerstonePoints;
            public List<Def> cornerstones = new List<Def>();
            public string ethos;
            public bool ethosLocked;
            public int largeFireActiveTicks;
            public int lastLargeFireUpdate;
            public int lastTickResearchFinished;
            public HashSet<ResearchProjectDef> finishedResearchProjects = new HashSet<ResearchProjectDef>();
        }

        /// <summary>The store of one GameComponent_Tribals instance.</summary>
        public sealed class Store
        {
            public readonly SortedDictionary<int, Record> records = new SortedDictionary<int, Record>();
            /// <summary>eraCurrentFactionId: the faction whose record is in the live fields; -1 before the first Swap.</summary>
            public int eraCurrentFactionId = -1;
            /// <summary>Faction that owned the live fields when the store was created (the one seeded from them).</summary>
            public int seedFactionId = -1;
            /// <summary>False until the first Swap has run the def mirror.</summary>
            public bool mirrored;
        }

        static readonly ConditionalWeakTable<object, Store> stores = new ConditionalWeakTable<object, Store>();

        // ---- environment seams (default: the real Multiplayer internals; the zero-boot D2 replaces them) ----
        internal static Func<bool> IsActive = DefaultIsActive;
        internal static Func<Faction> Spectator = DefaultSpectator;
        internal static Func<Faction> RealPlayer = DefaultRealPlayer;
        internal static Func<object> CompInstance = DefaultCompInstance;
        internal static Func<FactionDef, TechLevel?> Pristine = DefaultPristine;
        /// <summary>Known-false switch for the D2 only: mirror just the new faction's def (the Twin's "weak form"). Never set in the game.</summary>
        internal static bool testMirrorNewOnly;
        internal static int swapCount;
        public static bool HooksInstalled => hooksInstalled;

        static FieldInfo fPoints, fTech, fEthos, fEthosLocked, fCorner, fFireTicks, fFireUpdate, fLastResearch, fFinished;
        static Func<object, int> gPoints, gFireTicks, gFireUpdate, gLastResearch;
        static Action<object, int> sPoints, sFireTicks, sFireUpdate, sLastResearch;
        static Func<object, TechLevel?> gTech;
        static Action<object, TechLevel?> sTech;
        static Func<object, string> gEthos;
        static Action<object, string> sEthos;
        static Func<object, bool> gEthosLocked;
        static Action<object, bool> sEthosLocked;
        static Func<object, IList> gCorner;
        static Action<object, IList> sCorner;
        static Func<object, HashSet<ResearchProjectDef>> gFinished;
        static Action<object, HashSet<ResearchProjectDef>> sFinished;
        static bool fieldsBound, hooksInstalled, errorLogged;
        static FieldInfo multifactionField, mpGameField, spectatorField;
        static Func<object, bool> multifactionGetter;
        static Func<object> mpGameGetter;
        static Func<object, Faction> spectatorFieldGetter;
        static int activeLogged = -1;
        static bool activeLookupDone, spectatorLookupDone;
        static Func<object> gameCompGetter, worldCompGetter;
        static Func<Faction> realPlayerGetter;
        static FieldInfo instanceField;
        static Func<object> instanceGetter;
        static FieldInfo originalTechLevelsField;
        static Func<Dictionary<FactionDef, TechLevel>> originalTechLevelsGetter;
        static readonly Dictionary<FactionDef, TechLevel> startupPristine = new Dictionary<FactionDef, TechLevel>();
        static bool startupPristineCaptured;
        [ThreadStatic] static bool inSwap;
        [ThreadStatic] static Record spectatorScratch;
        [ThreadStatic] static Dictionary<FactionDef, Faction> mirrorByDefScratch;

        static void CaptureStartupPristine()
        {
            if (startupPristineCaptured) return;
            var all = DefDatabase<FactionDef>.AllDefsListForReading;
            if (all == null || all.Count == 0) return;
            startupPristine.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                var def = all[i];
                if (def != null) startupPristine[def] = def.techLevel;
            }
            startupPristineCaptured = true;
        }

        // ---- install (module constructor) ----
        public static void Install(Harmony harmony)
        {
            if (LabOff.Row(523))
            {
                Log.Message(logPrefix + "row 523 switched off by the lab, one era per game as before");
                return;
            }
            var compType = AccessTools.TypeByName("VFETribals.GameComponent_Tribals");
            if (compType == null || !BindFields(compType))
            {
                Log.Error(logPrefix + "row 523: GameComponent_Tribals or one of its era fields not found, era store not installed");
                return;
            }
            var startup = AccessTools.TypeByName("VFETribals.Startup");
            originalTechLevelsField = startup == null ? null : AccessTools.DeclaredField(startup, "originalTechLevels");
            originalTechLevelsGetter = FastField.MakeStaticGetter<Dictionary<FactionDef, TechLevel>>(originalTechLevelsField);
            instanceField = AccessTools.DeclaredField(compType, "Instance");
            instanceGetter = FastField.MakeStaticGetter<object>(instanceField);

            LongEventHandler.ExecuteWhenFinished(CaptureStartupPristine);

            if (!MpLifecycleBridge.SubscribeFactionContextChanged(OnFactionContextChanged, LifecyclePriority.Early, harmony))
            {
                Log.Error(logPrefix + "row 523: MpLifecycleEvents / FactionContext hooks not found, era store not installed");
                return;
            }
            var clearAll = AccessTools.DeclaredMethod("Verse.Profile.MemoryUtility:ClearAllMapsAndWorld");
            if (clearAll != null)
                harmony.Patch(clearAll, postfix: new HarmonyMethod(typeof(TribalsEraStore), nameof(ClearAllPostfix)));
            hooksInstalled = true;
            Log.Message(logPrefix + "row 523: era, points, cornerstones and ethos are kept per player faction in multifaction");
            InstallSave(harmony, compType);
            TribalsEraTick.Install(harmony, compType);   // rows 525-529
        }

        // ================= row 524: save, load, old saves, joiners, SP host =================
        // Save format: the stock nodes keep the CURRENT faction (the same scheme as MP's own save, MultiplayerWorldComp.cs:131-156). New nodes:
        //   eraCurrentFactionId  the faction whose values are in the stock nodes (-1 / absent = old save)
        //   eraStore             every other non-spectator faction: factionId, tech (-1 = null), points, ethos, ethosLocked, fire x2, lastResearch,
        //                        cornerstones and finishedResearchProjects as lists of defNames (strings, so loading needs no Def lookup)

        /// <summary>What LoadingVars read: raw values only. Turned into records at the first Swap (see GetOrCreate).</summary>
        sealed class Pending
        {
            public int currentId = -1;
            public List<TribalsEraRecordData> list;
        }
        static readonly ConditionalWeakTable<object, Pending> pendings = new ConditionalWeakTable<object, Pending>();

        // def.techLevel of the player faction before the stock PostLoadInit write (step 4)
        static FactionDef suppressDef;
        static TechLevel suppressLevel;

        static void InstallSave(Harmony harmony, Type compType)
        {
            if (LabOff.Row(524))
            {
                Log.Message(logPrefix + "row 524 switched off by the lab, era store is not saved");
                return;
            }
            var expose = AccessTools.DeclaredMethod(compType, "ExposeData");
            if (expose == null) { Log.Error(logPrefix + "row 524: GameComponent_Tribals.ExposeData not found, era store not saved"); return; }
            harmony.Patch(expose,
                prefix: new HarmonyMethod(typeof(TribalsEraStore), nameof(ExposePrefix)),
                postfix: new HarmonyMethod(typeof(TribalsEraStore), nameof(ExposePostfix)),
                finalizer: new HarmonyMethod(typeof(TribalsEraStore), nameof(ExposeFinalizer)));
            var unload = AccessTools.DeclaredMethod("Verse.Profile.MemoryUtility:UnloadUnusedUnityAssets");
            if (unload != null)
                harmony.Patch(unload, postfix: new HarmonyMethod(typeof(TribalsEraStore), nameof(UnloadPostfix)) { priority = Priority.Last });
            else Log.Warning(logPrefix + "row 524: MemoryUtility.UnloadUnusedUnityAssets not found, defs are not re-mirrored after it");
            Log.Message(logPrefix + "row 524: the per-faction era store is saved and loaded");
        }

        static void ClearAllPostfix()
        {
            suppressDef = null;
            inSwap = false;
            mirrorByDefScratch?.Clear();
            if (!startupPristineCaptured) return;
            foreach (var kv in startupPristine)
            {
                if (kv.Key != null) kv.Key.techLevel = kv.Value;
            }
        }

        static void StripSpectatorRecords(Store store, Faction spectator)
        {
            if (store == null) return;
            List<int> toRemove = null;
            foreach (var kv in store.records)
            {
                if (IsSpectatorId(kv.Key, spectator))
                {
                    if (toRemove == null) toRemove = new List<int>();
                    toRemove.Add(kv.Key);
                }
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++) store.records.Remove(toRemove[i]);
            }
            if (store.eraCurrentFactionId != -1 && IsSpectatorId(store.eraCurrentFactionId, spectator))
                store.eraCurrentFactionId = -1;
        }

        static void ExposePrefix(object __instance)
        {
            suppressDef = null;
            try
            {
                if (Scribe.mode == LoadSaveMode.Saving)
                {
                    // 1. before the stock nodes are written: the live fields become store[current]
                    if (!IsActive() || !stores.TryGetValue(__instance, out var store)) return;
                    var spec = Spectator();
                    StripSpectatorRecords(store, spec);
                    if (store.eraCurrentFactionId != -1 && !IsSpectatorId(store.eraCurrentFactionId, spec))
                    {
                        if (!store.records.TryGetValue(store.eraCurrentFactionId, out var curRec) || curRec == null)
                            store.records[store.eraCurrentFactionId] = curRec = new Record();
                        SnapshotInto(__instance, curRec, null);
                    }
                }
                else if (Scribe.mode == LoadSaveMode.PostLoadInit && IsActive())
                {
                    // 4. the stock load write Faction.OfPlayer.def.techLevel = playerTechLevel (GameComponent_Tribals.cs:281) must not run in multifaction
                    var of = Faction.OfPlayer;
                    if (of?.def != null) { suppressDef = of.def; suppressLevel = of.def.techLevel; }
                }
            }
            catch (Exception e) { LogOnce("row 524: save/load prefix failed (logged once): " + e); }
        }

        static Exception ExposeFinalizer(Exception __exception)
        {
            if (suppressDef != null)
            {
                suppressDef.techLevel = suppressLevel;
                suppressDef = null;
            }
            return __exception;
        }

        static void ExposePostfix(object __instance)
        {
            try
            {
                var mode = Scribe.mode;
                if (mode == LoadSaveMode.Saving)
                {
                    if (!stores.TryGetValue(__instance, out var store) || !IsActive()) return;
                    var spec = Spectator();
                    StripSpectatorRecords(store, spec);
                    if (store.eraCurrentFactionId == -1 && store.records.Count == 0) return;
                    int cur = store.eraCurrentFactionId;
                    int saveCur = (cur != -1 && !IsSpectatorId(cur, spec)) ? cur : -2;
                    var list = new List<TribalsEraRecordData>();
                    foreach (var kv in store.records)
                    {
                        if (IsSpectatorId(kv.Key, spec)) continue;
                        if (saveCur >= 0 && kv.Key == saveCur) continue;
                        list.Add(ToData(kv.Key, kv.Value));
                    }
                    Scribe_Values.Look(ref saveCur, "eraCurrentFactionId", -1);
                    Scribe_Collections.Look(ref list, "eraStore", LookMode.Deep);
                }
                else if (mode == LoadSaveMode.LoadingVars)
                {
                    stores.Remove(__instance);          // a loaded game never keeps the store of an earlier instance
                    pendings.Remove(__instance);
                    var p = new Pending();
                    Scribe_Values.Look(ref p.currentId, "eraCurrentFactionId", -1);
                    Scribe_Collections.Look(ref p.list, "eraStore", LookMode.Deep);
                    if (p.currentId == -1) p.list = null;
                    pendings.Add(__instance, p);
                }
                else if (mode == LoadSaveMode.PostLoadInit && IsActive())
                {
                    // Self-heal existing saves that recorded the Spectator faction ID (e.g. factionId 35).
                    var spec = Spectator();
                    if (pendings.TryGetValue(__instance, out var pend))
                    {
                        if (pend.list != null)
                            pend.list.RemoveAll(d => d == null || IsSpectatorId(d.factionId, spec));
                        if (pend.currentId >= 0 && IsSpectatorId(pend.currentId, spec))
                            pend.currentId = -2;
                    }
                    if (stores.TryGetValue(__instance, out var st))
                        StripSpectatorRecords(st, spec);
                }
            }
            catch (Exception e) { LogOnce("row 524: save/load failed (logged once): " + e); }
        }

        static void UnloadPostfix()
        {
            try
            {
                if (Current.Game == null || Scribe.mode != LoadSaveMode.Inactive || !fieldsBound || !IsActive()) return;
                var comp = CompInstance();
                if (comp == null || !stores.TryGetValue(comp, out var store) || store.eraCurrentFactionId == -1) return;
                store.mirrored = false;      // the mod restores every def to its pristine era here; mirror again for the current faction
                SafeSwap();
            }
            catch (Exception e) { LogOnce("row 524: re-mirror after unload failed (logged once): " + e); }
        }

        static void LogOnce(string text)
        {
            if (errorLogged) return;
            errorLogged = true;
            Log.Error(logPrefix + text);
        }

        static TribalsEraRecordData ToData(int id, Record r)
        {
            var d = new TribalsEraRecordData
            {
                factionId = id, tech = r.playerTechLevel.HasValue ? (int)r.playerTechLevel.Value : -1, points = r.availableCornerstonePoints,
                ethos = r.ethos, ethosLocked = r.ethosLocked, fireTicks = r.largeFireActiveTicks, fireUpdate = r.lastLargeFireUpdate,
                lastResearch = r.lastTickResearchFinished,
            };
            foreach (var c in r.cornerstones) if (c != null) d.cornerstones.Add(c.defName);
            foreach (var f in r.finishedResearchProjects) if (f != null) d.finished.Add(f.defName);
            return d;
        }

        static Record FromData(TribalsEraRecordData d)
        {
            var r = new Record
            {
                playerTechLevel = d.tech >= 0 ? (TechLevel?)(TechLevel)d.tech : null, availableCornerstonePoints = d.points, ethos = d.ethos,
                ethosLocked = d.ethosLocked, largeFireActiveTicks = d.fireTicks, lastLargeFireUpdate = d.fireUpdate, lastTickResearchFinished = d.lastResearch,
            };
            var cornerType = fCorner.FieldType.IsGenericType ? fCorner.FieldType.GetGenericArguments()[0] : typeof(Def);
            foreach (var n in d.cornerstones)
            {
                var def = ResolveDef(cornerType, n);
                if (def != null) r.cornerstones.Add(def);
            }
            foreach (var n in d.finished) if (ResolveDef(typeof(ResearchProjectDef), n) is ResearchProjectDef rp) r.finishedResearchProjects.Add(rp);
            return r;
        }

        static Def ResolveDef(Type defType, string name)
        {
            try
            {
                var db = typeof(DefDatabase<>).MakeGenericType(defType);
                return db.GetMethod("GetNamedSilentFail", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null)?.Invoke(null, new object[] { name }) as Def;
            }
            catch (Exception) { return null; }
        }

        static Record CopyRecord(Record s)
        {
            var r = new Record
            {
                playerTechLevel = s.playerTechLevel, availableCornerstonePoints = s.availableCornerstonePoints, ethos = s.ethos, ethosLocked = s.ethosLocked,
                largeFireActiveTicks = s.largeFireActiveTicks, lastLargeFireUpdate = s.lastLargeFireUpdate, lastTickResearchFinished = s.lastTickResearchFinished,
            };
            r.cornerstones.AddRange(s.cornerstones);
            r.finishedResearchProjects = new HashSet<ResearchProjectDef>(s.finishedResearchProjects);
            return r;
        }

        /// <summary>Row 524 step 3, run by the first Swap after a load (not FinalizeInit: Faction objects and the spectator exist at the first Swap, and
        /// the first Swap is the first reader of the store; the FinalizeInit loop is part 3). Returns false when no load data is waiting (new game, SP host).</summary>
        static bool SeedFromLoad(object comp, Store store, Faction spectator)
        {
            if (Scribe.mode != LoadSaveMode.Inactive) return false;
            if (!pendings.TryGetValue(comp, out var pend)) return false;
            pendings.Remove(comp);
            var stock = Snapshot(comp, null);          // the stock nodes: the current faction's values
            if (pend.currentId != -1 && pend.list != null)
            {
                bool currentIsReal = pend.currentId >= 0 && !IsSpectatorId(pend.currentId, spectator);
                foreach (var d in pend.list)
                {
                    if (d == null) continue;
                    if (currentIsReal && d.factionId == pend.currentId) continue;
                    if (IsSpectatorId(d.factionId, spectator)) continue;
                    store.records[d.factionId] = FromData(d);
                }
                if (currentIsReal)
                {
                    store.records[pend.currentId] = stock;
                    store.eraCurrentFactionId = pend.currentId;    // the live fields ARE store[currentId] already (same values on every PC)
                    store.seedFactionId = pend.currentId;
                }
                else
                {
                    store.eraCurrentFactionId = -1;
                    store.seedFactionId = -1;
                }
            }
            else
            {
                // old save: every non-spectator player faction gets its own deep copy of the stock values; no faction owns the live fields
                var factions = Find.FactionManager.AllFactionsListForReading;
                for (var i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (f == null || f.def == null || !f.IsPlayer || IsSpectator(f, spectator) || store.records.ContainsKey(f.loadID)) continue;
                    var copy = CopyRecord(stock);
                    if (copy.playerTechLevel == null) copy.playerTechLevel = Pristine(f.def) ?? f.def.techLevel;
                    store.records[f.loadID] = copy;
                }
            }
            return true;
        }

        static bool BindFields(Type t)
        {
            fPoints = AccessTools.DeclaredField(t, "availableCornerstonePoints");
            fTech = AccessTools.DeclaredField(t, "playerTechLevel");
            fEthos = AccessTools.DeclaredField(t, "ethos");
            fEthosLocked = AccessTools.DeclaredField(t, "ethosLocked");
            fCorner = AccessTools.DeclaredField(t, "cornerstones");
            fFireTicks = AccessTools.DeclaredField(t, "largeFireActiveTicks");
            fFireUpdate = AccessTools.DeclaredField(t, "lastLargeFireUpdate");
            fLastResearch = AccessTools.DeclaredField(t, "lastTickResearchFinished");
            fFinished = AccessTools.DeclaredField(t, "finishedResearchProjects");
            fieldsBound = new[] { fPoints, fTech, fEthos, fEthosLocked, fCorner, fFireTicks, fFireUpdate, fLastResearch, fFinished }.All(f => f != null);
            if (fieldsBound)
            {
                gPoints = FastField.MakeGetter<int>(fPoints);
                sPoints = FastField.MakeSetter<int>(fPoints);
                gTech = FastField.MakeGetter<TechLevel?>(fTech);
                sTech = FastField.MakeSetter<TechLevel?>(fTech);
                gEthos = FastField.MakeGetter<string>(fEthos);
                sEthos = FastField.MakeSetter<string>(fEthos);
                gEthosLocked = FastField.MakeGetter<bool>(fEthosLocked);
                sEthosLocked = FastField.MakeSetter<bool>(fEthosLocked);
                gCorner = FastField.MakeGetter<IList>(fCorner);
                sCorner = FastField.MakeSetter<IList>(fCorner);
                gFireTicks = FastField.MakeGetter<int>(fFireTicks);
                sFireTicks = FastField.MakeSetter<int>(fFireTicks);
                gFireUpdate = FastField.MakeGetter<int>(fFireUpdate);
                sFireUpdate = FastField.MakeSetter<int>(fFireUpdate);
                gLastResearch = FastField.MakeGetter<int>(fLastResearch);
                sLastResearch = FastField.MakeSetter<int>(fLastResearch);
                gFinished = FastField.MakeGetter<HashSet<ResearchProjectDef>>(fFinished);
                sFinished = FastField.MakeSetter<HashSet<ResearchProjectDef>>(fFinished);
            }
            return fieldsBound;
        }

        /// <summary>Binds the fields on a type without installing hooks (D2 harness).</summary>
        internal static bool BindForTest(Type compType)
        {
            instanceField = AccessTools.DeclaredField(compType, "Instance");
            instanceGetter = FastField.MakeStaticGetter<object>(instanceField);
            var startup = AccessTools.TypeByName("VFETribals.Startup");
            originalTechLevelsField = startup == null ? null : AccessTools.DeclaredField(startup, "originalTechLevels");
            originalTechLevelsGetter = FastField.MakeStaticGetter<Dictionary<FactionDef, TechLevel>>(originalTechLevelsField);
            return BindFields(compType);
        }

        // ---- hooks ----
        static void OnFactionContextChanged(Faction faction) { if (Scribe.mode == LoadSaveMode.Inactive) SafeSwap(); }

        static void SafeSwap()
        {
            if (Scribe.mode != LoadSaveMode.Inactive) return;
            try { Swap(Faction.OfPlayer); }
            catch (Exception e)
            {
                if (errorLogged) return;
                errorLogged = true;
                Log.Error(logPrefix + "row 523: era swap failed (logged once): " + e);
            }
        }

        /// <summary>Start of every MPC sim entry of this module: the raw ofPlayer write of SidebarPatch.cs:14 does not go through Push/Pop.</summary>
        public static void Ensure()
        {
            if (Scribe.mode != LoadSaveMode.Inactive || !fieldsBound || !IsActive()) return;
            var of = Faction.OfPlayer;
            if (of == null) return;
            var comp = CompInstance();
            if (comp != null && stores.TryGetValue(comp, out var store) && store.eraCurrentFactionId == of.loadID && store.mirrored) return;
            SafeSwap();
        }

        /// <summary>Forces a full re-swap and def mirror for the active faction (used after FinalizeInit or era updates).</summary>
        public static void ForceRefresh()
        {
            if (Scribe.mode != LoadSaveMode.Inactive || !fieldsBound || !IsActive()) return;
            var comp = CompInstance();
            if (comp != null && stores.TryGetValue(comp, out var store))
                store.mirrored = false;
            SafeSwap();
        }

        /// <summary>Authoritatively updates a player faction's VFET era in both the store and live fields/def mirror.</summary>
        public static void SetFactionEra(Faction faction, TechLevel newLevel)
        {
            if (faction == null || !faction.IsPlayer || !fieldsBound) return;
            var comp = CompInstance();
            if (comp == null) return;
            var spec = Spectator();
            if (IsSpectator(faction, spec)) return;

            if (IsActive() && Scribe.mode == LoadSaveMode.Inactive)
            {
                var store = GetOrCreate(comp, faction, spec);
                if (!store.records.TryGetValue(faction.loadID, out var rec))
                    store.records[faction.loadID] = rec = PristineRecord(faction.def);
                rec.playerTechLevel = newLevel;
                if (store.eraCurrentFactionId == faction.loadID)
                    fTech.SetValue(comp, (TechLevel?)newLevel);
                store.mirrored = false;
                SafeSwap();
            }
            else
            {
                fTech.SetValue(comp, (TechLevel?)newLevel);
                if (faction.def != null) faction.def.techLevel = newLevel;
            }
        }

        /// <summary>Reads a real player faction's authoritative era without mutating state.</summary>
        public static TechLevel? GetFactionEra(Faction faction)
        {
            if (faction == null || !faction.IsPlayer) return null;
            var spec = Spectator();
            if (IsSpectator(faction, spec)) return null;
            var comp = CompInstance();
            if (comp != null && fieldsBound)
            {
                if (IsActive() && stores.TryGetValue(comp, out var store))
                {
                    if (store.eraCurrentFactionId == faction.loadID)
                    {
                        var live = (TechLevel?)fTech.GetValue(comp);
                        if (live.HasValue && live.Value != TechLevel.Undefined) return live.Value;
                    }
                    if (store.records.TryGetValue(faction.loadID, out var rec) && rec.playerTechLevel.HasValue && rec.playerTechLevel.Value != TechLevel.Undefined)
                        return rec.playerTechLevel.Value;
                }
                else if (faction == Faction.OfPlayerSilentFail)
                {
                    var live = (TechLevel?)fTech.GetValue(comp);
                    if (live.HasValue && live.Value != TechLevel.Undefined) return live.Value;
                }
            }
            return Pristine(faction.def) ?? faction.def?.techLevel;
        }

        /// <summary>Reads a real player faction's authoritative cornerstones list without mutating state.</summary>
        public static List<Def> GetFactionCornerstones(Faction faction)
        {
            if (faction == null || !faction.IsPlayer || !fieldsBound) return null;
            var spec = Spectator();
            if (IsSpectator(faction, spec)) return null;
            var comp = CompInstance();
            if (comp == null) return null;
            if (IsActive() && stores.TryGetValue(comp, out var store))
            {
                if (store.eraCurrentFactionId != faction.loadID)
                {
                    return store.records.TryGetValue(faction.loadID, out var rec) && rec?.cornerstones != null
                        ? new List<Def>(rec.cornerstones)
                        : null;
                }
            }
            if (fCorner.GetValue(comp) is IEnumerable live)
            {
                var res = new List<Def>();
                foreach (var o in live) if (o is Def d) res.Add(d);
                return res;
            }
            return null;
        }

        public static Store StoreOf(object comp) => comp != null && stores.TryGetValue(comp, out var s) ? s : null;

        // ---- the swap ----
        public static void Swap(Faction nw)
        {
            if (nw == null || Scribe.mode != LoadSaveMode.Inactive || !fieldsBound || !IsActive() || inSwap) return;
            var comp = CompInstance();
            if (comp == null) return;
            inSwap = true;
            try
            {
                var spectator = Spectator();
                var store = GetOrCreate(comp, nw, spectator);
                if (nw.loadID == store.eraCurrentFactionId && store.mirrored) return;
                swapCount++;

                // 1. write the live fields into the record of the faction that was current (never for the spectator, never def.techLevel)
                if (store.eraCurrentFactionId != -1 && !IsSpectatorId(store.eraCurrentFactionId, spectator))
                {
                    if (!store.records.TryGetValue(store.eraCurrentFactionId, out var prevRec) || prevRec == null)
                        store.records[store.eraCurrentFactionId] = prevRec = new Record();
                    SnapshotInto(comp, prevRec, null);
                }

                // 2. load the record of the new faction into the live fields
                Record rec;
                if (IsSpectator(nw, spectator))
                {
                    var scr = spectatorScratch ?? (spectatorScratch = new Record());
                    scr.playerTechLevel = Pristine(nw.def) ?? nw.def.techLevel;
                    rec = scr;
                }
                else
                {
                    if (!store.records.TryGetValue(nw.loadID, out rec) || rec == null)
                    {
                        store.records[nw.loadID] = rec = PristineRecord(nw.def);
                    }
                }
                Load(comp, rec);
                store.eraCurrentFactionId = nw.loadID;

                // 3. mirror the defs: a function of the current faction only
                store.mirrored = false;
                Mirror(store, nw, rec, spectator);
                store.mirrored = true;
            }
            finally
            {
                inSwap = false;
            }
        }

        static Store GetOrCreate(object comp, Faction nw, Faction spectator)
        {
            if (stores.TryGetValue(comp, out var existing)) return existing;
            var store = new Store();
            // Row 524 (5b): after a load the seed comes from the SAVE (eraCurrentFactionId, or the old-save copy rule), the same on every PC.
            // RealPlayer() below is the LOCAL faction of each PC and differs between PCs, so it is only used when no load data is waiting
            // (new game, or an SP save hosted by HostUtil.cs:83: one player faction).
            if (SeedFromLoad(comp, store, spectator)) { stores.Add(comp, store); return store; }
            // The live fields belong to the faction that was current when the store is first created: the local player faction (HostUtil.cs:83
            // hosts a single player save: that colony keeps its era). Falls back to the new faction when it is not the spectator.
            Faction owner = null;
            try { owner = RealPlayer(); } catch (Exception) { }
            if (owner == null || IsSpectator(owner, spectator)) owner = nw;
            if (!IsSpectator(owner, spectator))
            {
                store.seedFactionId = owner.loadID;
                store.records[owner.loadID] = Snapshot(comp, owner.def);
            }
            stores.Add(comp, store);
            return store;
        }

        static void Mirror(Store store, Faction nw, Record rec, Faction spectator)
        {
            try
            {
                if (!testMirrorNewOnly)
                {
                    var factions = Find.FactionManager.AllFactionsListForReading;
                    var byDef = mirrorByDefScratch ?? (mirrorByDefScratch = new Dictionary<FactionDef, Faction>(8));
                    byDef.Clear();
                    for (var i = 0; i < factions.Count; i++)
                    {
                        var f = factions[i];
                        if (f == null || f.def == null || !f.IsPlayer || IsSpectator(f, spectator)) continue;
                        if (!byDef.TryGetValue(f.def, out var c) || f.loadID < c.loadID) byDef[f.def] = f;
                    }
                    foreach (var kv in byDef)
                    {
                        var c = kv.Value;
                        if (!store.records.TryGetValue(c.loadID, out var cr)) store.records[c.loadID] = cr = PristineRecord(c.def);
                        SetDef(c.def, cr.playerTechLevel);
                    }
                }
            }
            finally
            {
                if (nw?.def != null)
                    SetDef(nw.def, rec?.playerTechLevel);
            }
        }

        static void SetDef(FactionDef def, TechLevel? era)
        {
            var level = era ?? Pristine(def);
            if (level.HasValue) def.techLevel = level.Value;
        }

        // ---- records ----
        static Record PristineRecord(FactionDef def) => new Record { playerTechLevel = Pristine(def) ?? def.techLevel };

        /// <summary>Copies the live fields (own list and set copies). <paramref name="techFallbackDef"/>: for the seed, a null live era becomes that def's current era.</summary>
        static Record Snapshot(object comp, FactionDef techFallbackDef)
        {
            var r = new Record();
            SnapshotInto(comp, r, techFallbackDef);
            return r;
        }

        /// <summary>Refills an existing Record in place from live fields (zero Record/List/HashSet allocation per swap).</summary>
        static void SnapshotInto(object comp, Record r, FactionDef techFallbackDef)
        {
            r.playerTechLevel = gTech != null ? gTech(comp) : (TechLevel?)fTech.GetValue(comp);
            r.availableCornerstonePoints = gPoints != null ? gPoints(comp) : (int)fPoints.GetValue(comp);
            r.ethos = gEthos != null ? gEthos(comp) : (string)fEthos.GetValue(comp);
            r.ethosLocked = gEthosLocked != null ? gEthosLocked(comp) : (bool)fEthosLocked.GetValue(comp);
            r.largeFireActiveTicks = gFireTicks != null ? gFireTicks(comp) : (int)fFireTicks.GetValue(comp);
            r.lastLargeFireUpdate = gFireUpdate != null ? gFireUpdate(comp) : (int)fFireUpdate.GetValue(comp);
            r.lastTickResearchFinished = gLastResearch != null ? gLastResearch(comp) : (int)fLastResearch.GetValue(comp);
            if (r.playerTechLevel == null && techFallbackDef != null) r.playerTechLevel = techFallbackDef.techLevel;

            r.cornerstones.Clear();
            var liveList = gCorner != null ? gCorner(comp) : fCorner.GetValue(comp) as IList;
            if (liveList != null)
            {
                for (int i = 0; i < liveList.Count; i++)
                    r.cornerstones.Add((Def)liveList[i]);
            }
            else if (fCorner.GetValue(comp) is IEnumerable live)
            {
                foreach (var o in live) r.cornerstones.Add((Def)o);
            }

            r.finishedResearchProjects.Clear();
            var fin = gFinished != null ? gFinished(comp) : fFinished.GetValue(comp) as HashSet<ResearchProjectDef>;
            if (fin != null)
            {
                foreach (var p in fin) r.finishedResearchProjects.Add(p);
            }
        }

        /// <summary>Writes the record into the live fields. Lists and the set are refilled in place so the live object never aliases a record.</summary>
        static void Load(object comp, Record r)
        {
            if (sTech != null) sTech(comp, r.playerTechLevel); else fTech.SetValue(comp, r.playerTechLevel);
            if (sPoints != null) sPoints(comp, r.availableCornerstonePoints); else fPoints.SetValue(comp, r.availableCornerstonePoints);
            if (sEthos != null) sEthos(comp, r.ethos); else fEthos.SetValue(comp, r.ethos);
            if (sEthosLocked != null) sEthosLocked(comp, r.ethosLocked); else fEthosLocked.SetValue(comp, r.ethosLocked);
            if (sFireTicks != null) sFireTicks(comp, r.largeFireActiveTicks); else fFireTicks.SetValue(comp, r.largeFireActiveTicks);
            if (sFireUpdate != null) sFireUpdate(comp, r.lastLargeFireUpdate); else fFireUpdate.SetValue(comp, r.lastLargeFireUpdate);
            if (sLastResearch != null) sLastResearch(comp, r.lastTickResearchFinished); else fLastResearch.SetValue(comp, r.lastTickResearchFinished);

            var list = gCorner != null ? gCorner(comp) : fCorner.GetValue(comp) as IList;
            if (list == null)
            {
                list = (IList)Activator.CreateInstance(fCorner.FieldType);
                if (sCorner != null) sCorner(comp, list); else fCorner.SetValue(comp, list);
            }
            list.Clear();
            for (int i = 0; i < r.cornerstones.Count; i++) list.Add(r.cornerstones[i]);

            var set = gFinished != null ? gFinished(comp) : fFinished.GetValue(comp) as HashSet<ResearchProjectDef>;
            if (set == null)
            {
                set = new HashSet<ResearchProjectDef>();
                if (sFinished != null) sFinished(comp, set); else fFinished.SetValue(comp, set);
            }
            set.Clear();
            foreach (var p in r.finishedResearchProjects) set.Add(p);
        }

        // ---- helpers ----
        internal static bool IsSpectator(Faction f) => IsSpectator(f, Spectator?.Invoke());

        internal static bool IsSpectator(Faction f, Faction spectator)
        {
            if (f == null) return false;
            if (spectator != null) return f.loadID == spectator.loadID;
            return MP.IsInMultiplayer && f.IsPlayer && f.Hidden && f.Name == "Spectator";
        }

        internal static bool IsSpectatorId(int id) => IsSpectatorId(id, Spectator?.Invoke());

        internal static bool IsSpectatorId(int id, Faction spectator)
        {
            if (spectator != null) return spectator.loadID == id;
            if (!MP.IsInMultiplayer || Find.World == null || Find.World.factionManager == null) return false;
            var list = Find.World.factionManager.AllFactionsListForReading;
            for (int i = 0; i < list.Count; i++)
            {
                var f = list[i];
                if (f != null && f.loadID == id)
                    return f.IsPlayer && f.Hidden && f.Name == "Spectator";
            }
            return false;
        }

        static bool DefaultIsActive()
        {
            if (!MP.IsInMultiplayer) return false;
            try
            {
                if (!activeLookupDone)
                {
                    // 27 Nov hang: a failed lookup was retried on EVERY faction push, and each miss scans every type of every mod (map generation froze).
                    // Look up once per session, success or not.
                    activeLookupDone = true;
                    // 27 Nov field fault: the class is Multiplayer.Client.Comp.MultiplayerGameComp in MP 1.7 (the old name found nothing, so this was always false)
                    multifactionField = AccessTools.Field("Multiplayer.Client.Comp.MultiplayerGameComp:multifaction");
                    multifactionGetter = FastField.MakeGetter<bool>(multifactionField);
                    mpGameField = AccessTools.Field("Multiplayer.Client.Multiplayer:game");
                    mpGameGetter = FastField.MakeStaticGetter<object>(mpGameField);
                    var getter = AccessTools.PropertyGetter("Multiplayer.Client.Multiplayer:GameComp");
                    gameCompGetter = getter == null ? null : (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), getter);
                    if (multifactionField == null || gameCompGetter == null)
                        Log.Warning(logPrefix + "row 523: MultiplayerGameComp.multifaction not found, one era per game as before");
                }
                if (multifactionField == null || gameCompGetter == null) return false;
                if (mpGameField != null && (mpGameGetter != null ? mpGameGetter() : mpGameField.GetValue(null)) == null) return false;
                var gc = gameCompGetter();
                if (gc == null) return false;
                var on = multifactionGetter != null ? multifactionGetter(gc) : (bool)multifactionField.GetValue(gc);
                // 27 Nov: one line each time the value changes, so Player.log shows whether the era store really runs (the start lines print either way)
                if ((on ? 1 : 0) != activeLogged)
                {
                    activeLogged = on ? 1 : 0;
                    Log.Message(logPrefix + (on ? "row 523: ACTIVE in this game: multifaction is on, each player faction keeps its own era"
                                                : "row 523: multifaction is off in this game, one era for all players (stock)"));
                }
                return on;
            }
            catch (Exception e)
            {
                Log.WarningOnce("[MPCompat - VFE Tribals] row 523: the multifaction flag is not readable, one era per game as before: " + e.GetType().Name, 52352300);
                return false;
            }
        }

        static Faction DefaultSpectator()
        {
            try
            {
                if (!spectatorLookupDone)
                {
                    spectatorLookupDone = true;   // 27 Nov hang: look up once per session, success or not
                    spectatorField = AccessTools.Field("Multiplayer.Client.MultiplayerWorldComp:spectatorFaction");
                    spectatorFieldGetter = FastField.MakeGetter<Faction>(spectatorField);
                    var getter = AccessTools.PropertyGetter("Multiplayer.Client.Multiplayer:WorldComp");
                    worldCompGetter = getter == null ? null : (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), getter);
                }
                if (spectatorField == null || worldCompGetter == null) return null;
                var wc = worldCompGetter();
                if (wc == null) return null;
                return spectatorFieldGetter != null ? spectatorFieldGetter(wc) : spectatorField.GetValue(wc) as Faction;
            }
            catch (Exception) { return null; }
        }

        static Faction DefaultRealPlayer()
        {
            if (realPlayerGetter == null)
                realPlayerGetter = (Func<Faction>)Delegate.CreateDelegate(typeof(Func<Faction>), AccessTools.PropertyGetter("Multiplayer.Client.Multiplayer:RealPlayerFaction"));
            return realPlayerGetter();
        }

        static object DefaultCompInstance() => instanceGetter != null ? instanceGetter() : instanceField?.GetValue(null);

        static TechLevel? DefaultPristine(FactionDef def)
        {
            if (def == null) return null;
            var table = originalTechLevelsGetter != null
                ? originalTechLevelsGetter()
                : originalTechLevelsField?.GetValue(null) as Dictionary<FactionDef, TechLevel>;
            if (table != null && table.TryGetValue(def, out var level))
                return level;
            if (startupPristineCaptured && startupPristine.TryGetValue(def, out var snap))
                return snap;
            return null;
        }
    }

    /// <summary>Row 524: save record of one faction (top-level so Scribe finds it by name in any assembly scan).</summary>
    public sealed class TribalsEraRecordData : IExposable
    {
        public int factionId, tech = -1, points, fireTicks, fireUpdate, lastResearch;
        public string ethos;
        public bool ethosLocked;
        public List<string> cornerstones = new List<string>();
        public List<string> finished = new List<string>();
        public void ExposeData()
        {
            Scribe_Values.Look(ref factionId, "factionId", 0);
            Scribe_Values.Look(ref tech, "tech", -1);
            Scribe_Values.Look(ref points, "points", 0);
            Scribe_Values.Look(ref ethos, "ethos");
            Scribe_Values.Look(ref ethosLocked, "ethosLocked", false);
            Scribe_Values.Look(ref fireTicks, "fireTicks", 0);
            Scribe_Values.Look(ref fireUpdate, "fireUpdate", 0);
            Scribe_Values.Look(ref lastResearch, "lastResearch", 0);
            Scribe_Collections.Look(ref cornerstones, "cornerstones", LookMode.Value);
            Scribe_Collections.Look(ref finished, "finished", LookMode.Value);
            if (cornerstones == null) cornerstones = new List<string>();
            if (finished == null) finished = new List<string>();
        }
    }
}
