using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Hegemony - Faction Territories and Vassalage 2 by Jaeger972 (+ Jaeger's Utility Framework)</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3825320105"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3825311621"/>
    [MpCompatFor("jaeger972.factionterritories2")]
    public class Hegemony
    {
        // Stage 1 "AI world" (FIXES row 299, REPORT-2026-10-29-new-mods.md). Hegemony is deterministic inside the tick
        // (seeded hashes, no System.Random, no threads), but it plans in the background per frame:
        // - 5 WorldComponentUpdate overrides drain JUF WorkQueues (campaigns, armies, trade, supply, upgrades, territory,
        //   site assignment, worksites, market) under a Stopwatch budget, with Rand, outside the synced tick.
        // - TerritorySolver refreshes on Time.realtimeSinceStartup. PartyRoutes cuts native world paths on a Stopwatch
        //   and waits for Time.frameCount. FactionPowers is a 2500-tick cache that a UI read can rebuild.
        // In MP the Update bodies run from the world tick instead, every budget is a fixed step count, the timers are
        // tick based, and UI reads cannot rebuild sim caches. Not needed: the static failed-route cache and ~70 unsaved
        // scheduling fields, because the host saves and reloads at every join point and those reset on a world change.
        // Both PCs need identical Hegemony mod settings (the sim reads its 461 rules). The co-op fork (S9) keeps the
        // host's rules in the save and syncs changes, so there only the Workshop build needs matching local settings.

        private static readonly string[] UpdateDrivenComponents =
        {
            "FactionTerritories2.Component",
            "FactionTerritories2.LandmarkHoldings",
            "FactionTerritories2.WorksiteSupport",
            "FactionTerritories2.Market",
            "FactionTerritories2.Operations",
        };

        private static Type[] updateTypes;
        private static bool runningFromTick;
        private static FastInvokeHandler workQueueProcess;
        private static WeakReference cachedUpdateWorld = new WeakReference(null);
        private static List<WorldComponent> cachedUpdateList;
        private static int cachedUpdateCompCount = -1;
        private static int cachedUpdateListVersion = -1;
        private static WorldComponent[] cachedUpdateComps;
        private static Func<List<WorldComponent>, int> getListVersion;
        private static readonly CurrentCacheEntry[] currentSlots = new CurrentCacheEntry[32];
        private static int currentSlotCount;

        private static readonly string[] PureCurrentComponents =
        {
            "FactionTerritories2.Appearance",
            "FactionTerritories2.CapitalComponent",
            "FactionTerritories2.Component",
            "FactionTerritories2.ExpansionComponent",
            "FactionTerritories2.FactionFealty",
            "FactionTerritories2.GrandEducation",
            "FactionTerritories2.GrandWorks",
            "FactionTerritories2.HegemonyIntegrationState",
            "FactionTerritories2.LandmarkHoldings",
            "FactionTerritories2.Market",
            "FactionTerritories2.MerchantStockLedger",
            "FactionTerritories2.Operations",
            "FactionTerritories2.OutpostLinks",
            "FactionTerritories2.PlayerDomain",
            "FactionTerritories2.PopulationIntakes",
            "FactionTerritories2.SettlementAutomation",
            "FactionTerritories2.SettlementRetaliation",
            "FactionTerritories2.SettlementTutorial",
            "FactionTerritories2.SlaveRebellions",
            "FactionTerritories2.Stewardship",
            "FactionTerritories2.SupplyNetwork",
            "FactionTerritories2.TerritorialTaxes",
            "FactionTerritories2.TroopGearTags",
            "FactionTerritories2.Wd2ConversionPopulation",
        };

        private static readonly string[] GameGatedCurrentComponents =
        {
            "FactionTerritories2.TechnologyUplifts",
        };
        private static Func<object, Queue<IEnumerator<bool>>> wqGetJobs;
        private static Func<object, Queue<IEnumerator<bool>>> wqGetPriorityJobs;
        private static Func<object, bool> wqGetProcessing;
        private static Action<object, bool> wqSetProcessing;
        private static Func<Delegate> wqGetDiagnosticSample;
        private static bool fastWorkQueueReady;

        private const int TerritoryRefreshTicks = 2500;
        private static AccessTools.FieldRef<object, float> solverNextCheck;
        private static WeakReference lastSolver = new WeakReference(null);
        private static int nextTerritoryTick;

        private static MethodInfo frameCountReplacement;
        private static MethodInfo millisecondsReplacement;
        private static int replacedFrameReads;
        private static int replacedMillisecondReads;

        private static FieldInfo powersWorld;
        private static FieldInfo powersUntil;
        private static FieldInfo powersValues;

        public Hegemony(ModContentPack mod)
        {
            // lab switch row 299 (package G, 17 Nov): off = old behaviour (Stage 1 module not installed)
            if (LabOff.Row(299)) return;
            // F1: frame-driven work queues run from the world tick, with a fixed step count and no wall clock.
            updateTypes = UpdateDrivenComponents.Select(AccessTools.TypeByName).ToArray();
            foreach (var type in updateTypes)
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(WorldComponent.WorldComponentUpdate)),
                    prefix: new HarmonyMethod(typeof(Hegemony), nameof(SkipFrameUpdate)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.Component:WorldComponentTick"),
                postfix: new HarmonyMethod(typeof(Hegemony), nameof(RunUpdatesFromTick)));

            var wqType = AccessTools.TypeByName("JaegerUtilityFramework.WorkQueue");
            workQueueProcess = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(wqType, "Process", new[] { typeof(int), typeof(double) }));
            if (wqType != null)
            {
                wqGetJobs = FastField.MakeGetter<Queue<IEnumerator<bool>>>(AccessTools.DeclaredField(wqType, "jobs"));
                wqGetPriorityJobs = FastField.MakeGetter<Queue<IEnumerator<bool>>>(AccessTools.DeclaredField(wqType, "priorityJobs"));
                wqGetProcessing = FastField.MakeGetter<bool>(AccessTools.DeclaredField(wqType, "processing"));
                wqSetProcessing = FastField.MakeSetter<bool>(AccessTools.DeclaredField(wqType, "processing"));
                wqGetDiagnosticSample = FastField.MakeStaticGetter<Delegate>(AccessTools.DeclaredField(wqType, "DiagnosticSample"));
                fastWorkQueueReady = wqGetJobs != null && wqGetPriorityJobs != null && wqGetProcessing != null && wqSetProcessing != null && wqGetDiagnosticSample != null;
            }
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.WorldWorkBudget:Process"),
                prefix: new HarmonyMethod(typeof(Hegemony), nameof(FixedStepBudget)));

            // The tutorial offer opens a window and writes saved world flags on one PC.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.SettlementTutorial:WorldComponentUpdate"),
                prefix: new HarmonyMethod(typeof(Hegemony), nameof(SkipInMultiplayer)));

            // F2: territory refresh on a tick gate in place of Time.realtimeSinceStartup (5 s).
            var solverType = AccessTools.TypeByName("FactionTerritories2.TerritorySolver");
            solverNextCheck = AccessTools.FieldRefAccess<float>(solverType, "nextCheck");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(solverType, "Update"),
                prefix: new HarmonyMethod(typeof(Hegemony), nameof(PreTerritoryUpdate)),
                postfix: new HarmonyMethod(typeof(Hegemony), nameof(PostTerritoryUpdate)));

            // F3: native world route search. Drop the Stopwatch cut-off and wait for the next tick, not the next frame.
            frameCountReplacement = AccessTools.DeclaredMethod(typeof(Hegemony), nameof(TickInsteadOfFrame));
            millisecondsReplacement = AccessTools.DeclaredMethod(typeof(Hegemony), nameof(NoElapsedTimeInMultiplayer));
            var routesType = AccessTools.TypeByName("FactionTerritories2.PartyRoutes");
            var searchCoreMethods = routesType.GetNestedTypes(AccessTools.all)
                .SelectMany(AccessTools.GetDeclaredMethods)
                .Where(m => m.Name.Contains("<SearchCore>") || (m.Name == "MoveNext" && m.DeclaringType.Name.Contains("<SearchCore>")));
            foreach (var method in searchCoreMethods)
                MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(Hegemony), nameof(ReplaceWallClock)));
            if (replacedFrameReads == 0 || replacedMillisecondReads == 0)
                Log.Error($"[MP Compat] Hegemony: PartyRoutes.SearchCore wall-clock reads not found (frame {replacedFrameReads}, ms {replacedMillisecondReads}). World routes will desync.");

            // F5: a UI read must not rebuild the FactionPowers cache (keys and timing would differ per PC).
            var powersType = AccessTools.TypeByName("FactionTerritories2.FactionPowers");
            powersWorld = AccessTools.DeclaredField(powersType, "world");
            powersUntil = AccessTools.DeclaredField(powersType, "until");
            powersValues = AccessTools.DeclaredField(powersType, "values");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(powersType, "For"),
                prefix: new HarmonyMethod(typeof(Hegemony), nameof(PreFactionPowers)),
                finalizer: new HarmonyMethod(typeof(Hegemony), nameof(RestoreFactionPowers)));

            // F6 + diagnostics: a feature switched off after an exception is per PC. Diagnostics change sim-side calls.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.CompatibilityGuard:Report"),
                postfix: new HarmonyMethod(typeof(Hegemony), nameof(WarnFeatureDisabled)));
            MpCompat.harmony.Patch(AccessTools.DeclaredPropertyGetter("FactionTerritories2.Diagnostics:Enabled"),
                prefix: new HarmonyMethod(typeof(Hegemony), nameof(NoDiagnostics)));
            var perfType = AccessTools.TypeByName("FactionTerritories2.PerformanceMetrics");
            if (perfType != null)
            {
                var perfEnabled = AccessTools.DeclaredPropertyGetter(perfType, "Enabled");
                if (perfEnabled != null)
                    MpCompat.harmony.Patch(perfEnabled, prefix: new HarmonyMethod(typeof(Hegemony), nameof(NoDiagnostics)));
                var perfFlush = AccessTools.DeclaredMethod(perfType, "Flush", new[] { typeof(int) });
                if (perfFlush != null)
                    MpCompat.harmony.Patch(perfFlush, prefix: new HarmonyMethod(typeof(Hegemony), nameof(SkipInMultiplayer)));
                var perfJob2 = AccessTools.DeclaredMethod(perfType, "Job", new[] { typeof(IEnumerator<bool>), typeof(string) });
                if (perfJob2 != null)
                    MpCompat.harmony.Patch(perfJob2, prefix: new HarmonyMethod(typeof(Hegemony), nameof(UnwrapMeasuredJob)));
                var perfJob1 = AccessTools.DeclaredMethod(perfType, "Job", new[] { typeof(IEnumerator<bool>) });
                if (perfJob1 != null)
                    MpCompat.harmony.Patch(perfJob1, prefix: new HarmonyMethod(typeof(Hegemony), nameof(UnwrapMeasuredJob)));
            }

            // C1: AI decisions never target a player faction. In MP world ticks Faction.OfPlayer is the Spectator, so
            // without these the AI courts, taxes, invades and raids "the player" through the Spectator.
            // Targets: REPORT-2026-10-29-new-mods_audits/heg_stage1_targets.md Part 1 (row ids in brackets).
            var self = typeof(Hegemony);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.ApiLifecycle:Block"), // [4b] Hegemony's own veto choke point
                prefix: new HarmonyMethod(self, nameof(VetoPlayerTargets)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.FactionFealty:TryAI"), // [1a, 2] diplomacy counterpart
                prefix: new HarmonyMethod(self, nameof(PreFealtyTryAI)));
            // Stage 2 (co-op fork, F5c): these run per realm. Blocked only while realms are not active.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.EnvoyMissions:SendAvailable"), // [3] envoys
                prefix: new HarmonyMethod(self, nameof(FalseUnlessRealms)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.MechanoidCrisis:Offer"), // [9f] letter that starts the endgame crisis
                prefix: new HarmonyMethod(self, nameof(SkipUnlessRealms)));
            // Stage 2 (co-op fork, F3/F5b): the threatened owner is the vassal's realm or the settlement's own faction.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.Operations:Threatened"), // [4e] allied reinforcement of a colony
                prefix: new HarmonyMethod(self, nameof(FalseUnlessRealms)));
            // Stage 2 (co-op fork, S7): Hold runs per realm. The letter goes to the choosing realm, its buttons are synced calls.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.Conquest:Hold"), // [9g] vassalise/raze/plunder letter after a player win
                prefix: new HarmonyMethod(self, nameof(FalseUnlessRealms)));
            // [5] The Workshop PlayerDomain.Sync copies the Spectator's name, colour and relations. The co-op fork (it has
            // FactionTerritories2.Realm) syncs each domain from its own realm, so it must run there.
            if (AccessTools.TypeByName("FactionTerritories2.Realm") == null)
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.PlayerDomain:Sync"), prefix: new HarmonyMethod(self, nameof(SkipInMultiplayer)));
            // Stage 2 (co-op fork, F5a): Recall gives the mayor back to MayorRecord.owner, a realm, not the Spectator.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.Stewardship:TickCare"), // [6] mayor recall gives the pawn to the Spectator
                prefix: new HarmonyMethod(self, nameof(SkipUnlessRealms)));
            // Stage 2 (co-op fork, F5b): only on a map of a realm. MP ticks that map with its realm pushed, so the raid is the realm's.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.TerritoryIncursions:TryIncursion"), // [9c] raids on player maps from AI territory
                prefix: new HarmonyMethod(self, nameof(PreTryIncursion)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.Operations:InvasionTargets"), // [4a]
                postfix: new HarmonyMethod(self, nameof(PostInvasionTargets)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.Operations:ArmyHostileWorldTarget"), // [4c]
                prefix: new HarmonyMethod(self, nameof(PreArmyHostileWorldTarget)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.Operations:AiInterceptTarget"), // [4d]
                prefix: new HarmonyMethod(self, nameof(PreAiInterceptTarget)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.TerritorialTaxes:ControllerFor"), // [7]
                postfix: new HarmonyMethod(self, nameof(PostTaxControllerFor)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.SettlementRetaliation:Attacked"), // [9a]
                prefix: new HarmonyMethod(self, nameof(PreRetaliationAttacked)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("FactionTerritories2.TerritoryEncounters:Owner"), // [9e]
                prefix: new HarmonyMethod(self, nameof(PreEncounterOwner)));

            var clearAll = AccessTools.DeclaredMethod(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                MpCompat.harmony.Patch(clearAll, postfix: new HarmonyMethod(self, nameof(ClearCachedWorldComps)));

            getListVersion = MakeListVersionGetter();
            if (getListVersion != null)
                InstallCurrentCaches();

            // Wave 3A: skip 4 save-time prunes, ignore DebugSettings.fastCaravans, deterministic PawnArrivalReceipt.token
            InstallWave3aDeterminism(self);

            // Main-thread deterministic cache for TileMutatorWorker_AnimalHabitat.GetAnimalKind(PlanetTile):
            // Hegemony's LandmarkHoldings.RefreshContributionCore calls SiteEffects.Aspects -> TileMutatorDef.Label ->
            // GetAnimalKind -> BiomeDef.get_AllWildAnimals (~297 ms / 20s + 24.5 ms WorldTick spikes).
            var getAnimalKind = AccessTools.DeclaredMethod(typeof(TileMutatorWorker_AnimalHabitat), nameof(TileMutatorWorker_AnimalHabitat.GetAnimalKind), new[] { typeof(PlanetTile) });
            if (getAnimalKind != null)
            {
                MpCompat.harmony.Patch(
                    getAnimalKind,
                    prefix: new HarmonyMethod(self, nameof(PreAnimalHabitatGetAnimalKind)),
                    postfix: new HarmonyMethod(self, nameof(PostAnimalHabitatGetAnimalKind)));
            }
        }

        private struct AnimalHabitatCacheEntry
        {
            public BiomeDef Biome;
            public bool Coastal;
            public PawnKindDef Kind;
        }

        private static World animalHabitatWorld;
        private static readonly Dictionary<PlanetTile, AnimalHabitatCacheEntry> animalHabitatCache = new Dictionary<PlanetTile, AnimalHabitatCacheEntry>();

        private static bool PreAnimalHabitatGetAnimalKind(PlanetTile tile, ref PawnKindDef __result, out bool __state)
        {
            __state = false;
            if (!UnityData.IsInMainThread)
                return true;
            var world = Find.World;
            var grid = world?.grid;
            if (world == null || grid == null || !tile.Valid)
                return true;
            if (!ReferenceEquals(animalHabitatWorld, world))
            {
                animalHabitatCache.Clear();
                animalHabitatWorld = world;
            }
            var t = grid[tile];
            if (t == null)
                return true;
            var biome = t.PrimaryBiome;
            bool coastal = t.IsCoastal;
            if (animalHabitatCache.TryGetValue(tile, out var entry)
                && ReferenceEquals(entry.Biome, biome)
                && entry.Coastal == coastal)
            {
                __result = entry.Kind;
                return false;
            }
            __state = true;
            return true;
        }

        private static void PostAnimalHabitatGetAnimalKind(PlanetTile tile, PawnKindDef __result, bool __state)
        {
            if (!__state || __result == null || !UnityData.IsInMainThread)
                return;
            var world = Find.World;
            var grid = world?.grid;
            if (!ReferenceEquals(animalHabitatWorld, world) || grid == null || !tile.Valid)
                return;
            var t = grid[tile];
            if (t == null)
                return;
            animalHabitatCache[tile] = new AnimalHabitatCacheEntry
            {
                Biome = t.PrimaryBiome,
                Coastal = t.IsCoastal,
                Kind = __result
            };
        }

        private static FieldInfo fReceiptToken, fSettlementStateId;
        private static readonly FieldInfo FFastCaravans = AccessTools.Field(typeof(DebugSettings), nameof(DebugSettings.fastCaravans));
        private static readonly MethodInfo MFastCaravansIfNotMp = AccessTools.Method(typeof(Hegemony), nameof(FastCaravansIfNotMp));

        private static void InstallWave3aDeterminism(Type self)
        {
            try
            {
                int n = 0;
                foreach (var target in new[]
                {
                    "FactionTerritories2.Operations:ExposeData",
                    "FactionTerritories2.Appearance:ExposeData",
                    "FactionTerritories2.PopulationMapComponent:ExposeData",
                    "FactionTerritories2.TroopGearTags:ExposeData",
                })
                {
                    if (FieldV2SavePruneUtil.PatchSkipSavingPrune(AccessTools.DeclaredMethod(target, Type.EmptyTypes), "Hegemony " + target))
                        n++;
                }

                var tickCostPost = AccessTools.DeclaredMethod("FactionTerritories2.PlayerCaravanTerritoryTickCost:Postfix");
                if (tickCostPost != null && FFastCaravans != null)
                {
                    MpCompat.harmony.Patch(tickCostPost, transpiler: new HarmonyMethod(self, nameof(TranspileIgnoreFastCaravans)));
                    n++;
                }

                var receiptT = AccessTools.TypeByName("FactionTerritories2.PawnArrivalReceipt");
                var stateT = AccessTools.TypeByName("FactionTerritories2.SettlementState");
                fReceiptToken = receiptT == null ? null : AccessTools.Field(receiptT, "token");
                fSettlementStateId = stateT == null ? null : AccessTools.Field(stateT, "id");
                var mCreate = receiptT == null ? null : AccessTools.DeclaredMethod(receiptT, "Create");
                if (mCreate != null && fReceiptToken != null)
                {
                    MpCompat.harmony.Patch(mCreate, postfix: new HarmonyMethod(self, nameof(PostReceiptCreate)));
                    n++;
                }

                Log.Message($"[MP Compat] Hegemony Wave3A: installed {n}/6 determinism guards (4 save-prunes, fastCaravans, PawnArrivalReceipt token).");
            }
            catch (Exception ex)
            {
                Log.Error("[MP Compat] Hegemony Wave3A init failed: " + ex);
            }
        }

        private static bool FastCaravansIfNotMp() => !MP.IsInMultiplayer && DebugSettings.fastCaravans;

        private static IEnumerable<CodeInstruction> TranspileIgnoreFastCaravans(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldsfld && ReferenceEquals(ci.operand, FFastCaravans))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MFastCaravansIfNotMp;
                }
                yield return ci;
            }
        }

        private static void PostReceiptCreate(object __result, object __0, object __1, int __2, IEnumerable<Pawn> __3)
        {
            if (!MP.IsInMultiplayer || __result == null || fReceiptToken == null)
                return;
            int ticks = Find.TickManager?.TicksGame ?? 0;
            int stateId = (__0 != null && fSettlementStateId != null) ? (int)fSettlementStateId.GetValue(__0) : 0;
            int cat = __1 != null ? Convert.ToInt32(__1) : 0;
            int hash = 17;
            if (__3 != null)
            {
                foreach (var p in __3)
                {
                    if (p != null)
                        hash = Gen.HashCombineInt(hash, p.thingIDNumber);
                }
            }
            fReceiptToken.SetValue(__result, $"mp_{ticks}_{stateId}_{cat}_{__2}_{hash:x8}");
        }

        private static void ClearCachedWorldComps()
        {
            cachedUpdateWorld = new WeakReference(null);
            cachedUpdateList = null;
            cachedUpdateCompCount = -1;
            cachedUpdateListVersion = -1;
            cachedUpdateComps = null;
            animalHabitatWorld = null;
            animalHabitatCache.Clear();
            for (int i = 0; i < currentSlotCount; i++)
            {
                var entry = currentSlots[i];
                if (entry != null)
                    Volatile.Write(ref entry.Cached, null);
            }
        }

        #region Lock-free WorldServices.Get<T> Current cache (FIELD1v; non-generic RLO-safe slots in FIELD1w_r2)

        private sealed class CachedWorldComp(World world, List<WorldComponent> components, int version, WorldComponent value)
        {
            internal readonly World World = world;
            internal readonly List<WorldComponent> Components = components;
            internal readonly int Version = version;
            internal readonly WorldComponent Value = value;
        }

        private sealed class CurrentCacheEntry(Type targetType, bool requireGame)
        {
            internal readonly Type TargetType = targetType;
            internal readonly bool RequireGame = requireGame;
            internal CachedWorldComp Cached;
        }

        // Non-generic prefix methods are mandatory: Harmony 3 PatchInfoSerialization (used by RimWorldLoadingOptimizer's
        // HarmonyLazy on Boot #2+) strips closed generic type arguments when deserializing PatchInfo, turning PreCurrent<T>
        // into open PreCurrent(ref T __result) and crashing all 25 WorldComponent getters with ArgumentException.
        private static readonly string[] SlotPrefixNames =
        {
            nameof(PreSlot00), nameof(PreSlot01), nameof(PreSlot02), nameof(PreSlot03),
            nameof(PreSlot04), nameof(PreSlot05), nameof(PreSlot06), nameof(PreSlot07),
            nameof(PreSlot08), nameof(PreSlot09), nameof(PreSlot10), nameof(PreSlot11),
            nameof(PreSlot12), nameof(PreSlot13), nameof(PreSlot14), nameof(PreSlot15),
            nameof(PreSlot16), nameof(PreSlot17), nameof(PreSlot18), nameof(PreSlot19),
            nameof(PreSlot20), nameof(PreSlot21), nameof(PreSlot22), nameof(PreSlot23),
            nameof(PreSlot24), nameof(PreSlot25), nameof(PreSlot26), nameof(PreSlot27),
            nameof(PreSlot28), nameof(PreSlot29), nameof(PreSlot30), nameof(PreSlot31),
        };

        private static bool PreSlot00(ref object __result) => PreCurrentSlot(0, ref __result);
        private static bool PreSlot01(ref object __result) => PreCurrentSlot(1, ref __result);
        private static bool PreSlot02(ref object __result) => PreCurrentSlot(2, ref __result);
        private static bool PreSlot03(ref object __result) => PreCurrentSlot(3, ref __result);
        private static bool PreSlot04(ref object __result) => PreCurrentSlot(4, ref __result);
        private static bool PreSlot05(ref object __result) => PreCurrentSlot(5, ref __result);
        private static bool PreSlot06(ref object __result) => PreCurrentSlot(6, ref __result);
        private static bool PreSlot07(ref object __result) => PreCurrentSlot(7, ref __result);
        private static bool PreSlot08(ref object __result) => PreCurrentSlot(8, ref __result);
        private static bool PreSlot09(ref object __result) => PreCurrentSlot(9, ref __result);
        private static bool PreSlot10(ref object __result) => PreCurrentSlot(10, ref __result);
        private static bool PreSlot11(ref object __result) => PreCurrentSlot(11, ref __result);
        private static bool PreSlot12(ref object __result) => PreCurrentSlot(12, ref __result);
        private static bool PreSlot13(ref object __result) => PreCurrentSlot(13, ref __result);
        private static bool PreSlot14(ref object __result) => PreCurrentSlot(14, ref __result);
        private static bool PreSlot15(ref object __result) => PreCurrentSlot(15, ref __result);
        private static bool PreSlot16(ref object __result) => PreCurrentSlot(16, ref __result);
        private static bool PreSlot17(ref object __result) => PreCurrentSlot(17, ref __result);
        private static bool PreSlot18(ref object __result) => PreCurrentSlot(18, ref __result);
        private static bool PreSlot19(ref object __result) => PreCurrentSlot(19, ref __result);
        private static bool PreSlot20(ref object __result) => PreCurrentSlot(20, ref __result);
        private static bool PreSlot21(ref object __result) => PreCurrentSlot(21, ref __result);
        private static bool PreSlot22(ref object __result) => PreCurrentSlot(22, ref __result);
        private static bool PreSlot23(ref object __result) => PreCurrentSlot(23, ref __result);
        private static bool PreSlot24(ref object __result) => PreCurrentSlot(24, ref __result);
        private static bool PreSlot25(ref object __result) => PreCurrentSlot(25, ref __result);
        private static bool PreSlot26(ref object __result) => PreCurrentSlot(26, ref __result);
        private static bool PreSlot27(ref object __result) => PreCurrentSlot(27, ref __result);
        private static bool PreSlot28(ref object __result) => PreCurrentSlot(28, ref __result);
        private static bool PreSlot29(ref object __result) => PreCurrentSlot(29, ref __result);
        private static bool PreSlot30(ref object __result) => PreCurrentSlot(30, ref __result);
        private static bool PreSlot31(ref object __result) => PreCurrentSlot(31, ref __result);

        private static Func<List<WorldComponent>, int> MakeListVersionGetter()
        {
            var field = typeof(List<WorldComponent>).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null || field.FieldType != typeof(int))
                return null;
            try
            {
                var dm = new DynamicMethod(
                    "FastGet_WorldCompList_version",
                    typeof(int),
                    new[] { typeof(List<WorldComponent>) },
                    typeof(Hegemony),
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ret);
                return (Func<List<WorldComponent>, int>)dm.CreateDelegate(typeof(Func<List<WorldComponent>, int>));
            }
            catch
            {
                return null;
            }
        }

        private static void InstallCurrentCaches()
        {
            Array.Clear(currentSlots, 0, currentSlots.Length);
            currentSlotCount = 0;
            int patched = 0;
            int total = PureCurrentComponents.Length + GameGatedCurrentComponents.Length;

            foreach (var typeName in PureCurrentComponents)
            {
                if (TryInstallCurrentCache(typeName, requireGame: false))
                    patched++;
            }
            foreach (var typeName in GameGatedCurrentComponents)
            {
                if (TryInstallCurrentCache(typeName, requireGame: true))
                    patched++;
            }

            Log.Message($"[MP Compat] Hegemony: lock-free Current cache active on {patched}/{total} WorldComponents (non-generic RLO-safe slots, FIELD1w_r2).");
        }

        private static bool TryInstallCurrentCache(string typeName, bool requireGame)
        {
            if (currentSlotCount >= SlotPrefixNames.Length)
            {
                Log.Warning($"[MP Compat] Hegemony: lock-free Current cache skipped for {typeName} (exceeded {SlotPrefixNames.Length} static slots).");
                return false;
            }

            var type = AccessTools.TypeByName(typeName);
            if (type == null || type.IsAbstract || type.ContainsGenericParameters || !typeof(WorldComponent).IsAssignableFrom(type))
            {
                Log.Warning($"[MP Compat] Hegemony: lock-free Current cache skipped for {typeName} (type not found or not concrete WorldComponent).");
                return false;
            }

            var getter = AccessTools.DeclaredPropertyGetter(type, "Current");
            if (getter == null || !getter.IsStatic || getter.GetParameters().Length != 0 || getter.ReturnType != type)
            {
                Log.Warning($"[MP Compat] Hegemony: lock-free Current cache skipped for {typeName} (unexpected Current getter signature).");
                return false;
            }

            if (!IsPureWorldServicesCurrentGetter(getter, type, requireGame))
            {
                Log.Warning($"[MP Compat] Hegemony: lock-free Current cache skipped for {typeName} (IL did not match pure WorldServices.Get<T> shape).");
                return false;
            }

            try
            {
                int slotIndex = currentSlotCount;
                var prefixMethod = AccessTools.DeclaredMethod(typeof(Hegemony), SlotPrefixNames[slotIndex]);
                if (prefixMethod == null)
                    return false;

                currentSlots[slotIndex] = new CurrentCacheEntry(type, requireGame);
                currentSlotCount = slotIndex + 1;
                MpCompat.harmony.Patch(getter, prefix: new HarmonyMethod(prefixMethod) { priority = Priority.First });
                return true;
            }
            catch (Exception e)
            {
                Log.Warning($"[MP Compat] Hegemony: lock-free Current cache skipped for {typeName}: {e.Message}");
                return false;
            }
        }

        private static bool IsPureWorldServicesCurrentGetter(MethodInfo getter, Type targetType, bool requireGame)
        {
            try
            {
                var body = getter.GetMethodBody();
                if (body == null || body.ExceptionHandlingClauses.Count > 0)
                    return false;

                var instrs = PatchProcessor.GetCurrentInstructions(getter);
                if (instrs == null || instrs.Count == 0 || instrs.Count > 24)
                    return false;

                int worldServicesGetCount = 0;
                int findWorldCount = 0;
                int currentGameCount = 0;
                bool sawBrFalseAfterGame = false;
                bool lastCallWasFindWorld = false;

                for (int i = 0; i < instrs.Count; i++)
                {
                    var op = instrs[i].opcode;
                    if (op == OpCodes.Call)
                    {
                        if (instrs[i].operand is not MethodInfo mi)
                            return false;

                        // Nothing may be called after WorldServices.Get<T>(Find.World).
                        if (worldServicesGetCount > 0)
                            return false;

                        if (mi.IsGenericMethod
                            && mi.Name == "Get"
                            && mi.DeclaringType?.FullName == "JaegerUtilityFramework.WorldServices")
                        {
                            var args = mi.GetGenericArguments();
                            if (args.Length == 1 && args[0] == targetType && lastCallWasFindWorld)
                            {
                                worldServicesGetCount++;
                                lastCallWasFindWorld = false;
                                continue;
                            }
                            return false;
                        }

                        if (mi.DeclaringType == typeof(Find) && mi.Name == "get_World")
                        {
                            if (requireGame && (currentGameCount != 1 || !sawBrFalseAfterGame))
                                return false;
                            findWorldCount++;
                            if (findWorldCount > 2)
                                return false;
                            lastCallWasFindWorld = true;
                            continue;
                        }

                        if (requireGame && mi.DeclaringType == typeof(Current) && mi.Name == "get_Game")
                        {
                            if (findWorldCount > 0 || currentGameCount > 0)
                                return false;
                            currentGameCount++;
                            lastCallWasFindWorld = false;
                            continue;
                        }

                        return false;
                    }

                    if (op == OpCodes.Brfalse || op == OpCodes.Brfalse_S)
                    {
                        if (requireGame && currentGameCount == 1 && findWorldCount == 0)
                            sawBrFalseAfterGame = true;
                        continue;
                    }

                    if (op == OpCodes.Ldnull || op == OpCodes.Dup || op == OpCodes.Pop
                        || op == OpCodes.Ret || op == OpCodes.Nop
                        || op == OpCodes.Br || op == OpCodes.Br_S
                        || op == OpCodes.Brtrue || op == OpCodes.Brtrue_S
                        || op == OpCodes.Ceq
                        || op == OpCodes.Ldloc || op == OpCodes.Ldloc_S
                        || op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1
                        || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3
                        || op == OpCodes.Stloc || op == OpCodes.Stloc_S
                        || op == OpCodes.Stloc_0 || op == OpCodes.Stloc_1
                        || op == OpCodes.Stloc_2 || op == OpCodes.Stloc_3)
                        continue;

                    return false;
                }

                return worldServicesGetCount == 1
                    && findWorldCount >= 1
                    && (!requireGame || (currentGameCount == 1 && sawBrFalseAfterGame));
            }
            catch
            {
                return false;
            }
        }

        private static bool PreCurrentSlot(int slotIndex, ref object __result)
        {
            var entry = currentSlots[slotIndex];
            if (entry == null)
                return true;

            if (entry.RequireGame && Current.Game == null)
            {
                __result = null;
                return false;
            }

            var world = Find.World;
            if (world == null)
            {
                __result = null;
                return false;
            }

            if (!UnityData.IsInMainThread)
                return true;

            var comps = world.components;
            if (comps == null)
                return true;

            var slot = Volatile.Read(ref entry.Cached);
            int ver = getListVersion(comps);
            if (slot != null && ReferenceEquals(slot.World, world) && ReferenceEquals(slot.Components, comps) && slot.Version == ver)
            {
                __result = slot.Value;
                return false;
            }

            WorldComponent found = null;
            Type targetType = entry.TargetType;
            for (int i = 0; i < comps.Count; i++)
            {
                var comp = comps[i];
                if (comp != null && targetType.IsInstanceOfType(comp))
                {
                    found = comp;
                    break;
                }
            }

            if (found == null || getListVersion(comps) != ver)
                return true;

            Volatile.Write(ref entry.Cached, new CachedWorldComp(world, comps, ver, found));
            __result = found;
            return false;
        }

        #endregion

        #region F1 work queues

        private static bool SkipFrameUpdate() => !MP.IsInMultiplayer || runningFromTick;

        private static bool SkipInMultiplayer() => !MP.IsInMultiplayer;

        private static void RunUpdatesFromTick()
        {
            var world = Find.World;
            if (!MP.IsInMultiplayer || world == null)
                return;

            var comps = world.components;
            if (comps == null)
                return;

            int listVer = getListVersion != null ? getListVersion(comps) : -1;
            if (!ReferenceEquals(cachedUpdateWorld.Target, world) || !ReferenceEquals(cachedUpdateList, comps) || cachedUpdateCompCount != comps.Count || cachedUpdateListVersion != listVer || cachedUpdateComps == null)
            {
                var resolved = new WorldComponent[updateTypes.Length];
                for (int t = 0; t < updateTypes.Length; t++)
                {
                    var targetType = updateTypes[t];
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (c != null && c.GetType() == targetType)
                        {
                            resolved[t] = c;
                            break;
                        }
                    }
                }
                cachedUpdateWorld = new WeakReference(world);
                cachedUpdateList = comps;
                cachedUpdateCompCount = comps.Count;
                cachedUpdateListVersion = listVer;
                cachedUpdateComps = resolved;
            }

            runningFromTick = true;
            try
            {
                for (int i = 0; i < cachedUpdateComps.Length; i++)
                    cachedUpdateComps[i]?.WorldComponentUpdate();
            }
            finally
            {
                runningFromTick = false;
            }
        }

        // WorldWorkBudget.Process(WorkQueue queue, int steps, double milliseconds) -> deterministic per-tick step cap without Stopwatch.GetTimestamp.
        // Without a cap, single-player's 500-step frame cap (guarded by a 0.5-2.0 ms Stopwatch in SP) runs all 500 steps on every world tick in MP.
        private static bool FixedStepBudget(object[] __args, ref int __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var queueObj = __args[0];
            int reqSteps = (int)__args[1];
            double reqMs = __args.Length > 2 && __args[2] is double d ? d : 1.0;
            int stepCap = reqMs <= 0.6 ? 24 : (reqMs <= 1.2 ? 32 : 48);
            int maxSteps = Math.Max(1, Math.Min(reqSteps, stepCap));
            if (!fastWorkQueueReady || queueObj == null || wqGetDiagnosticSample() != null)
            {
                __result = (int)workQueueProcess(queueObj, maxSteps, 1e9);
                return false;
            }

            var priority = wqGetPriorityJobs(queueObj);
            var normal = wqGetJobs(queueObj);
            if (wqGetProcessing(queueObj))
                throw new InvalidOperationException("Recursive processing is not supported.");

            wqSetProcessing(queueObj, true);
            int num = 0;
            try
            {
                while ((priority.Count > 0 || normal.Count > 0) && num < maxSteps)
                {
                    var activeQueue = priority.Count > 0 ? priority : normal;
                    var enumerator = activeQueue.Dequeue();
                    bool keepRunning;
                    try
                    {
                        keepRunning = enumerator.MoveNext();
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            enumerator.Dispose();
                        }
                        catch (Exception ex2)
                        {
                            throw new AggregateException("Work iteration and its cleanup both failed.", ex, ex2);
                        }
                        throw;
                    }
                    num++;
                    if (keepRunning)
                        activeQueue.Enqueue(enumerator);
                    else
                        enumerator.Dispose();
                }
            }
            finally
            {
                wqSetProcessing(queueObj, false);
            }

            __result = num;
            return false;
        }

        #endregion

        #region F2 territory refresh

        // nextCheck == 0 means "refresh now" (initial value, and TerritorySolver.RefreshFealty sets it). Otherwise the
        // original refreshes every 5 real seconds. Here: -inf = due this call, +inf = not due, refresh every 2500 ticks.
        private static void PreTerritoryUpdate(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer)
                return;

            if (!ReferenceEquals(lastSolver.Target, __instance))
            {
                lastSolver = new WeakReference(__instance);
                nextTerritoryTick = 0;
            }

            ref var nextCheck = ref solverNextCheck(__instance);
            __state = nextCheck == 0f || Find.TickManager.TicksGame >= nextTerritoryTick;
            nextCheck = __state ? float.NegativeInfinity : float.PositiveInfinity;
        }

        private static void PostTerritoryUpdate(object __instance, bool __state)
        {
            if (!__state)
                return;

            ref var nextCheck = ref solverNextCheck(__instance);
            if (float.IsNegativeInfinity(nextCheck))
            {
                // A refresh was still running, so none started. Stay due.
                nextCheck = 0f;
            }
            else
            {
                nextCheck = float.PositiveInfinity;
                nextTerritoryTick = Find.TickManager.TicksGame + TerritoryRefreshTicks;
            }
        }

        #endregion

        #region F3 route search

        private static IEnumerable<CodeInstruction> ReplaceWallClock(IEnumerable<CodeInstruction> instr)
        {
            foreach (var ci in instr)
            {
                if (ci.operand is MethodInfo { Name: "get_frameCount" } frame && frame.DeclaringType?.FullName == "UnityEngine.Time")
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = frameCountReplacement;
                    replacedFrameReads++;
                }
                else if (ci.operand is MethodInfo { Name: "get_TotalMilliseconds" } ms && ms.DeclaringType == typeof(TimeSpan))
                {
                    // call instance float64 TimeSpan::get_TotalMilliseconds() takes a TimeSpan address, same as a ref parameter.
                    ci.opcode = OpCodes.Call;
                    ci.operand = millisecondsReplacement;
                    replacedMillisecondReads++;
                }

                yield return ci;
            }
        }

        private static int TickInsteadOfFrame() => MP.IsInMultiplayer ? Find.TickManager.TicksGame : UnityEngine.Time.frameCount;

        private static double NoElapsedTimeInMultiplayer(ref TimeSpan span) => MP.IsInMultiplayer ? 0.0 : span.TotalMilliseconds;

        #endregion

        #region F5 FactionPowers, F6 guard, diagnostics

        private sealed class PowersBackup(object world, object until, List<DictionaryEntry> entries)
        {
            public readonly object world = world;
            public readonly object until = until;
            public readonly List<DictionaryEntry> entries = entries;
        }

        // A sim read rebuilds in the same tick on every PC. A UI read of a stale cache may rebuild it, with the local
        // player's faction as key, so put the sim cache back after the call.
        private static void PreFactionPowers(out PowersBackup __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;

            var world = powersWorld.GetValue(null);
            var until = powersUntil.GetValue(null);
            if (ReferenceEquals(world, Find.World) && Find.TickManager.TicksGame < (int)until)
                return;

            var values = (IDictionary)powersValues.GetValue(null);
            var entries = new List<DictionaryEntry>(values.Count);
            foreach (DictionaryEntry entry in values)
                entries.Add(entry);
            __state = new PowersBackup(world, until, entries);
        }

        private static Exception RestoreFactionPowers(Exception __exception, PowersBackup __state)
        {
            if (__state == null)
                return __exception;

            powersWorld.SetValue(null, __state.world);
            powersUntil.SetValue(null, __state.until);
            var values = (IDictionary)powersValues.GetValue(null);
            values.Clear();
            foreach (var entry in __state.entries)
                values.Add(entry.Key, entry.Value);
            return __exception;
        }

        private static void WarnFeatureDisabled(string text)
        {
            if (MP.IsInMultiplayer)
                Log.Error($"[MP Compat] Hegemony switched a feature off on this PC only. Expect a desync. Reload the game on every PC. ({text})");
        }

        private static bool NoDiagnostics(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = false;
            return false;
        }

        private static bool UnwrapMeasuredJob(IEnumerator<bool> __0, ref IEnumerator<bool> __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = __0;
            return false;
        }

        #endregion

        #region C1 AI paths never target a player

        private static bool IsPlayerPlace(MapParent place)
            => place != null && (place.Faction is { IsPlayer: true } || (place.HasMap && place.Map.IsPlayerHome));

        private static bool IsPlayerTarget(WorldObject target)
            => target is Caravan { Faction.IsPlayer: true } || (target is MapParent place && IsPlayerPlace(place));

        private static bool FalseInMultiplayer(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = false;
            return false;
        }

        private static bool FalseUnlessRealms(ref bool __result) => HegemonyRealms.RealmsActive || FalseInMultiplayer(ref __result);

        private static bool SkipUnlessRealms() => !MP.IsInMultiplayer || HegemonyRealms.RealmsActive;

        // With realms active, a player faction is a valid party only when it owns a realm. MP's Spectator never is.
        private static bool BlockedPlayerFaction(object faction, bool realmsLifted)
            => faction is Faction { IsPlayer: true } player && !(realmsLifted && HegemonyRealms.IsRealmFaction(player));

        // ApiLifecycle.Block(HegemonyVetoKind kind, Faction actor, Faction other, MapParent target, PlanetTile? tile, terms)
        // Kinds 0 AIWar, 1 AIPeaceOrTreaty, 2 InvasionTarget, 3 SettlementSite (left alone).
        // Stage 2: kinds 0 and 1 against a realm run when realms are active (F5c). Kind 2 (AI invasion of a realm colony or
        // vassal) also runs for realms since the fork's invasion-lift: the deploy long event is bound to the defender realm,
        // the lord job and colonist tests are context-free, and the target place is judged by its owner faction, not by
        // the context-dependent Map.IsPlayerHome. The Spectator stays blocked on every kind.
        // Two realms (or their vassal domains) on both sides. Sea 29 Oct allowed war between the realms ("Yes, allow war").
        // Players decide that war and peace themselves (fork slice S2), so the AI kinds 0 AIWar and 1 AIPeaceOrTreaty stay
        // blocked for a realm pair. Kind 2 InvasionTarget passes: the fork's own hostility checks gate an invasion.
        private static bool RealmAgainstRealm(Faction actor, Faction other, MapParent place)
        {
            var actorRealm = HegemonyRealms.RealmOf(actor);
            var otherRealm = HegemonyRealms.RealmOf(other) ?? HegemonyRealms.RealmOf(place?.Faction);
            return actorRealm != null && otherRealm != null && actorRealm != otherRealm;
        }

        private static bool VetoPlayerTargets(object[] __args, ref string __result)
        {
            var kind = Convert.ToInt32(__args[0]);
            if (!MP.IsInMultiplayer || kind > 2)
                return true;

            var lifted = HegemonyRealms.RealmsActive;
            var place = __args[3] as MapParent;
            if (BlockedPlayerFaction(__args[1], lifted) || BlockedPlayerFaction(__args[2], lifted) || (lifted ? BlockedPlayerPlace(place) : IsPlayerPlace(place))
                || (lifted && kind < 2 && RealmAgainstRealm(__args[1] as Faction, __args[2] as Faction, place)))
            {
                __result = "Multiplayer: Hegemony runs as an AI-only world";
                return false;
            }

            return true;
        }

        // true = "handled": the diplomacy tick returns before its war, peace, letter and envoy code for this pair.
        // Stage 2: a realm candidate runs the real code when realms are active (F5c).
        private static bool PreFealtyTryAI(Faction candidate, ref bool __result)
        {
            if (!MP.IsInMultiplayer || candidate is not { IsPlayer: true } || HegemonyRealms.IsRealmFaction(candidate))
                return true;

            __result = true;
            return false;
        }

        // Stage 2 (co-op fork, invasion-lift): a place or target of a player faction that owns no realm (MP's Spectator).
        // Judged by the owner faction only, so every context (world tick, command, UI) gives the same answer.
        private static bool BlockedPlayerPlace(MapParent place)
            => place != null && (BlockedPlayerFaction(place.Faction, true) || (place.HasMap && BlockedPlayerFaction(place.Map.ParentFaction, true)));

        private static bool BlockedPlayerTarget(WorldObject target)
            => target is Caravan caravan ? BlockedPlayerFaction(caravan.Faction, true) : target is MapParent place && BlockedPlayerPlace(place);

        // Stage 2 (co-op fork, invasion-lift): with realms active, realm colonies stay in the list; only non-realm player places go.
        private static void PostInvasionTargets(List<MapParent> __result)
        {
            if (!MP.IsInMultiplayer)
                return;

            if (HegemonyRealms.RealmsActive)
                __result?.RemoveAll(place => place == null || BlockedPlayerPlace(place));
            else
                __result?.RemoveAll(place => place == null || IsPlayerPlace(place));
        }

        // Stage 2 (co-op fork, invasion-lift): with realms active an AI army may target a realm's place or caravan, never the Spectator's.
        private static bool IsBlockedTarget(WorldObject target)
            => HegemonyRealms.RealmsActive ? BlockedPlayerTarget(target) : IsPlayerTarget(target);

        private static bool PreArmyHostileWorldTarget(WorldObject target, ref double distance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !IsBlockedTarget(target))
                return true;

            distance = 0.0;
            __result = false;
            return false;
        }

        private static bool PreAiInterceptTarget(WorldObject target, ref double distance, ref double power, ref double loot, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !IsBlockedTarget(target))
                return true;

            distance = power = loot = 0.0;
            __result = false;
            return false;
        }

        // Stage 2 (co-op fork, F5b): a map of a realm only. Other maps tick as the Spectator.
        private static bool PreTryIncursion(MapComponent __instance)
            => !MP.IsInMultiplayer || (HegemonyRealms.RealmsActive && HegemonyRealms.IsRealmFaction(__instance?.map?.ParentFaction));

        // null controller = "no foreign territorial tax" for that place, and nothing is collected.
        // Stage 2 (co-op fork, F3/F5a/F5c): a realm may tax and be taxed. A non-realm player faction (the Spectator) never.
        private static void PostTaxControllerFor(MapParent settlement, ref Faction __result)
        {
            if (!MP.IsInMultiplayer)
                return;

            if (HegemonyRealms.RealmsActive)
            {
                if (BlockedPlayerFaction(__result, true))
                    __result = null;
            }
            else if (__result is { IsPlayer: true } || IsPlayerPlace(settlement))
                __result = null;
        }

        // Stage 2 (co-op fork, F5b): a realm may be aggressor or victim. The Spectator stays blocked on both sides.
        private static bool PreRetaliationAttacked(Settlement victim, Faction aggressor)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var lifted = HegemonyRealms.RealmsActive;
            return !BlockedPlayerFaction(aggressor, lifted) && !BlockedPlayerFaction(victim?.Faction, lifted);
        }

        // Stage 2 (co-op fork): Owner reads no OfPlayer. A Spectator context sees no player-controlled caravan, so it returns null.
        private static bool PreEncounterOwner(ref Faction __result)
        {
            if (!MP.IsInMultiplayer || HegemonyRealms.RealmsActive)
                return true;

            __result = null;
            return false;
        }

        #endregion
    }
}
