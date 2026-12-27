using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    // -------------------------------------------------------------------------
    // Harmony Duplicate-Wrapper & Inherited-Target Deduplicator
    //
    // Root cause (verified in Lib.Harmony 3.0.0-rc.2 + VehicleInteriorFramework):
    // Mods such as chaotic.rvinterior.VIF, TD_Enhancement_Pack, and
    // Mlie.FlickableStorage iterate concrete subclasses and call
    // AccessTools.Method(subType, ...).Distinct(). Because .NET MethodInfo.Equals
    // compares ReflectedType in addition to DeclaringType, .Distinct() fails to
    // collapse identical inherited base methods. PatchClassProcessor.BulkPatch ->
    // AddJobPatch lacks the IsDeclaredMember() check that PatchProcessor.Patch()
    // has, so Harmony creates hundreds of separate HarmonySharedState keys and
    // separate MonoMod IDetour chains on the EXACT SAME native base method
    // (e.g. 748x on Verse.AI.ThinkNode_JobGiver::TryIssueJobPackage, 112x on
    // RimWorld.WorkGiver_Scanner::HasJobOnThing, 35x on WorkGiver_Scanner::JobOnThing,
    // 229x on Verse.Designator::Selected, 15x on Building_Storage::get_HaulDestinationEnabled).
    //
    // Two-stage fix:
    // 1. InstallEarly(harmony) (called from MpCompat ctor, mod #37, before content mods):
    //    Prefixes PatchClassProcessor.AddJobPatch for normal Prefix/Postfix/Finalizer
    //    patches to canonicalize non-declared inherited MethodBases via
    //    GetDeclaredMember() and collapse duplicate (declaredMethod, AttributePatch)
    //    entries before Harmony ever creates duplicate PatchInfo entries or chained
    //    MonoMod native detours. Never touches Transpilers or Harmony 3 Infix patches.
    // 2. RunPass("startup") (called once via LongEventHandler.ExecuteWhenFinished
    //    after startup, before any MP session begins):
    //    Strips any remaining same-method duplicate (owner, PatchMethod) entries from
    //    Prefixes, Postfixes, and Finalizers while preserving earliest Patch metadata
    //    and skipping Transpilers, Infixes, and Multiplayer/MPCompat owners.
    // -------------------------------------------------------------------------
    [StaticConstructorOnStartup]
    public static class AuditHarmonyDedup
    {
        private static readonly HashSet<string> ProtectedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "multiplayer",
            "rimworld.multiplayer.compat",
            "sea.mplab",
            "sea.waylithcompat",
        };

        private static bool earlyInstalled;
        private static int canonicalizedAtPatchTime;
        private static int collapsedAtPatchTime;
        private static readonly object fallbackLocker = new object();
        private static object cachedHarmonyLocker;
        private static bool harmonyLockerResolved;

        private static object GetHarmonyLocker()
        {
            if (harmonyLockerResolved)
                return cachedHarmonyLocker ?? fallbackLocker;
            harmonyLockerResolved = true;
            try
            {
                // Harmony 1.7 (Lib.Harmony 2.4/3.x) changed PatchProcessor.locker from a static field to a static property.
                var prop = AccessTools.Property(typeof(PatchProcessor), "locker");
                if (prop != null)
                {
                    cachedHarmonyLocker = prop.GetValue(null);
                    if (cachedHarmonyLocker != null)
                        return cachedHarmonyLocker;
                }
                var field = AccessTools.Field(typeof(PatchProcessor), "locker");
                if (field != null)
                {
                    cachedHarmonyLocker = field.GetValue(null);
                    if (cachedHarmonyLocker != null)
                        return cachedHarmonyLocker;
                }
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - HarmonyDedup] PatchProcessor.locker reflection failed, using fallback lock: {e.Message}");
            }
            return fallbackLocker;
        }

        public static void InstallEarly(Harmony harmony)
        {
            if (earlyInstalled || harmony == null)
                return;

            try
            {
                var mAddJobPatch = AccessTools.DeclaredMethod(typeof(PatchClassProcessor), "AddJobPatch");
                if (mAddJobPatch == null)
                {
                    Log.Warning("[MPCompat - HarmonyDedup] PatchClassProcessor.AddJobPatch not found; early inherited-target dedup skipped.");
                    return;
                }

                harmony.Patch(mAddJobPatch,
                    prefix: new HarmonyMethod(typeof(AuditHarmonyDedup), nameof(PreAddJobPatch)));
                earlyInstalled = true;
                Log.Message("[MPCompat - HarmonyDedup] Early BulkPatch inherited-target canonicalizer active");
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - HarmonyDedup] InstallEarly failed: {e.GetType().Name}: {e.Message}");
            }
        }

        private static bool PreAddJobPatch(ref MethodBase __1, AttributePatch __2, HashSet<(MethodBase, AttributePatch)> __3)
        {
            if (__1 == null || __2 == null)
                return true;

            // Only canonicalize/collapse ordinary Prefix, Postfix, Finalizer patches.
            // Never touch Transpilers, ReversePatches, or Harmony 3 Infix patches.
            bool isNormalWrapper =
                __2.type == HarmonyPatchType.Prefix
                || __2.type == HarmonyPatchType.Postfix
                || __2.type == HarmonyPatchType.Finalizer;

            if (!isNormalWrapper)
                return true;

            if (!__1.IsDeclaredMember())
            {
                MethodBase declared = __1.GetDeclaredMember();
                if (declared != null)
                {
                    __1 = declared;
                    Interlocked.Increment(ref canonicalizedAtPatchTime);
                }
            }

            if (__3 != null && !__3.Add((__1, __2)))
            {
                Interlocked.Increment(ref collapsedAtPatchTime);
                return false;
            }

            return true;
        }

        static AuditHarmonyDedup()
        {
            LongEventHandler.ExecuteWhenFinished(() => RunPass("startup"));
        }

        public static void RunPass(string phase)
        {
            var sw = Stopwatch.StartNew();
            int methodsCleaned = 0;
            int totalRemoved = 0;
            int failedMethods = 0;
            var removedByOwner = new Dictionary<string, int>(StringComparer.Ordinal);

            List<MethodBase> allPatched;
            try
            {
                allPatched = Harmony.GetAllPatchedMethods()
                    .Where(m => m != null)
                    .OrderBy(m => m.DeclaringType?.FullName ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(m => m.Name, StringComparer.Ordinal)
                    .ThenBy(SafeMetadataToken)
                    .ToList();
            }
            catch (Exception e)
            {
                Log.Warning($"[MPCompat - HarmonyDedup] ({phase}) GetAllPatchedMethods failed: {e.Message}");
                return;
            }

            foreach (var original in allPatched)
            {
                try
                {
                    lock (GetHarmonyLocker())
                    {
                        PatchInfo patchInfo = HarmonySharedState.GetPatchInfo(original);
                        if (patchInfo == null)
                            continue;

                        int removedHere = 0;
                        patchInfo.prefixes = DeduplicateArray(patchInfo.prefixes, removedByOwner, ref removedHere);
                        patchInfo.postfixes = DeduplicateArray(patchInfo.postfixes, removedByOwner, ref removedHere);
                        patchInfo.finalizers = DeduplicateArray(patchInfo.finalizers, removedByOwner, ref removedHere);

                        if (removedHere > 0)
                        {
                            PatchFunctions.UpdateWrapper(original, patchInfo);
                            methodsCleaned++;
                            totalRemoved += removedHere;
                        }
                    }
                }
                catch (Exception e)
                {
                    failedMethods++;
                    Log.Warning($"[MPCompat - HarmonyDedup] ({phase}) skipped {original.FullDescription()}: {e.GetType().Name}: {e.Message}");
                }
            }

            sw.Stop();
            int canon = Volatile.Read(ref canonicalizedAtPatchTime);
            int collapsed = Volatile.Read(ref collapsedAtPatchTime);
            string topOwners = removedByOwner.Count > 0
                ? string.Join(", ",
                    removedByOwner
                        .OrderByDescending(kv => kv.Value)
                        .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                        .Take(6)
                        .Select(kv => $"{kv.Key}=-{kv.Value}"))
                : "none";
            Log.Message($"[MPCompat - HarmonyDedup] ({phase}) Early canonicalized={canon}, collapsed={collapsed} bulk duplicates; post-startup deduplicated {totalRemoved} redundant wrappers across {methodsCleaned} methods in {sw.ElapsedMilliseconds}ms (failed={failedMethods}; top: {topOwners})");
        }

        private static Patch[] DeduplicateArray(Patch[] source, Dictionary<string, int> removedByOwner, ref int removedCount)
        {
            if (source == null || source.Length <= 1)
                return source;

            HashSet<(string owner, MethodInfo method)> seen = null;
            List<Patch> kept = null;
            int localRemoved = 0;

            var ordered = source.OrderBy(p => p?.index ?? int.MaxValue).ToArray();
            for (int i = 0; i < ordered.Length; i++)
            {
                var p = ordered[i];
                if (p == null)
                    continue;

                bool keepUnconditionally =
                    string.IsNullOrEmpty(p.owner)
                    || ProtectedOwners.Contains(p.owner)
                    || p.innerMethod != null
                    || p.innerTarget != null;

                MethodInfo pm = null;
                if (!keepUnconditionally)
                {
                    try { pm = p.PatchMethod; }
                    catch { keepUnconditionally = true; }
                    if (pm == null)
                        keepUnconditionally = true;
                }

                if (keepUnconditionally)
                {
                    kept?.Add(p);
                    continue;
                }

                if (seen == null)
                    seen = new HashSet<(string, MethodInfo)>();

                var key = (p.owner, pm);
                if (seen.Add(key))
                {
                    kept?.Add(p);
                }
                else
                {
                    if (kept == null)
                    {
                        kept = new List<Patch>(ordered.Length - 1);
                        for (int j = 0; j < i; j++)
                        {
                            if (ordered[j] != null)
                                kept.Add(ordered[j]);
                        }
                    }

                    localRemoved++;
                    if (removedByOwner.TryGetValue(p.owner, out int prev))
                        removedByOwner[p.owner] = prev + 1;
                    else
                        removedByOwner[p.owner] = 1;
                }
            }

            if (localRemoved == 0)
                return source;

            removedCount += localRemoved;
            return kept.ToArray();
        }

        private static int SafeMetadataToken(MethodBase m)
        {
            try { return m.MetadataToken; }
            catch { return 0; }
        }
    }
}
