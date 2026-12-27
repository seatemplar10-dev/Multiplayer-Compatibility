using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Vehicle Map Framework (OELS.VehicleMapFramework) Field v2 multiplayer fixes:
    /// 1. CrossMapMapPawnsCache.Get Prefix in MP:
    ///    - Bounds-checks mapIndex [0, 128) and tests lowMask/highMask.
    ///    - Splits UI vs Simulation positively (IsSimulation = main thread &amp;&amp; (IsExecutingSyncCommand || Multiplayer.Ticking)).
    ///    - UI calls (and Patch_MapPawns_AllPawns which includes unspawned container pawns) build a fresh List&lt;Pawn&gt; without
    ///      touching simulation caches or __instance.tmpMaps.
    ///    - Simulation calls use a sparse per-instance Dictionary keyed by ((long)(faction != null ? faction.loadID + 1 : 0) &lt;&lt; 32) | (uint)mapIndex
    ///      (eliminating the stock ((loadID &lt;&lt; 4) | mapIndex) collision and null/0 overlap), invalidated via cacheGen bumped by
    ///      Postfixes on DirtyAll/ClearAll/RecacheMask, and cleared on load/joinpoint via Track2SMF.RegisterReset.
    /// 2. Patch_ColonistBar_CheckRecacheEntries compat:
    ///    - Prefixes VMF's Transpiler when MP.enabled to match either Find.get_Maps() or MP's ColonistBarCheckRecacheEntriesPatch.GetFilteredMaps(),
    ///      inserts ExcludeVehicleMapsCompat(IEnumerable&lt;Map&gt;) -&gt; List&lt;Map&gt; (safe in either patch order), and replaces MapPawns.get_FreeColonists()
    ///      with SafeFreeColonists(MapPawns) which filters into a fresh List&lt;Pawn&gt; without mutating instance.FreeColonists in place.
    ///    - Leaves ExcludeVehicleMaps(List&lt;Map&gt;) intact for Patch_TacticalColonistBar_RebuildEntries.
    /// </summary>
    [MpCompatFor("OELS.VehicleMapFramework")]
    public class FieldV2VehicleMapFramework
    {
        private const string Tag = "[MPCompat - VMF FieldV2] ";

        private sealed class CacheEntry
        {
            public int Gen = -1;
            public int Tick = -1;
            public readonly List<Pawn> Pawns = new List<Pawn>();
        }

        // Positive simulation check (mirrors PerformanceOptimizer.IsSimulation)
        private static Func<bool> tickingGetter;

        // CrossMapMapPawnsCache compiled accessors
        private static Func<Map, int> getMapIndexFn;
        private static Func<ulong> getLowMaskFn;
        private static Func<ulong> getHighMaskFn;
        private static Action<ulong> setLowMaskFn;
        private static Action<ulong> setHighMaskFn;
        private static Action clearAllFn;
        private static Action<Map, List<Map>> vehicleMapsOnMapFn;
        private static Func<object, MapPawns, Faction, IReadOnlyList<Pawn>> invokeGetPawnsFn;

        // Patch_MapPawns_AllPawns singleton cache identity (unspawned holder safety)
        private static FieldInfo fAllPawnsCache;
        private static object allPawnsCacheInstance;

        // Sparse per-instance simulation cache (main-thread simulation only)
        private static readonly Dictionary<object, Dictionary<long, CacheEntry>> simCaches = new Dictionary<object, Dictionary<long, CacheEntry>>();
        private static int cacheGen;

        // Patch_ColonistBar_CheckRecacheEntries helpers
        private static Func<Map, Pawn> getVehicleOfMapFn;
        private static Func<Pawn, Map> getInteriorMapFn;
        private static Func<Map, Map> getGroundMapFn;
        private static Func<Thing, Map> mapHeldBaseMapFn;
        private static MethodInfo mMpFilteredMaps;

        public FieldV2VehicleMapFramework(ModContentPack mod)
        {
            try
            {
                var tickingProp = AccessTools.Property(AccessTools.TypeByName("Multiplayer.Client.Multiplayer"), "Ticking")?.GetGetMethod(true);
                if (tickingProp != null)
                    tickingGetter = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), tickingProp);
                else
                    Log.Warning(Tag + "Multiplayer.Client.Multiplayer:Ticking not found; falling back to !MP.InInterface.");

                int installed = 0;
                if (InstallCrossMapMapPawnsCacheFix())
                    installed++;
                if (InstallColonistBarCompatFix())
                    installed++;
                if (InstallSinkerMoteGuard())
                    installed++;

                Log.Message($"{Tag}installed {installed}/3 groups (CrossMapMapPawnsCache UI/sim split + sparse key, ColonistBar transpiler compat, sinker mote MP guard).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool InstallCrossMapMapPawnsCacheFix()
        {
            Type cacheType = AccessTools.TypeByName("VehicleMapFramework.CrossMapMapPawnsCache");
            Type parentsType = AccessTools.TypeByName("VehicleMapFramework.VehicleMapParentsComponent");
            Type vmuType = AccessTools.TypeByName("VehicleMapFramework.VehicleMapUtility");
            if (cacheType == null || parentsType == null || vmuType == null)
            {
                Log.Warning(Tag + "CrossMapMapPawnsCache / VehicleMapParentsComponent / VehicleMapUtility not found; skipped.");
                return false;
            }

            MethodInfo mGet = AccessTools.DeclaredMethod(cacheType, "Get", new[] { typeof(Map), typeof(IReadOnlyList<Pawn>), typeof(Faction) });
            MethodInfo mDirtyAll = AccessTools.DeclaredMethod(cacheType, "DirtyAll", Type.EmptyTypes);
            MethodInfo mClearAll = AccessTools.DeclaredMethod(cacheType, "ClearAll", Type.EmptyTypes);
            MethodInfo mRecacheMask = AccessTools.DeclaredMethod(cacheType, "RecacheMask", Type.EmptyTypes);
            FieldInfo fLowMask = AccessTools.DeclaredField(cacheType, "lowMask");
            FieldInfo fHighMask = AccessTools.DeclaredField(cacheType, "highMask");
            FieldInfo fGetPawns = AccessTools.DeclaredField(cacheType, "GetPawns");
            MethodInfo mGetMapIndex = AccessTools.DeclaredMethod(parentsType, "GetMapIndex", new[] { typeof(Map) });
            MethodInfo mVehicleMapsOnMap = AccessTools.DeclaredMethod(vmuType, "VehicleMapsOnMap", new[] { typeof(Map), typeof(List<Map>) });

            if (mGet == null || fLowMask == null || fHighMask == null || fGetPawns == null || mGetMapIndex == null || mVehicleMapsOnMap == null)
            {
                Log.Warning(Tag + "CrossMapMapPawnsCache required members missing; skipped.");
                return false;
            }

            getMapIndexFn = (Func<Map, int>)Delegate.CreateDelegate(typeof(Func<Map, int>), mGetMapIndex);
            vehicleMapsOnMapFn = (Action<Map, List<Map>>)Delegate.CreateDelegate(typeof(Action<Map, List<Map>>), mVehicleMapsOnMap);
            if (mClearAll != null)
                clearAllFn = (Action)Delegate.CreateDelegate(typeof(Action), mClearAll);

            getLowMaskFn = Expression.Lambda<Func<ulong>>(Expression.Field(null, fLowMask)).Compile();
            getHighMaskFn = Expression.Lambda<Func<ulong>>(Expression.Field(null, fHighMask)).Compile();
            var pMaskVal = Expression.Parameter(typeof(ulong), "v");
            setLowMaskFn = Expression.Lambda<Action<ulong>>(
                Expression.Block(typeof(void), Expression.Assign(Expression.Field(null, fLowMask), pMaskVal)), pMaskVal).Compile();
            setHighMaskFn = Expression.Lambda<Action<ulong>>(
                Expression.Block(typeof(void), Expression.Assign(Expression.Field(null, fHighMask), pMaskVal)), pMaskVal).Compile();

            var pInst = Expression.Parameter(typeof(object), "inst");
            var pMp = Expression.Parameter(typeof(MapPawns), "mp");
            var pFac = Expression.Parameter(typeof(Faction), "fac");
            var fieldExpr = Expression.Field(Expression.Convert(pInst, cacheType), fGetPawns);
            invokeGetPawnsFn = Expression.Lambda<Func<object, MapPawns, Faction, IReadOnlyList<Pawn>>>(
                Expression.Invoke(fieldExpr, pMp, pFac), pInst, pMp, pFac).Compile();

            Type allPawnsPatchType = AccessTools.TypeByName("VehicleMapFramework.VMF_HarmonyPatches.Patch_MapPawns_AllPawns");
            fAllPawnsCache = allPawnsPatchType == null ? null : AccessTools.DeclaredField(allPawnsPatchType, "cache");

            MpCompat.harmony.Patch(mGet,
                prefix: new HarmonyMethod(typeof(FieldV2VehicleMapFramework), nameof(PreCacheGet)) { priority = Priority.First });

            if (mDirtyAll != null)
                MpCompat.harmony.Patch(mDirtyAll, postfix: new HarmonyMethod(typeof(FieldV2VehicleMapFramework), nameof(PostDirtyAll)));
            if (mClearAll != null)
                MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(FieldV2VehicleMapFramework), nameof(PostClearAll)));
            if (mRecacheMask != null)
                MpCompat.harmony.Patch(mRecacheMask, postfix: new HarmonyMethod(typeof(FieldV2VehicleMapFramework), nameof(PostRecacheMask)));

            Track2SMF.RegisterReset(ResetCrossMapPawnsCache);
            return true;
        }

        private static bool IsSimulation()
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (!UnityData.IsInMainThread)
                return false;
            if (MP.IsExecutingSyncCommand)
                return true;
            return tickingGetter != null ? tickingGetter() : !MP.InInterface;
        }

        private static bool IsAllPawnsCache(object instance)
        {
            if (fAllPawnsCache == null || instance == null)
                return false;
            var target = allPawnsCacheInstance;
            if (target == null)
            {
                target = fAllPawnsCache.GetValue(null);
                allPawnsCacheInstance = target;
            }
            return ReferenceEquals(instance, target);
        }

        private static bool PreCacheGet(object __instance, Map map, IReadOnlyList<Pawn> result, Faction faction, ref IReadOnlyList<Pawn> __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (map == null || __instance == null)
            {
                __result = result;
                return false;
            }

            int mapIndex = getMapIndexFn(map);
            if (mapIndex < 0 || mapIndex >= 128)
            {
                __result = result;
                return false;
            }

            if (mapIndex < 64)
            {
                if ((getLowMaskFn() & (1UL << mapIndex)) == 0UL)
                {
                    __result = result;
                    return false;
                }
            }
            else
            {
                if ((getHighMaskFn() & (1UL << (mapIndex - 64))) == 0UL)
                {
                    __result = result;
                    return false;
                }
            }

            bool isSim = IsSimulation();
            bool isAllPawns = IsAllPawnsCache(__instance);

            // UI calls (and AllPawns, which includes unspawned pawns whose container holders can change without RegisterPawn)
            // build a fresh List<Pawn> without touching sim caches or __instance.tmpMaps.
            if (!isSim || isAllPawns)
            {
                var fresh = new List<Pawn>(result?.Count ?? 0);
                if (result != null)
                    fresh.AddRange(result);

                var localMaps = new List<Map>(4);
                vehicleMapsOnMapFn(map, localMaps);
                for (int i = 0; i < localMaps.Count; i++)
                {
                    Map vMap = localMaps[i];
                    if (vMap?.mapPawns == null)
                        continue;
                    IReadOnlyList<Pawn> sub = invokeGetPawnsFn(__instance, vMap.mapPawns, faction);
                    if (sub != null)
                        fresh.AddRange(sub);
                }
                __result = fresh;
                return false;
            }

            int gen = Volatile.Read(ref cacheGen);
            int nowTick = Find.TickManager?.TicksGame ?? -1;
            long key = ((long)(faction != null ? faction.loadID + 1 : 0) << 32) | (uint)mapIndex;

            if (!simCaches.TryGetValue(__instance, out var dict))
            {
                dict = new Dictionary<long, CacheEntry>(16);
                simCaches[__instance] = dict;
            }

            if (dict.TryGetValue(key, out CacheEntry entry) && entry.Gen == gen)
            {
                __result = entry.Pawns;
                return false;
            }

            if (entry == null)
            {
                entry = new CacheEntry();
                dict[key] = entry;
            }

            entry.Pawns.Clear();
            if (result != null)
                entry.Pawns.AddRange(result);

            var simMaps = new List<Map>(4);
            vehicleMapsOnMapFn(map, simMaps);
            for (int i = 0; i < simMaps.Count; i++)
            {
                Map vMap = simMaps[i];
                if (vMap?.mapPawns == null)
                    continue;
                IReadOnlyList<Pawn> sub = invokeGetPawnsFn(__instance, vMap.mapPawns, faction);
                if (sub != null)
                    entry.Pawns.AddRange(sub);
            }

            // Stamp with gen captured before recomputing so any re-entrant invalidation forces a refresh on next call.
            entry.Gen = gen;
            entry.Tick = nowTick;
            __result = entry.Pawns;
            return false;
        }

        private static void PostDirtyAll() => Interlocked.Increment(ref cacheGen);

        private static void PostRecacheMask() => Interlocked.Increment(ref cacheGen);

        private static void PostClearAll()
        {
            Interlocked.Increment(ref cacheGen);
            if (UnityData.IsInMainThread)
                simCaches.Clear();
        }

        private static void ResetCrossMapPawnsCache()
        {
            try
            {
                Interlocked.Increment(ref cacheGen);
                simCaches.Clear();
                allPawnsCacheInstance = null;
                setLowMaskFn?.Invoke(0UL);
                setHighMaskFn?.Invoke(0UL);
                clearAllFn?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "CrossMapMapPawnsCache reset failed: " + ex.Message);
            }
        }

        private static bool InstallColonistBarCompatFix()
        {
            Type patchType = AccessTools.TypeByName("VehicleMapFramework.VMF_HarmonyPatches.Patch_ColonistBar_CheckRecacheEntries");
            Type vmuType = AccessTools.TypeByName("VehicleMapFramework.VehicleMapUtility");
            Type vpmType = AccessTools.TypeByName("VehicleMapFramework.VehiclePawnWithMap");
            if (patchType == null || vmuType == null || vpmType == null)
            {
                Log.Warning(Tag + "Patch_ColonistBar_CheckRecacheEntries / VehicleMapUtility / VehiclePawnWithMap not found; skipped.");
                return false;
            }

            MethodInfo mVmfTranspiler = AccessTools.DeclaredMethod(patchType, "Transpiler", new[] { typeof(IEnumerable<CodeInstruction>) });
            MethodInfo mIsVehicleMapOf = AccessTools.DeclaredMethod(vmuType, "IsVehicleMapOf", new[] { typeof(Map), vpmType.MakeByRefType() });
            FieldInfo fInteriorMap = AccessTools.DeclaredField(vpmType, "interiorMap");
            MethodInfo mGetGroundMap = AccessTools.DeclaredMethod(vmuType, "get_GroundMap", new[] { typeof(Map) });
            MethodInfo mMapHeldBaseMap = AccessTools.DeclaredMethod(vmuType, "MapHeldBaseMap", new[] { typeof(Thing) });
            if (mVmfTranspiler == null || mIsVehicleMapOf == null || fInteriorMap == null || mGetGroundMap == null || mMapHeldBaseMap == null)
            {
                Log.Warning(Tag + "Patch_ColonistBar_CheckRecacheEntries helper members missing; skipped.");
                return false;
            }

            // Map m => { VehiclePawnWithMap v; return IsVehicleMapOf(m, out v) ? (Pawn)v : null; }
            var pMap = Expression.Parameter(typeof(Map), "m");
            var vVeh = Expression.Variable(vpmType, "v");
            getVehicleOfMapFn = Expression.Lambda<Func<Map, Pawn>>(
                Expression.Block(
                    new[] { vVeh },
                    Expression.Condition(
                        Expression.Call(mIsVehicleMapOf, pMap, vVeh),
                        Expression.Convert(vVeh, typeof(Pawn)),
                        Expression.Constant(null, typeof(Pawn)))),
                pMap).Compile();

            var pPawn = Expression.Parameter(typeof(Pawn), "p");
            getInteriorMapFn = Expression.Lambda<Func<Pawn, Map>>(
                Expression.Field(Expression.Convert(pPawn, vpmType), fInteriorMap), pPawn).Compile();

            getGroundMapFn = (Func<Map, Map>)Delegate.CreateDelegate(typeof(Func<Map, Map>), mGetGroundMap);
            mapHeldBaseMapFn = (Func<Thing, Map>)Delegate.CreateDelegate(typeof(Func<Thing, Map>), mMapHeldBaseMap);
            mMpFilteredMaps = AccessTools.DeclaredMethod("Multiplayer.Client.Patches.ColonistBarCheckRecacheEntriesPatch:GetFilteredMaps");

            MpCompat.harmony.Patch(mVmfTranspiler,
                prefix: new HarmonyMethod(typeof(FieldV2VehicleMapFramework), nameof(PreColonistBarTranspiler)) { priority = Priority.First });

            // If VMF already patched ColonistBar.CheckRecacheEntries before our Mod ctor ran, re-apply its transpiler
            // through VMF_Harmony.Instance so our prefix takes effect immediately while keeping VMF's Harmony ownership.
            MethodInfo mCheckRecache = AccessTools.DeclaredMethod(typeof(ColonistBar), "CheckRecacheEntries");
            if (mCheckRecache != null)
            {
                var info = Harmony.GetPatchInfo(mCheckRecache);
                if (info?.Transpilers != null && info.Transpilers.Any(p => p.PatchMethod == mVmfTranspiler))
                {
                    Type vmfHarmonyType = AccessTools.TypeByName("VehicleMapFramework.VMF_HarmonyPatches.VMF_Harmony");
                    Harmony vmfHarmony = (vmfHarmonyType == null ? null : AccessTools.DeclaredField(vmfHarmonyType, "Instance")?.GetValue(null)) as Harmony;
                    if (vmfHarmony != null)
                    {
                        vmfHarmony.Unpatch(mCheckRecache, mVmfTranspiler);
                        vmfHarmony.Patch(mCheckRecache, transpiler: new HarmonyMethod(mVmfTranspiler));
                        Log.Message(Tag + "re-applied already-installed Patch_ColonistBar_CheckRecacheEntries transpiler cleanly.");
                    }
                    else
                    {
                        MpCompat.harmony.Unpatch(mCheckRecache, mVmfTranspiler);
                        MpCompat.harmony.Patch(mCheckRecache, transpiler: new HarmonyMethod(mVmfTranspiler));
                        Log.Message(Tag + "re-applied already-installed Patch_ColonistBar_CheckRecacheEntries transpiler via MPCompat.");
                    }
                }
            }

            return true;
        }

        private static bool PreColonistBarTranspiler(IEnumerable<CodeInstruction> instructions, ref IEnumerable<CodeInstruction> __result)
        {
            if (!MP.enabled)
                return true;

            __result = TranspileColonistBarCheckRecache(instructions);
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspileColonistBarCheckRecache(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.ToList();
            MethodInfo mFindMaps = AccessTools.PropertyGetter(typeof(Find), nameof(Find.Maps));
            MethodInfo mFreeColonists = AccessTools.PropertyGetter(typeof(MapPawns), nameof(MapPawns.FreeColonists));
            MethodInfo mExcludeCompat = AccessTools.DeclaredMethod(typeof(FieldV2VehicleMapFramework), nameof(ExcludeVehicleMapsCompat), new[] { typeof(IEnumerable<Map>) });
            MethodInfo mSafeFreeColonists = AccessTools.DeclaredMethod(typeof(FieldV2VehicleMapFramework), nameof(SafeFreeColonists), new[] { typeof(MapPawns) });

            int mapsPatched = 0;
            int colonistsPatched = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if (mapsPatched == 0
                    && ((mFindMaps != null && codes[i].Calls(mFindMaps))
                        || (mMpFilteredMaps != null && codes[i].Calls(mMpFilteredMaps))))
                {
                    codes.Insert(i + 1, new CodeInstruction(OpCodes.Call, mExcludeCompat));
                    mapsPatched++;
                    i++;
                    continue;
                }

                if (colonistsPatched == 0 && mFreeColonists != null && codes[i].Calls(mFreeColonists))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = mSafeFreeColonists;
                    colonistsPatched++;
                }
            }

            if (mapsPatched != 1 || colonistsPatched != 1)
                Log.Warning($"{Tag}ColonistBar.CheckRecacheEntries compat transpiler matched maps={mapsPatched}, freeColonists={colonistsPatched} (expected 1, 1).");

            return codes;
        }

        public static List<Map> ExcludeVehicleMapsCompat(IEnumerable<Map> maps)
        {
            var filtered = new List<Map>();
            if (maps == null)
                return filtered;

            foreach (Map m in maps)
            {
                if (m == null)
                    continue;
                Pawn vehicle = getVehicleOfMapFn != null ? getVehicleOfMapFn(m) : null;
                if (vehicle == null || !vehicle.Spawned)
                {
                    filtered.Add(m);
                    continue;
                }
                Map interior = getInteriorMapFn != null ? getInteriorMapFn(vehicle) : null;
                if (m != interior)
                    filtered.Add(m);
            }
            return filtered;
        }

        public static List<Pawn> SafeFreeColonists(MapPawns instance)
        {
            var filtered = new List<Pawn>();
            if (instance == null)
                return filtered;

            List<Pawn> freeColonists = instance.FreeColonists;
            if (freeColonists == null || freeColonists.Count == 0)
                return filtered;

            Map groundMap = getGroundMapFn != null && instance.map != null
                ? getGroundMapFn(instance.map)
                : instance.map;

            for (int i = 0; i < freeColonists.Count; i++)
            {
                Pawn p = freeColonists[i];
                if (p?.MapHeld != null && (mapHeldBaseMapFn != null ? mapHeldBaseMapFn(p) : p.MapHeld) == groundMap)
                    filtered.Add(p);
            }
            return filtered;
        }

        private static bool InstallSinkerMoteGuard()
        {
            var skipInMp = new HarmonyMethod(typeof(FieldV2VehicleMapFramework), nameof(SkipSinkerMoteInMp)) { priority = Priority.First };
            int patched = 0;
            var subTrigger = AccessTools.DeclaredMethod("VehicleMapFramework.SubEffector_SpawnSinkerMote:SubTrigger");
            if (subTrigger != null)
            {
                MpCompat.harmony.Patch(subTrigger, prefix: skipInMp);
                patched++;
            }
            else
                Log.Warning(Tag + "VehicleMapFramework.SubEffector_SpawnSinkerMote:SubTrigger not found.");

            var spawnMote = AccessTools.DeclaredMethod("VehicleMapFramework.Reactor_Sink:SpawnMote");
            if (spawnMote != null)
            {
                MpCompat.harmony.Patch(spawnMote, prefix: skipInMp);
                patched++;
            }
            else
                Log.Warning(Tag + "VehicleMapFramework.Reactor_Sink:SpawnMote not found.");

            return patched == 2;
        }

        private static bool SkipSinkerMoteInMp() => !MP.IsInMultiplayer;
    }
}
