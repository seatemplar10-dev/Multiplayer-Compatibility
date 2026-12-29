using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat;

/// <summary>Sensible Bed Ownership by 1trickPwnyta</summary>
/// <remarks>Fixes for gizmos and Waylith parallel-render thread safety for static bedCache/preferredBeds.</remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3328702448"/>
[MpCompatFor("sensiblebedownership.1trickPwnyta")]
public class SensibleBedOwnershipCompat
{
    private static readonly object BedCacheLock = new();
    private static volatile Building_Bed[] cachedBeds = Array.Empty<Building_Bed>();
    private static int dirtyGen = 1;
    private static int builtGen = 0;

    private static readonly object PreferredBedsLock = new();
    private static Dictionary<Pawn, Building_Bed> preferredBedsDict;
    private static FieldInfo fBedCache;
    private static FieldInfo fBedCacheDirty;

    public SensibleBedOwnershipCompat(ModContentPack mod)
    {
        // Unassign all
        MP.RegisterSyncMethod(AccessTools.Method("SensibleBedOwnership.Patch_CompAssignableToPawn_Bed_TryUnassignPawn:Prefix"));
        MP.RegisterSyncMethod(AccessTools.Method("SensibleBedOwnership.Patch_CompAssignableToPawn_DeathrestCasket_TryUnassignPawn:Prefix"));
        // Unassign one
        MP.RegisterSyncDelegate(AccessTools.TypeByName("SensibleBedOwnership.Patch_CompAssignableToPawn"), "<>c__DisplayClass2_2", "<Postfix>b__3");

        // Field v2 (Desync-host-176671): Waylith's ParallelGetPreRenderResults invokes CaptureExpansion.IsCaged ->
        // Pawn_Ownership.get_OwnedBed -> Utility.AllAssignedBedsAndDeathrestCaskets concurrently across worker threads.
        // The mod's unlocked static HashSet<Building_Bed> bedCache raced on rebuild, poisoning a slot with null on host
        // only and causing a NRE + extra GetNextID in JobDriver_Ingest. Replace with a lock-rebuilt volatile array
        // snapshot and lock-guarded preferredBeds access.
        try
        {
            var utilType = AccessTools.TypeByName("SensibleBedOwnership.Utility");
            if (utilType != null)
            {
                fBedCache = AccessTools.DeclaredField(utilType, "bedCache");
                fBedCacheDirty = AccessTools.DeclaredField(utilType, "bedCacheDirty");
                var fPreferred = AccessTools.DeclaredField(utilType, "preferredBeds");
                preferredBedsDict = fPreferred?.GetValue(null) as Dictionary<Pawn, Building_Bed>;

                var mAllAssigned = AccessTools.DeclaredMethod(utilType, "AllAssignedBedsAndDeathrestCaskets", new[] { typeof(Pawn) });
                var mSetDirty = AccessTools.DeclaredMethod(utilType, "SetBedCacheDirty", Type.EmptyTypes);
                var mGetPref = AccessTools.DeclaredMethod(utilType, "GetPreferredBed", new[] { typeof(Pawn) });
                var mSetPref = AccessTools.DeclaredMethod(utilType, "SetPreferredBed", new[] { typeof(Pawn), typeof(Building_Bed) });
                var mClearPref = AccessTools.DeclaredMethod(utilType, "ClearPreferredBeds", Type.EmptyTypes);

                if (mAllAssigned != null)
                    MpCompat.harmony.Patch(mAllAssigned, prefix: new HarmonyMethod(typeof(SensibleBedOwnershipCompat), nameof(PreAllAssignedBeds)) { priority = Priority.First });
                if (mSetDirty != null)
                    MpCompat.harmony.Patch(mSetDirty, prefix: new HarmonyMethod(typeof(SensibleBedOwnershipCompat), nameof(PreSetBedCacheDirty)) { priority = Priority.First });
                if (preferredBedsDict != null)
                {
                    if (mGetPref != null)
                        MpCompat.harmony.Patch(mGetPref, prefix: new HarmonyMethod(typeof(SensibleBedOwnershipCompat), nameof(PreGetPreferredBed)) { priority = Priority.First });
                    if (mSetPref != null)
                        MpCompat.harmony.Patch(mSetPref, prefix: new HarmonyMethod(typeof(SensibleBedOwnershipCompat), nameof(PreSetPreferredBed)) { priority = Priority.First });
                    if (mClearPref != null)
                        MpCompat.harmony.Patch(mClearPref, prefix: new HarmonyMethod(typeof(SensibleBedOwnershipCompat), nameof(PreClearPreferredBeds)) { priority = Priority.First });
                }

                var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClearAll != null)
                    MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(SensibleBedOwnershipCompat), nameof(ResetState)));

