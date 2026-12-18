using System;
using System.Collections.Concurrent;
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
using Verse.Profile;

namespace Multiplayer.Compat
{
    // -------------------------------------------------------------------------
    // MP compatibility guards for the 3 integrated performance mods:
    //   1. Arkymn.SlowerPawnTickRate (3524116050)
    //   2. Arkymn.PerformanceEsmolas (3676343434)
    //   3. Taranchuk.PerformanceOptimizer (2664723367) — 1.7 Waylith hardening
    //      on top of existing Source/Mods/PerformanceOptimizer.cs
    // -------------------------------------------------------------------------

    // 1. Slower Pawn Tick Rate (Arkymn.SlowerPawnTickRate)
    // JobDriver_Mine_DoDamage_Patch.Prefix compares actor.Faction != Faction.OfPlayer
    // (multifaction desync when another player faction has MiningSpeed < 0.6).
    // Replace with deterministic multifaction-safe actor.Faction == null || !actor.Faction.IsPlayer.
    [MpCompatFor("Arkymn.SlowerPawnTickRate")]
    public class AuditSlowerPawnTickRate
    {
        private static FieldInfo fIsRecursion;
        private static FieldInfo fTicksToPickHit;
        private static MethodInfo mDoDamage;

        public AuditSlowerPawnTickRate(ModContentPack mod)
        {
            try
            {
                var tHelper = AccessTools.TypeByName("SlowerPawnTickRate.MinePatchHelper");
                var tPatch = AccessTools.TypeByName("SlowerPawnTickRate.JobDriver_Mine_DoDamage_Patch");
                if (tHelper == null || tPatch == null)
                    return;

                fIsRecursion = AccessTools.Field(tHelper, "IsRecursion");
                fTicksToPickHit = AccessTools.Field(typeof(JobDriver_Mine), "ticksToPickHit");
                mDoDamage = AccessTools.Method(typeof(JobDriver_Mine), "DoDamage");

                var mOrigPrefix = AccessTools.DeclaredMethod(tPatch, "Prefix");
                if (mOrigPrefix != null && fIsRecursion != null && fTicksToPickHit != null && mDoDamage != null)
                {
                    MpCompat.harmony.Patch(mOrigPrefix,
                        prefix: new HarmonyMethod(typeof(AuditSlowerPawnTickRate), nameof(PreMineDoDamagePatch)));
                    Log.Message("[MPCompat - PerfMods] SlowerPawnTickRate: multifaction JobDriver_Mine guard active");
                }

                // FIELD1w safety hardening: (1) clamp non-animal UpdateRateTicks <= 15 so unviewed maps (VTR=15) never hit
                // delta=45/60 and break IsHashIntervalTick(15/30/50, delta); (2) lock settings window in MP against mid-session desync.
                var mUpdateRate = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.UpdateRateTicks));
                if (mUpdateRate != null)
                {
                    MpCompat.harmony.Patch(mUpdateRate,
                        postfix: new HarmonyMethod(typeof(AuditSlowerPawnTickRate), nameof(PostClampPawnUpdateRate)) { priority = Priority.Last });
                }
                var mSettings = AccessTools.DeclaredMethod("SlowerPawnTickRate.SlowerPawnTickRateSettings:DoSettingsWindowContents", new[] { typeof(Rect) })
                    ?? AccessTools.DeclaredMethod("SlowerPawnTickRate.SlowerPawnTickRateMod:DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mSettings != null)
                {
                    MpCompat.harmony.Patch(mSettings,
                        prefix: new HarmonyMethod(typeof(AuditSlowerPawnTickRate), nameof(PreSettingsWindow)) { priority = Priority.First });
                }
                Log.Message($"[MPCompat - FIELD1w TPS] SlowerPawnTickRate: non-animal <=15 clamp + MP settings lock active (settingsLocked={mSettings != null}).");
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - PerfMods] SlowerPawnTickRate guard failed: {e.GetType().Name}: {e.Message}");
            }
        }

        private static void PostClampPawnUpdateRate(Pawn __instance, ref int __result)
        {
            if (__result > 15 && __instance?.RaceProps != null && !__instance.RaceProps.Animal)
                __result = 15;
        }

        private static bool PreSettingsWindow(Rect inRect)
        {
            if (!MP.IsInMultiplayer)
                return true;
            Widgets.Label(inRect, "Multiplayer: Slower Pawn Tick Rate settings affect simulation timing and must match on every PC. Change them in single player and sync configs before hosting.");
            return false;
        }

        private static bool PreMineDoDamagePatch(
            JobDriver_Mine __0, Thing __1, Toil __2, Pawn __3, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if ((bool)fIsRecursion.GetValue(null))
            {
                __result = true;
                return false;
            }

            int ticks = (int)fTicksToPickHit.GetValue(__0);
            float miningSpeed = __3.GetStatValue(StatDefOf.MiningSpeed);
            // Multifaction-safe: clamp only non-player pawns (never read per-PC Faction.OfPlayer)
            if (miningSpeed < 0.6f && (__3.Faction == null || !__3.Faction.IsPlayer))
                miningSpeed = 0.6f;

            int ticksPerHit = (int)Math.Round(100f / miningSpeed);
            if (ticksPerHit <= 0)
                ticksPerHit = 100;

            int extraHits = ticks < 0 ? (-ticks / ticksPerHit) : 0;
            if (extraHits > 0)
            {
                fIsRecursion.SetValue(null, true);
                try
                {
                    for (int i = 0; i < extraHits; i++)
                    {
                        if (__1.Destroyed)
                            break;
                        mDoDamage.Invoke(__0, new object[] { __1, __2, __3, __1.Position });
                    }
                }
                finally
                {
                    fIsRecursion.SetValue(null, false);
                }

                fTicksToPickHit.SetValue(__0, ticks + extraHits * ticksPerHit);
            }

            __result = !__1.Destroyed;
            return false;
        }
    }

    // 2. Performance Esmolas (Arkymn.PerformanceEsmolas)
    // (a) IdeoManagerPatch.Prefix used ((object)__instance).GetHashCode() % 250 (CLR per-process
    //     identity hash -> instant MP desync!) and Faction.OfPlayer.ideos.Has(__instance)
    //     (multifaction bug). Replace with deterministic __instance.id % 250 + all player factions.
    // (b) MeditationFocusStrengthCache is a static ConditionalWeakTable<Pawn, Dictionary<int, ThingCache>>
    //     keyed by TicksGame; bypass it outside MP simulation (UI frames) and clear on LoadGame/InitNewGame.
    // (c) Force enablePlantSwayOptimization = false when Waylith Compat handles plant sway.
    [MpCompatFor("Arkymn.PerformanceEsmolas")]
    public class AuditPerformanceEsmolas
    {
        private static FieldInfo fSettings;
        private static FieldInfo fEnableIdeoThrottle;
        private static FieldInfo fMedCache;
        private static MethodInfo mMedCacheClear;
        private static Func<bool> tickingGetter;

        public AuditPerformanceEsmolas(ModContentPack mod)
        {
            try
            {
                var tMod = AccessTools.TypeByName("PerformanceEsmolas.PerformanceEsmolasMod");
                var tSettings = AccessTools.TypeByName("PerformanceEsmolas.PerformanceEsmolasSettings");
                var tIdeoPatch = AccessTools.TypeByName("PerformanceEsmolas.IdeoManagerPatch");
                var tMedCache = AccessTools.TypeByName("PerformanceEsmolas.MeditationFocusStrengthCache");

                var tickingProp = AccessTools.Property(AccessTools.TypeByName("Multiplayer.Client.Multiplayer"), "Ticking")?.GetGetMethod(true);
                if (tickingProp != null)
                    tickingGetter = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), tickingProp);

                int hooks = 0;

                if (tMod != null && tSettings != null)
                {
                    fSettings = AccessTools.Field(tMod, "settings");
                    fEnableIdeoThrottle = AccessTools.Field(tSettings, "enableIdeoManagerThrottle");

                    // Disable PlantSway optimization if Waylith Compat already handles plant sway
                    var fPlantSway = AccessTools.Field(tSettings, "enablePlantSwayOptimization");
                    var settingsObj = fSettings?.GetValue(null);
                    if (settingsObj != null && fPlantSway != null)
                    {
                        fPlantSway.SetValue(settingsObj, false);
                    }
                }

                // (a) Deterministic IdeoManagerPatch replacement in MP
                var mIdeoPrefix = tIdeoPatch != null ? AccessTools.DeclaredMethod(tIdeoPatch, "Prefix") : null;
                if (mIdeoPrefix != null)
                {
                    MpCompat.harmony.Patch(mIdeoPrefix,
                        prefix: new HarmonyMethod(typeof(AuditPerformanceEsmolas), nameof(PreIdeoManagerPatch)));
                    hooks++;
                }

                // (b) MeditationFocusStrengthCache sim-only gate + load clear
                if (tMedCache != null)
                {
                    fMedCache = AccessTools.Field(tMedCache, "cache");
                    mMedCacheClear = fMedCache?.FieldType.GetMethod("Clear", Type.EmptyTypes);

                    var mTryGet = AccessTools.DeclaredMethod(tMedCache, "TryGet");
                    var mStore = AccessTools.DeclaredMethod(tMedCache, "Store");
                    if (mTryGet != null)
                    {
                        MpCompat.harmony.Patch(mTryGet,
                            prefix: new HarmonyMethod(typeof(AuditPerformanceEsmolas), nameof(PreMedCacheTryGet)));
                        hooks++;
                    }
                    if (mStore != null)
                    {
                        MpCompat.harmony.Patch(mStore,
                            prefix: new HarmonyMethod(typeof(AuditPerformanceEsmolas), nameof(PreMedCacheStore)));
                        hooks++;
                    }

                    var mLoad = AccessTools.DeclaredMethod(typeof(Game), nameof(Game.LoadGame));
                    var mInit = AccessTools.DeclaredMethod(typeof(Game), nameof(Game.InitNewGame));
                    if (mLoad != null)
                        MpCompat.harmony.Patch(mLoad, prefix: new HarmonyMethod(typeof(AuditPerformanceEsmolas), nameof(ClearMedCache)));
                    if (mInit != null)
                        MpCompat.harmony.Patch(mInit, prefix: new HarmonyMethod(typeof(AuditPerformanceEsmolas), nameof(ClearMedCache)));
                }

                Log.Message($"[MPCompat - PerfMods] PerformanceEsmolas: deterministic IdeoTick + sim-only MeditationCache guards active ({hooks} hooks)");
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - PerfMods] PerformanceEsmolas guard failed: {e.GetType().Name}: {e.Message}");
            }
        }

        private static bool IsSimulation()
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (MP.IsExecutingSyncCommand)
                return true;
            return tickingGetter != null ? tickingGetter() : !MP.InInterface;
        }

        private static bool PreIdeoManagerPatch(Ideo __0, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var settingsObj = fSettings?.GetValue(null);
            if (settingsObj != null && fEnableIdeoThrottle != null && !(bool)fEnableIdeoThrottle.GetValue(settingsObj))
            {
                __result = true;
                return false;
            }

            if (__0 == null)
            {
                __result = true;
                return false;
            }

            // Never throttle any player faction's ideology (multifaction-safe)
            var factions = Find.FactionManager?.AllFactionsListForReading;
            if (factions != null)
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (f != null && f.IsPlayer && f.ideos != null && f.ideos.Has(__0))
                    {
                        __result = true;
                        return false;
                    }
                }
            }

            // Deterministic saved Ideo.id instead of per-process CLR GetHashCode()
            __result = ((__0.id & 0x7FFFFFFF) % 250) == (Find.TickManager.TicksGame % 250);
            return false;
        }

        private static bool PreMedCacheTryGet(out float __2, ref bool __result)
        {
            __2 = 0f;
            if (!IsSimulation())
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool PreMedCacheStore()
        {
            return IsSimulation();
        }

        private static void ClearMedCache()
        {
            try
            {
                var table = fMedCache?.GetValue(null);
                if (table != null && mMedCacheClear != null)
                    mMedCacheClear.Invoke(table, null);
            }
            catch { }
        }
    }

    // 3. Performance Optimizer (Taranchuk.PerformanceOptimizer) — Waylith 1.7 hardening
    // Prevent FasterGetCompReplacement from scanning/transpiling Waylith, RLO, MPCompat,
    // or Sea's custom DLLs at startup, and install a thread-safe static-def cache on
    // StatWorker_MarketValue.CalculableRecipe when PO's own option is disabled.
    [MpCompatFor("Taranchuk.PerformanceOptimizer")]
    public class AuditPerformanceOptimizer17
    {
        private readonly struct CachedRecipe
        {
            public readonly RecipeDef Value;
            public CachedRecipe(RecipeDef value) { Value = value; }
        }

        private static readonly ConcurrentDictionary<BuildableDef, CachedRecipe> calculableRecipeCache =
            new ConcurrentDictionary<BuildableDef, CachedRecipe>();
        private static bool calculableCacheInstalled;

        public AuditPerformanceOptimizer17(ModContentPack mod)
        {
            try
            {
                var tFast = AccessTools.TypeByName("PerformanceOptimizer.Optimization_FasterGetCompReplacement");
                var fSkip = tFast != null ? AccessTools.Field(tFast, "assembliesToSkip") : null;
                if (fSkip?.GetValue(null) is HashSet<string> skipSet)
                {
                    string[] extra =
                    {
                        "Waylith",
                        "RimWorldWaylith",
                        "SeaWaylithCompat",
                        "RimWorldLoadingOptimizer",
                        "Multiplayer_Compat",
                        "SeaTweaks",
                        "SeaAirOverWalls",
                        "SeaMPLab",
                        "SeaCabinDecor",
                    };
                    foreach (var s in extra)
                        skipSet.Add(s);
                    Log.Message($"[MPCompat - PerfMods] PerformanceOptimizer: added {extra.Length} Waylith/MP assemblies to FasterGetCompReplacement skip list");
                }

                // FIELD1w TPS: redirect PerformanceOptimizer's 7 FasterGetCompReplacement MethodInfo fields to our
                // lock-free, count-validated, negative-caching SafeComponentCache BEFORE PO.Initialize() transpiles callers.
                SwapFasterGetCompMethods(tFast);

                // Install AFTER StaticConstructorOnStartupUtility.CallAll() and AFTER PerformanceOptimizer applies its patches.
                // (LongEventHandler.ExecuteWhenFinished from Mod ctor runs FIFO *before* CallAll / PO.Initialize.)
                var poInit = AccessTools.DeclaredMethod("PerformanceOptimizer.PerformanceOptimizerSettings:Initialize");
                if (poInit != null)
                {
                    MpCompat.harmony.Patch(poInit,
                        prefix: new HarmonyMethod(typeof(AuditPerformanceOptimizer17), nameof(PrePoInitialize)) { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(AuditPerformanceOptimizer17), nameof(InstallCalculableRecipeCache)) { priority = Priority.Last });
                }
                else
                {
                    LongEventHandler.ExecuteWhenFinished(InstallCalculableRecipeCache);
                }

                var mResetStatic = AccessTools.DeclaredMethod("PerformanceOptimizer.PerformanceOptimizerMod:ResetStaticData", Type.EmptyTypes);
                if (mResetStatic != null)
                    MpCompat.harmony.Patch(mResetStatic, postfix: new HarmonyMethod(typeof(SafeComponentCache), nameof(SafeComponentCache.ClearAll)));
                var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClearAll != null)
                    MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(SafeComponentCache), nameof(SafeComponentCache.ClearAll)));
                var mMapDeinit = AccessTools.DeclaredMethod(typeof(MapDeiniter), nameof(MapDeiniter.Deinit));
                if (mMapDeinit != null)
                    MpCompat.harmony.Patch(mMapDeinit, postfix: new HarmonyMethod(typeof(SafeComponentCache), nameof(SafeComponentCache.ClearMaps)));
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - PerfMods] PerformanceOptimizer 1.7 guard failed: {e.GetType().Name}: {e.Message}");
            }
        }

        private static bool fastCompSwapped;

        private static void PrePoInitialize()
        {
            if (!fastCompSwapped)
                SwapFasterGetCompMethods(AccessTools.TypeByName("PerformanceOptimizer.Optimization_FasterGetCompReplacement"));
        }

        private static void SwapFasterGetCompMethods(Type tFast)
        {
            if (tFast == null || fastCompSwapped) return;
            int swapped = 0;
            swapped += SwapField(tFast, "genericMapGetComp", nameof(SafeComponentCache.GetMapComponentFast));
            swapped += SwapField(tFast, "genericWorldGetComp", nameof(SafeComponentCache.GetWorldComponentFast));
            swapped += SwapField(tFast, "genericGameGetComp", nameof(SafeComponentCache.GetGameComponentFast));
            swapped += SwapField(tFast, "genericHediffTryGetComp", nameof(SafeComponentCache.TryGetHediffCompFast));
            swapped += SwapField(tFast, "genericWorldObjectGetComp", nameof(SafeComponentCache.GetWorldObjectCompFast));
            swapped += SwapField(tFast, "genericThingDefCompProps", nameof(SafeComponentCache.GetThingDefPropsFast));
            swapped += SwapField(tFast, "genericHediffDefCompProps", nameof(SafeComponentCache.GetHediffDefPropsFast));
            if (swapped > 0)
            {
                fastCompSwapped = true;
                Log.Message($"[MPCompat - FIELD1w TPS] PerformanceOptimizer: redirected {swapped}/7 FasterGetCompReplacement targets to worker-safe negative-caching SafeComponentCache.");
            }
        }

        private static int SwapField(Type tFast, string fieldName, string methodName)
        {
            var f = AccessTools.Field(tFast, fieldName);
            var m = AccessTools.DeclaredMethod(typeof(SafeComponentCache), methodName);
            if (f == null || m == null || f.FieldType != typeof(MethodInfo))
                return 0;
            f.SetValue(null, m);
            return 1;
        }

        private static void InstallCalculableRecipeCache()
        {
            if (calculableCacheInstalled)
                return;
            calculableCacheInstalled = true;

            try
            {
                var target = AccessTools.DeclaredMethod(typeof(StatWorker_MarketValue), nameof(StatWorker_MarketValue.CalculableRecipe), new[] { typeof(BuildableDef) });
                if (target == null)
                    return;

                // If PerformanceOptimizer's own CalculableRecipe optimization is already patched & active, skip.
                var poType = AccessTools.TypeByName("PerformanceOptimizer.Optimization_StatWorker_MarketValue_CalculableRecipe");
                var info = Harmony.GetPatchInfo(target);
                if (poType != null && info?.Prefixes != null && info.Prefixes.Any(p => p.PatchMethod?.DeclaringType == poType))
                {
                    Log.Message("[MPCompat - PerfMods] StatWorker_MarketValue.CalculableRecipe already cached by PerformanceOptimizer; skipping fallback cache.");
                    return;
                }

                MpCompat.harmony.Patch(
                    target,
                    prefix: new HarmonyMethod(typeof(AuditPerformanceOptimizer17), nameof(PreCalculableRecipe)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(AuditPerformanceOptimizer17), nameof(PostCalculableRecipe)) { priority = Priority.Last });

                var clearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (clearAll != null)
                {
                    MpCompat.harmony.Patch(clearAll, postfix: new HarmonyMethod(typeof(AuditPerformanceOptimizer17), nameof(ClearCalculableRecipeCache)));
                }

                var initNew = AccessTools.DeclaredMethod(typeof(Game), nameof(Game.InitNewGame));
                if (initNew != null)
                {
                    MpCompat.harmony.Patch(initNew, prefix: new HarmonyMethod(typeof(AuditPerformanceOptimizer17), nameof(ClearCalculableRecipeCache)));
                }

                Log.Message("[MPCompat - PerfMods] StatWorker_MarketValue.CalculableRecipe static-def cache active (FIELD1u, post-PO.Initialize).");
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - PerfMods] CalculableRecipe cache install failed: {e.GetType().Name}: {e.Message}");
            }
        }

        private static bool PreCalculableRecipe(BuildableDef def, out bool __state, ref RecipeDef __result)
        {
            if (def == null)
            {
                __state = false;
                return true;
            }
            if (calculableRecipeCache.TryGetValue(def, out var cached))
            {
                __result = cached.Value;
                __state = false;
                return false;
            }
            __state = true;
            return true;
        }

        private static void PostCalculableRecipe(BuildableDef def, bool __state, RecipeDef __result)
        {
            if (__state && def != null)
                calculableRecipeCache[def] = new CachedRecipe(__result);
        }

        private static void ClearCalculableRecipeCache()
        {
            calculableRecipeCache.Clear();
        }
    }

    // 4. Codex Ordinis - Core (codexordinis.core) — FIELD1u perf guard for Codex 2.1.7 Ranks.WallSettle().
    // In MP multifaction, Ranks.WallSettle() iterates AllFactionsListForReading where x.IsPlayer, which includes
    // MP's hidden Spectator faction. Because Spectator has no StandingRecord and mayReadLive is false in MP,
    // BandEra(Spectator) returns 0 -> unreadFactions >= 1 -> WallRules.SettleDone returns false ->
    // wallSettled stays 0 forever and WallSettle() re-runs WallMove() + PawnsFinder on EVERY single game tick.
    // Fix: exclude MP's Spectator faction from WallSettle's faction list so wallSettled settles to 1 once
    // all real player factions are read, and throttle retries while unsettled to deterministic TicksGame % 250 == 0.
    [MpCompatFor("codexordinis.core")]
    public class AuditAresCodexPerf
    {
        private static readonly MethodInfo AllFactionsGetter =
            AccessTools.PropertyGetter(typeof(FactionManager), nameof(FactionManager.AllFactionsListForReading));
        private static int replacedReads;

        public AuditAresCodexPerf(ModContentPack mod)
        {
            try
            {
                var ranksType = AccessTools.TypeByName("Ares.Ranks");
                if (ranksType == null)
                    return;

                // FIELD1w (S2-01): guard BOTH WallSettle (2.1.7+) AND WallOfficers (2.2.2+).
                // Uses TribalsEraStore.IsSpectator (NEVER !x.Hidden — Vlad's Faction_36 Fist has hidden=True!).
                string[] methods = { "WallSettle", "WallOfficers" };
                var transpiler = new HarmonyMethod(typeof(AuditAresCodexPerf), nameof(TranspileWallSettle));
                var prefix = new HarmonyMethod(typeof(AuditAresCodexPerf), nameof(PreWallSettle)) { priority = Priority.First };
                int guarded = 0;
                for (int i = 0; i < methods.Length; i++)
                {
                    string name = methods[i];
                    var target = AccessTools.DeclaredMethod(ranksType, name, Type.EmptyTypes);
                    if (target == null)
                        continue;

                    replacedReads = 0;
                    MpCompat.harmony.Patch(target, transpiler: transpiler);

                    int initialReads = replacedReads;
                    if (initialReads == 0)
                    {
                        MpCompat.harmony.Unpatch(target, HarmonyPatchType.Transpiler, MpCompat.harmony.Id);
                        Log.Warning($"[MPCompat - PerfMods] AresCodex Ranks.{name} shape changed (0 AllFactionsListForReading reads); skipping Spectator guard.");
                        continue;
                    }

                    var prefixToUse = target.ReturnType == typeof(bool)
                        ? prefix
                        : new HarmonyMethod(typeof(AuditAresCodexPerf), nameof(PreWallVoid)) { priority = Priority.First };
                    MpCompat.harmony.Patch(target, prefix: prefixToUse);
                    guarded++;
                    Log.Message($"[MPCompat - PerfMods] AresCodex Ranks.{name} guard active (spectator filter reads={initialReads}, ret={target.ReturnType.Name}, unsettled retry every 250 ticks).");
                }
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - PerfMods] AresCodex Wall guard failed: {e.GetType().Name}: {e.Message}");
            }
        }

        private static bool PreWallVoid()
        {
            if (!MP.IsInMultiplayer)
                return true;
            var tm = Find.TickManager;
            return tm == null || tm.TicksGame % 250 == 0;
        }

        private static bool PreWallSettle(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var tm = Find.TickManager;
            if (tm != null && tm.TicksGame % 250 != 0)
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static IEnumerable<CodeInstruction> TranspileWallSettle(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(AuditAresCodexPerf), nameof(NonSpectatorFactions));
            foreach (var ci in instructions)
            {
                if (AllFactionsGetter != null && ci.Calls(AllFactionsGetter))
                {
                    replacedReads++;
                    yield return new CodeInstruction(OpCodes.Call, helper).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        private static List<Faction> NonSpectatorFactions(FactionManager mgr)
        {
            var all = mgr?.AllFactionsListForReading;
            if (all == null || !MP.IsInMultiplayer)
                return all;

            var spec = TribalsEraStore.Spectator();
            var filtered = new List<Faction>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f != null && !TribalsEraStore.IsSpectator(f, spec))
                    filtered.Add(f);
            }
            return filtered;
        }
    }
}