                Log.Message("[MPCompat - SensibleBedOwnership] thread-safe volatile bedCache snapshot active (Waylith parallel-render guard).");
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[MPCompat - SensibleBedOwnership] thread-safe bedCache guard init failed: " + ex.Message);
        }
    }

    private static void ResetState()
    {
        lock (BedCacheLock)
        {
            cachedBeds = Array.Empty<Building_Bed>();
            Interlocked.Increment(ref dirtyGen);
            try
            {
                if (fBedCache?.GetValue(null) is HashSet<Building_Bed> hs) hs.Clear();
                fBedCacheDirty?.SetValue(null, true);
            }
            catch { }
        }
        lock (PreferredBedsLock)
        {
            preferredBedsDict?.Clear();
        }
    }

    private static bool PreSetBedCacheDirty()
    {
        Interlocked.Increment(ref dirtyGen);
        return false;
    }

    private static Building_Bed[] GetSnapshot()
    {
        int g = Volatile.Read(ref dirtyGen);
        if (g == Volatile.Read(ref builtGen))
            return cachedBeds;

        lock (BedCacheLock)
        {
            int startGen = Volatile.Read(ref dirtyGen);
            if (startGen == Volatile.Read(ref builtGen))
                return cachedBeds;

            var maps = Find.Maps;
            if (maps == null || maps.Count == 0)
            {
                cachedBeds = Array.Empty<Building_Bed>();
                Volatile.Write(ref builtGen, startGen);
                return cachedBeds;
            }

            var list = new List<Building_Bed>(32);
            var seen = new HashSet<Building_Bed>();
            for (int m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                var lister = map?.listerBuildings;
                if (lister == null) continue;
                foreach (var bed in lister.AllBuildingsColonistOfClass<Building_Bed>())
                {
                    if (bed != null && seen.Add(bed))
                        list.Add(bed);
                }
            }

            var arr = list.Count == 0 ? Array.Empty<Building_Bed>() : list.ToArray();
            cachedBeds = arr;
            Volatile.Write(ref builtGen, startGen);
            return arr;
        }
    }

    private static bool PreAllAssignedBeds(Pawn pawn, ref List<Building_Bed> __result)
    {
        var result = new List<Building_Bed>();
        if (pawn == null)
        {
            __result = result;
            return false;
        }

        var beds = GetSnapshot();
        for (int i = 0; i < beds.Length; i++)
        {
            var bed = beds[i];
            if (bed == null || bed.Destroyed) continue;
            var owners = bed.OwnersForReading;
            if (owners != null && owners.Contains(pawn))
                result.Add(bed);
        }

        __result = result;
        return false;
    }

    private static bool PreGetPreferredBed(Pawn pawn, ref Building_Bed __result)
    {
        if (pawn == null) { __result = null; return false; }
        lock (PreferredBedsLock)
        {
            __result = preferredBedsDict.TryGetValue(pawn, out var bed) ? bed : null;
        }
        return false;
    }

    private static bool PreSetPreferredBed(Pawn pawn, Building_Bed bed)
    {
        if (pawn == null) return false;
        lock (PreferredBedsLock)
        {
            preferredBedsDict[pawn] = bed;
        }
        return false;
    }

    private static bool PreClearPreferredBeds()
    {
        lock (PreferredBedsLock)
        {
            preferredBedsDict.Clear();
        }
        return false;
    }
}
