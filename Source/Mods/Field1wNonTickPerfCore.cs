using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    // =========================================================================
    // 1. SafeComponentCache — Lock-free, count-validated, negative-caching
    //    replacement for PerformanceOptimizer.ComponentCache (~61-63 ms saved,
    //    fixes 29-worker TryGetHediffCompFast race + 100% null-miss bug).
    //    Wired in AuditPerformanceOptimizer17 BEFORE PO.Initialize() runs.
    // =========================================================================
    public static class SafeComponentCache
    {
        private static readonly object clearLock = new object();
        private static readonly List<Action> clearAll = new List<Action>();
        private static readonly List<Action> clearMaps = new List<Action>();

        private static void RegisterClear(Action clear, bool isMap = false)
        {
            lock (clearLock)
            {
                clearAll.Add(clear);
                if (isMap) clearMaps.Add(clear);
            }
        }

        public static void ClearAll()
        {
            Action[] actions;
            lock (clearLock) actions = clearAll.ToArray();
            for (int i = 0; i < actions.Length; i++) actions[i]();
        }

        public static void ClearMaps()
        {
            Action[] actions;
            lock (clearLock) actions = clearMaps.ToArray();
            for (int i = 0; i < actions.Length; i++) actions[i]();
        }

        // 1a. MapComponent — count-validated negative cache, lock-free reads, worker-safe
        private static class MapCache<T> where T : MapComponent
        {
            public readonly struct Entry
            {
                public readonly T Comp;
                public readonly int Count;
                public Entry(T c, int n) { Comp = c; Count = n; }
            }
            public static readonly ConcurrentDictionary<Map, Entry> Table = new ConcurrentDictionary<Map, Entry>();
            public static int ApproxCount;
            static MapCache() => RegisterClear(() => { Table.Clear(); Volatile.Write(ref ApproxCount, 0); }, isMap: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetMapComponentFast<T>(Map map) where T : MapComponent
        {
            if (map == null) return null;
            List<MapComponent> comps = map.components;
            int count = comps?.Count ?? 0;
            var table = MapCache<T>.Table;
            if (table.TryGetValue(map, out var entry) && entry.Count == count)
                return entry.Comp;
            T found = map.GetComponent<T>();
            if (Interlocked.Increment(ref MapCache<T>.ApproxCount) > 256)
            {
                table.Clear();
                Volatile.Write(ref MapCache<T>.ApproxCount, 1);
            }
            table[map] = new MapCache<T>.Entry(found, count); // caches null safely!
            return found;
        }

        // 1b. HediffComp — fast HediffWithComps filter FIRST + loadID+ReferenceEquals+count-validated (29-worker safe!)
        private static class HediffCache<T> where T : HediffComp
        {
            public readonly struct Entry
            {
                public readonly Hediff Owner;
                public readonly T Comp;
                public readonly int CompsCount;
                public Entry(Hediff o, T c, int n) { Owner = o; Comp = c; CompsCount = n; }
            }
            public static readonly ConcurrentDictionary<int, Entry> Table = new ConcurrentDictionary<int, Entry>();
            public static int ApproxCount;
            static HediffCache() => RegisterClear(() => { Table.Clear(); Volatile.Write(ref ApproxCount, 0); });
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T TryGetHediffCompFast<T>(Hediff hd) where T : HediffComp
        {
            if (hd is not HediffWithComps hwc) return null;
            List<HediffComp> comps = hwc.comps;
            if (comps == null || comps.Count == 0) return null;

            int id = hd.loadID;
            int count = comps.Count;
            var table = HediffCache<T>.Table;
            if (id >= 0 && table.TryGetValue(id, out var entry) && ReferenceEquals(entry.Owner, hd) && entry.CompsCount == count)
                return entry.Comp;

            T found = null;
            for (int i = 0; i < count; i++)
            {
                HediffComp c = comps[i];
                if (c?.props != null && c.props.compClass == typeof(T)) { found = c as T; break; }
            }
            if (found == null)
            {
                for (int i = 0; i < count; i++)
                {
                    if (comps[i] is T match) { found = match; break; }
                }
            }
            if (id >= 0)
            {
                if (Interlocked.Increment(ref HediffCache<T>.ApproxCount) > 16384)
                {
                    table.Clear();
                    Volatile.Write(ref HediffCache<T>.ApproxCount, 1);
                }
                table[id] = new HediffCache<T>.Entry(hd, found, count); // caches null safely!
            }
            return found;
        }

        // 1c. WorldObjectComp — count-validated negative cache, worker-safe
        private static class WorldObjectCache<T> where T : WorldObjectComp
        {
            public readonly struct Entry
            {
                public readonly WorldObject Owner;
                public readonly T Comp;
                public readonly int Count;
                public Entry(WorldObject o, T c, int n) { Owner = o; Comp = c; Count = n; }
            }
            public static readonly ConcurrentDictionary<int, Entry> Table = new ConcurrentDictionary<int, Entry>();
            public static int ApproxCount;
            static WorldObjectCache() => RegisterClear(() => { Table.Clear(); Volatile.Write(ref ApproxCount, 0); });
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetWorldObjectCompFast<T>(WorldObject wo) where T : WorldObjectComp
        {
            if (wo == null) return null;
            List<WorldObjectComp> comps = wo.comps;
            if (comps == null || comps.Count == 0) return null;
            int id = wo.ID;
            int count = comps.Count;
            var table = WorldObjectCache<T>.Table;
            if (id >= 0 && table.TryGetValue(id, out var entry) && ReferenceEquals(entry.Owner, wo) && entry.Count == count)
                return entry.Comp;

            T found = null;
            for (int i = 0; i < count; i++)
                if (comps[i]?.GetType() == typeof(T)) { found = comps[i] as T; break; }
            if (found == null)
                for (int i = 0; i < count; i++)
                    if (comps[i] is T match) { found = match; break; }
            if (id >= 0)
            {
                if (Interlocked.Increment(ref WorldObjectCache<T>.ApproxCount) > 8192)
                {
                    table.Clear();
                    Volatile.Write(ref WorldObjectCache<T>.ApproxCount, 1);
                }
                table[id] = new WorldObjectCache<T>.Entry(wo, found, count);
            }
            return found;
        }

        // 1d. WorldComponent & GameComponent — atomic immutable volatile slot, count-validated negative cache
        private static class WorldCache<T> where T : WorldComponent
        {
            public sealed class Slot
            {
                public readonly World Owner;
                public readonly T Comp;
                public readonly int Count;
                public Slot(World w, T c, int n) { Owner = w; Comp = c; Count = n; }
            }
            public static volatile Slot Current;
            static WorldCache() => RegisterClear(() => Current = null);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetWorldComponentFast<T>(World world) where T : WorldComponent
        {
            if (world == null) return null;
            int count = world.components?.Count ?? 0;
            var s = WorldCache<T>.Current;
            if (s != null && ReferenceEquals(s.Owner, world) && s.Count == count) return s.Comp;
            T found = world.GetComponent<T>();
            WorldCache<T>.Current = new WorldCache<T>.Slot(world, found, count);
            return found;
        }

        private static class GameCache<T> where T : GameComponent
        {
            public sealed class Slot
            {
                public readonly Game Owner;
                public readonly T Comp;
                public readonly int Count;
                public Slot(Game g, T c, int n) { Owner = g; Comp = c; Count = n; }
            }
            public static volatile Slot Current;
            static GameCache() => RegisterClear(() => Current = null);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetGameComponentFast<T>(Game game) where T : GameComponent
        {
            if (game == null) return null;
            int count = game.components?.Count ?? 0;
            var s = GameCache<T>.Current;
            if (s != null && ReferenceEquals(s.Owner, game) && s.Count == count) return s.Comp;
            T found = game.GetComponent<T>();
            GameCache<T>.Current = new GameCache<T>.Slot(game, found, count);
            return found;
        }

        // 1e. ThingDef / HediffDef CompProps — static def ConcurrentDictionary with negative caching
        private static class ThingDefPropsCache<T> where T : CompProperties
        {
            public static readonly ConcurrentDictionary<ushort, T> Table = new ConcurrentDictionary<ushort, T>();
            static ThingDefPropsCache() => RegisterClear(() => Table.Clear());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetThingDefPropsFast<T>(ThingDef def) where T : CompProperties
        {
            if (def == null || def.comps == null || def.comps.Count == 0) return null;
            ushort hash = def.shortHash;
            if (hash != 0 && ThingDefPropsCache<T>.Table.TryGetValue(hash, out var cached)) return cached;
            T found = null;
            for (int i = 0; i < def.comps.Count; i++)
                if (def.comps[i] is T m) { found = m; break; }
            if (hash != 0)
                ThingDefPropsCache<T>.Table[hash] = found;
            return found;
        }

        private static class HediffDefPropsCache<T> where T : HediffCompProperties
        {
            public static readonly ConcurrentDictionary<ushort, T> Table = new ConcurrentDictionary<ushort, T>();
            static HediffDefPropsCache() => RegisterClear(() => Table.Clear());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetHediffDefPropsFast<T>(HediffDef def) where T : HediffCompProperties
        {
            if (def == null || def.comps == null || def.comps.Count == 0) return null;
            ushort hash = def.shortHash;
            if (hash != 0 && HediffDefPropsCache<T>.Table.TryGetValue(hash, out var cached)) return cached;
            T found = null;
            for (int i = 0; i < def.comps.Count; i++)
                if (def.comps[i] is T m) { found = m; break; }
            if (hash != 0)
                HediffDefPropsCache<T>.Table[hash] = found;
            return found;
        }
    }

    // =========================================================================
    // 2. Squishy.GunRecoil (local.gunrecoil) — Kills the #1 Lock Storm!
    //    57.3 ms main + 117.6 ms PreDrawVisibleThings stall + 174.3 ms BG workers.
    //    Lock-free immutable ActiveKeySnapshot in peacetime AND combat +
    //    lock-free per-frame SquishyWalkMotion read across 29 Waylith workers.
    // =========================================================================
    [MpCompatFor("local.gunrecoil")]
    public class AuditSquishyGunRecoilPerf
    {
        private sealed class ActiveKeySnapshot
        {
            public static readonly ActiveKeySnapshot Empty = new ActiveKeySnapshot(Array.Empty<Pawn>(), null);
            public readonly Pawn[] Keys;
            public readonly HashSet<Pawn> Set; // non-null only if Keys.Length > 32

            public ActiveKeySnapshot(Pawn[] keys, HashSet<Pawn> set)
            {
                Keys = keys;
                Set = set;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Contains(Pawn pawn)
            {
                if (Keys.Length == 0 || pawn == null) return false;
                if (Set != null) return Set.Contains(pawn);
                Pawn[] arr = Keys;
                for (int i = 0; i < arr.Length; i++)
                    if (ReferenceEquals(arr[i], pawn)) return true;
                return false;
            }
        }

        private sealed class WalkState
        {
            public Pawn Pawn;
            public float Weight;
            public int LastFrame = -1;
            public int LastSeenFrame;
            public Vector3 LastDrawPos;
            public int LastMovedTick = -1000;
            public bool HasDrawPos;
            public Pawn MountedRider;
            public int MountedRiderFrame = -1;
            public int EligibilityFrame = -1;
            public bool Eligible;
        }

        private static IDictionary activeDict;
        private static object activeLockObj;
        private static MethodInfo mGunAnimClear;
        private static volatile ActiveKeySnapshot snapshot = ActiveKeySnapshot.Empty;
        private static Type animFrameType;

        // SquishyWalkMotion lock-free ConcurrentDictionary state (Seat 2 hardened: serialized settings/GiddyUp init + zero-boxing refs)
        private static readonly ConcurrentDictionary<int, WalkState> walkStates = new ConcurrentDictionary<int, WalkState>();
        private static readonly object walkSettingsLock = new object();
        private static int walkNextPruneFrame;
        private static Func<object> getSettingsFn;
        private static AccessTools.FieldRef<object, bool> enabledRef;
        private static AccessTools.FieldRef<object, bool> walkEnabledRef;
        private static FastInvokeHandler walkAnimForHandler;
        private static FastInvokeHandler isExcludedHandler;
        private static Func<Pawn, Pawn> mountedRiderForFn;
        private static FieldInfo fMountedLookupDone;
        private static FieldInfo fMountedJobDriverType;
        private static FieldInfo fMountedRiderProp;

        public AuditSquishyGunRecoilPerf(ModContentPack mod)
        {
            try
            {
                InstallGunAnimEnginePatch();
                InstallWalkMotionPatch();
                InstallSmyhTextureVariantsPatch();
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] Squishy.GunRecoil lock-free patch failed: " + ex);
            }
        }

        private static void InstallSmyhTextureVariantsPatch()
        {
            Type smyhType = AccessTools.TypeByName("GunRecoil.SmyhDirectEditor");
            if (smyhType == null) return;
            MethodInfo mAddTex = AccessTools.DeclaredMethod(smyhType, "AddTextureVariants");
            if (mAddTex == null) return;
            MpCompat.harmony.Patch(mAddTex, prefix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PreAddTextureVariants)) { priority = Priority.First });
            Log.Message("[MPCompat - FIELD1w TPS] Squishy.SmyhDirectEditor.AddTextureVariants redundant-bundle-scan guard active.");
        }

        private static bool PreAddTextureVariants(ThingDef def, System.Collections.IList variants)
        {
            // AddGraphicVariants already extracted Graphic_Random.subGraphics; skip 78x uncached ContentFinder<Texture2D>.Get scans across all mod bundles.
            if (variants != null && variants.Count > 0)
                return false;
            return true;
        }

        private static void InstallGunAnimEnginePatch()
        {
            Type engine = AccessTools.TypeByName("GunRecoil.GunAnimEngine");
            if (engine == null) return;

            FieldInfo fActive = AccessTools.DeclaredField(engine, "active");
            FieldInfo fLock = AccessTools.DeclaredField(engine, "activeLock");
            activeDict = fActive?.GetValue(null) as IDictionary;
            activeLockObj = fLock?.GetValue(null);
            if (activeDict == null || activeLockObj == null) return;

            MethodInfo mAnyActive = AccessTools.PropertyGetter(engine, "AnyActive");
            MethodInfo mIsAnim = AccessTools.DeclaredMethod(engine, "IsAnimating", new[] { typeof(Pawn) });
            MethodInfo mPlay = AccessTools.DeclaredMethod(engine, "Play");
            mGunAnimClear = AccessTools.DeclaredMethod(engine, "Clear", Type.EmptyTypes);

            MethodInfo mTryGetFrame4 = null;
            foreach (MethodInfo m in engine.GetMethods(AccessTools.allDeclared))
            {
                if (m.Name == "TryGetFrame" && m.GetParameters().Length == 4)
                {
                    mTryGetFrame4 = m;
                    break;
                }
            }

            if (mAnyActive == null || mIsAnim == null || mPlay == null || mGunAnimClear == null || mTryGetFrame4 == null)
                return;

            Type frameParamType = mTryGetFrame4.GetParameters()[1].ParameterType;
            if (!frameParamType.IsByRef) return;
            animFrameType = frameParamType.GetElementType();
            if (animFrameType == null || !animFrameType.IsValueType) return;

            RefreshSnapshotLocked(null);

            MpCompat.harmony.Patch(mAnyActive, prefix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PreAnyActive)) { priority = Priority.First });
            MpCompat.harmony.Patch(mIsAnim, prefix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PreIsAnimating)) { priority = Priority.First });
            MpCompat.harmony.Patch(mTryGetFrame4,
                transpiler: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(TranspileTryGetFrame4)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PostTryGetFrame4)) { priority = Priority.Last });
            MpCompat.harmony.Patch(mPlay, postfix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PostMutator)) { priority = Priority.Last });
            MpCompat.harmony.Patch(mGunAnimClear, postfix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PostClear)) { priority = Priority.Last });

            // Seat 2 fix: clear GunAnimEngine.active & snapshot on map/world unload so /joinpoint mid-combat never pins AnyActive=true.
            var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (mClearAll != null)
                MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(ClearGunAnimOnUnload)));

            Log.Message("[MPCompat - FIELD1w TPS] Squishy.GunRecoil lock-free ActiveKeySnapshot + TryGetFrame transpiler + unload reset active.");
        }

        private static void ClearGunAnimOnUnload()
        {
            try
            {
                mGunAnimClear?.Invoke(null, null);
            }
            catch { }
            if (activeLockObj != null)
            {
                lock (activeLockObj)
                    snapshot = ActiveKeySnapshot.Empty;
            }
        }

        private static bool PreAnyActive(ref bool __result)
        {
            __result = snapshot.Keys.Length > 0;
            return false;
        }

        private static bool PreIsAnimating(Pawn pawn, ref bool __result)
        {
            __result = snapshot.Contains(pawn);
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ShouldSkipTryGetFrame(Pawn pawn) => !snapshot.Contains(pawn);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SetDefaultRotAndMirror(out Rot4 rot, out float mirror)
        {
            rot = Rot4.South;
            mirror = 1f;
        }

        private static IEnumerable<CodeInstruction> TranspileTryGetFrame4(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var list = new List<CodeInstruction>(instructions);
            if (list.Count == 0 || animFrameType == null)
                return list;

            Label runOriginal = il.DefineLabel();
            list[0].labels.Add(runOriginal);

            var prefixIl = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(AuditSquishyGunRecoilPerf), nameof(ShouldSkipTryGetFrame))),
                new CodeInstruction(OpCodes.Brfalse_S, runOriginal),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Initobj, animFrameType),
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Ldarg_3),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(AuditSquishyGunRecoilPerf), nameof(SetDefaultRotAndMirror))),
                new CodeInstruction(OpCodes.Ldc_I4_0),
                new CodeInstruction(OpCodes.Ret)
            };

            prefixIl.AddRange(list);
            return prefixIl;
        }

        private static void PostTryGetFrame4(Pawn pawn, bool __result)
        {
            // CRITICAL: lock-free fast-return when pawn wasn't in snapshot (otherwise Postfix would re-introduce lock on misses!).
            if (!__result && snapshot.Contains(pawn))
                RefreshSnapshotLocked(pawn);
        }

        private static void PostMutator() => RefreshSnapshotLocked(null);

        private static void PostClear()
        {
            lock (activeLockObj)
                snapshot = ActiveKeySnapshot.Empty;
        }

        private static void RefreshSnapshotLocked(Pawn maybeRemoved)
        {
            lock (activeLockObj)
            {
                int count = activeDict.Count;
                if (count == 0)
                {
                    snapshot = ActiveKeySnapshot.Empty;
                    return;
                }
                if (maybeRemoved != null && count == snapshot.Keys.Length && activeDict.Contains(maybeRemoved))
                    return;

                Pawn[] keys = new Pawn[count];
                int idx = 0;
                foreach (object k in activeDict.Keys)
                {
                    if (k is Pawn p && idx < count)
                        keys[idx++] = p;
                }
                if (idx != count) Array.Resize(ref keys, idx);
                HashSet<Pawn> set = idx > 32 ? new HashSet<Pawn>(keys) : null;
                snapshot = new ActiveKeySnapshot(keys, set);
            }
        }

        private static void InstallWalkMotionPatch()
        {
            Type walkType = AccessTools.TypeByName("GunRecoil.SquishyWalkMotion");
            Type modType = AccessTools.TypeByName("GunRecoil.GunRecoilMod");
            if (walkType == null || modType == null) return;

            FieldInfo fSettings = AccessTools.Field(modType, "Settings");
            PropertyInfo pSettings = fSettings == null ? AccessTools.Property(modType, "Settings") : null;
            Type settingsType = fSettings?.FieldType ?? pSettings?.PropertyType;
            if (settingsType == null) return;

            FieldInfo fEnabled = AccessTools.Field(settingsType, "enabled");
            FieldInfo fWalkEnabled = AccessTools.Field(settingsType, "walkAnimationEnabled");
            MethodInfo mWalkAnimFor = AccessTools.DeclaredMethod(settingsType, "WalkAnimationFor", new[] { typeof(Pawn) });
            MethodInfo mIsExcluded = AccessTools.DeclaredMethod(settingsType, "IsPawnExcluded", new[] { typeof(Pawn) });
            MethodInfo mMountedRiderFor = AccessTools.DeclaredMethod(walkType, "MountedRiderFor", new[] { typeof(Pawn) });

            // Seat 2 Blocker #2 fix: pre-warm SquishyWalkMotion's GiddyUp lazy lookup ONCE on main thread before 29 workers run!
            fMountedLookupDone = AccessTools.DeclaredField(walkType, "mountedRiderLookupDone");
            fMountedJobDriverType = AccessTools.DeclaredField(walkType, "mountedJobDriverType");
            fMountedRiderProp = AccessTools.DeclaredField(walkType, "mountedRiderProperty");
            if (fMountedLookupDone != null && fMountedJobDriverType != null && fMountedRiderProp != null)
            {
                Type giddyType = AccessTools.TypeByName("GiddyUp.Jobs.JobDriver_Mounted");
                fMountedJobDriverType.SetValue(null, giddyType);
                fMountedRiderProp.SetValue(null, giddyType == null ? null : AccessTools.Property(giddyType, "Rider"));
                fMountedLookupDone.SetValue(null, true);
            }

            MethodInfo mTryGet4 = null;
            foreach (MethodInfo m in walkType.GetMethods(AccessTools.allDeclared))
            {
                if (m.Name == "TryGet" && m.GetParameters().Length == 4)
                {
                    mTryGet4 = m;
                    break;
                }
            }
            MethodInfo mClear = AccessTools.DeclaredMethod(walkType, "Clear", Type.EmptyTypes);

            if (fEnabled == null || fWalkEnabled == null || mWalkAnimFor == null || mIsExcluded == null || mMountedRiderFor == null || mTryGet4 == null)
                return;

            enabledRef = AccessTools.FieldRefAccess<bool>(settingsType, "enabled");
            walkEnabledRef = AccessTools.FieldRefAccess<bool>(settingsType, "walkAnimationEnabled");
            walkAnimForHandler = MethodInvoker.GetHandler(mWalkAnimFor);
            isExcludedHandler = MethodInvoker.GetHandler(mIsExcluded);

            if (fSettings != null)
                getSettingsFn = () => fSettings.GetValue(null);
            else
            {
                MethodInfo mSettingsGet = pSettings.GetGetMethod(true);
                getSettingsFn = () => mSettingsGet.Invoke(null, null);
            }
            mountedRiderForFn = AccessTools.MethodDelegate<Func<Pawn, Pawn>>(mMountedRiderFor);

            MpCompat.harmony.Patch(mTryGet4, prefix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PreWalkTryGet4)) { priority = Priority.First });
            if (mClear != null)
                MpCompat.harmony.Patch(mClear, postfix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PostWalkClear)));

            var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (mClearAll != null)
                MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditSquishyGunRecoilPerf), nameof(PostWalkClear)));

            Log.Message("[MPCompat - FIELD1w TPS] Squishy.SquishyWalkMotion lock-free per-frame read active (pre-warmed GiddyUp + serialized settings cache).");
        }

        private static void PostWalkClear()
        {
            walkStates.Clear();
            Volatile.Write(ref walkNextPruneFrame, 0);
        }

        private static bool PreWalkTryGet4(Pawn pawn, out float phase, out float weight, out bool mountedAnimal, ref bool __result)
        {
            phase = 0f;
            weight = 0f;
            mountedAnimal = false;

            object settings = getSettingsFn();
            if (settings == null || !enabledRef(settings) || !walkEnabledRef(settings) || pawn == null)
            {
                __result = false;
                return false;
            }

            int id = pawn.thingIDNumber;
            int curFrame = Time.frameCount;

            // Lock-free fast path for repeat render-node calls in the same frame (6 of 7 calls/pawn/frame!)
            if (walkStates.TryGetValue(id, out WalkState existing) && ReferenceEquals(existing.Pawn, pawn) && Volatile.Read(ref existing.LastFrame) == curFrame)
            {
                if (!existing.Eligible)
                {
                    __result = false;
                    return false;
                }
                Pawn mr = existing.MountedRider;
                mountedAnimal = mr != null;
                float w = existing.Weight;
                if (w <= 0.001f)
                {
                    __result = false;
                    return false;
                }
                int ticks = Find.TickManager?.TicksGame ?? 0;
                float num = (float)(mr ?? pawn).thingIDNumber * 0.6180339f % 1f;
                float num2 = (float)(ticks - ((mr != null) ? 8 : 0)) / 60f;
                phase = (num2 * 2.05f + num) * ((float)Math.PI * 2f);
                weight = w;
                __result = true;
                return false;
            }

            if (pawn.Destroyed || !pawn.Spawned || pawn.Dead || pawn.pather == null || Current.Game == null || Find.TickManager == null)
            {
                walkStates.TryRemove(id, out _);
                __result = false;
                return false;
            }

            // Periodic stale prune (lock-free CAS gate so at most 1 thread prunes every 300 frames)
            int nextPrune = Volatile.Read(ref walkNextPruneFrame);
            if (curFrame >= nextPrune && Interlocked.CompareExchange(ref walkNextPruneFrame, curFrame + 300, nextPrune) == nextPrune)
            {
                foreach (var kv in walkStates)
                {
                    WalkState st = kv.Value;
                    if (st == null || st.Pawn == null || st.Pawn.Destroyed || !st.Pawn.Spawned || curFrame - st.LastSeenFrame > 300)
                        walkStates.TryRemove(kv.Key, out _);
                }
            }

            // Atomic GetOrAdd with static lambda avoids closure allocation on fast path (R1B-04 fix).
            WalkState state = walkStates.GetOrAdd(id, static (_, args) => new WalkState { Pawn = args.pawn, LastSeenFrame = args.curFrame }, (pawn, curFrame));

            lock (state)
            {
                if (!ReferenceEquals(state.Pawn, pawn) || curFrame - state.LastSeenFrame > 300)
                {
                    state.Pawn = pawn;
                    state.Weight = 0f;
                    state.LastFrame = -1;
                    state.LastMovedTick = -1000;
                    state.HasDrawPos = false;
                    state.MountedRider = null;
                    state.MountedRiderFrame = -1;
                    state.EligibilityFrame = -1;
                }
                state.LastSeenFrame = curFrame;

                // Serialize GunRecoilSettings.IsPawnExcluded / WalkAnimationFor (lazy pawnRecoilMap dict) inside walkSettingsLock
                // and cache per pawn for 60 frames (~1s). Note: external callers of FindPawnRecoilTune remain unsynchronized (pre-existing).
                if (state.EligibilityFrame < 0 || curFrame - state.EligibilityFrame >= 60)
                {
                    bool elig;
                    lock (walkSettingsLock)
                    {
                        elig = (bool)walkAnimForHandler(settings, pawn) && !(bool)isExcludedHandler(settings, pawn);
                    }
                    state.Eligible = elig;
                    state.EligibilityFrame = curFrame;
                }

                if (!state.Eligible)
                {
                    state.Weight = 0f;
                    Volatile.Write(ref state.LastFrame, curFrame);
                    __result = false;
                    return false;
                }

                if (state.MountedRiderFrame != curFrame)
                {
                    state.MountedRider = mountedRiderForFn(pawn);
                    state.MountedRiderFrame = curFrame;
                }
                Pawn mr = state.MountedRider;
                mountedAnimal = mr != null;

                if (Find.TickManager.Paused)
                {
                    state.Weight = 0f;
                    state.LastMovedTick = -1000;
                    state.LastDrawPos = pawn.DrawPos;
                    state.HasDrawPos = true;
                    Volatile.Write(ref state.LastFrame, curFrame);
                    __result = false;
                    return false;
                }

                if (Volatile.Read(ref state.LastFrame) != curFrame)
                {
                    Vector3 drawPos = pawn.DrawPos;
                    int ticksNow = Find.TickManager.TicksGame;
                    if (state.HasDrawPos && (drawPos - state.LastDrawPos).sqrMagnitude > 1E-08f)
                        state.LastMovedTick = ticksNow;
                    state.LastDrawPos = drawPos;
                    state.HasDrawPos = true;
                    bool recentlyMoved = ticksNow - state.LastMovedTick <= 3;
                    bool riderMoving = mr != null && mr.pather != null && mr.pather.Moving;
                    float target = (recentlyMoved && (pawn.pather.Moving | riderMoving)) ? 1f : 0f;
                    state.Weight = Mathf.MoveTowards(state.Weight, target, Time.deltaTime * 7f);
                    Volatile.Write(ref state.LastFrame, curFrame);
                }

                if (state.Weight <= 0.001f)
                {
                    __result = false;
                    return false;
                }

                int ticks = Find.TickManager.TicksGame;
                float num = (float)(mr ?? pawn).thingIDNumber * 0.6180339f % 1f;
                float num2 = (float)(ticks - ((mr != null) ? 8 : 0)) / 60f;
                phase = (num2 * 2.05f + num) * ((float)Math.PI * 2f);
                weight = state.Weight;
                __result = true;
                return false;
            }
        }
    }

    // =========================================================================
    // 3. FirefliesTwoO (Scurvyez.FirefliesTwo) — Pure-visual particle & noise cap
    //    Saves ~135-150 ms main + ~75 ms ThreadPool + ~16 ms Mesh lock.
    //    ValidEmissionCells & JobDriver_ChaseFireflies are 100% untouched.
    // =========================================================================
    [MpCompatFor("Scurvyez.FirefliesTwo")]
    public class AuditFirefliesPerf
    {
        private const int MaxFireflyParticles = 400;
        private const float MaxFireflyEmissionRate = 120f;

        public AuditFirefliesPerf(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                MethodInfo mNoise = AccessTools.DeclaredMethod("FirefliesTwoO.Builder:ConfigureNoiseModule", new[] { typeof(ParticleSystem) });
                if (mNoise != null)
                {
                    MpCompat.harmony.Patch(mNoise, postfix: new HarmonyMethod(typeof(AuditFirefliesPerf), nameof(PostConfigureNoiseModule)) { priority = Priority.Last });
                    patched++;
                }

                MethodInfo mParams = AccessTools.DeclaredMethod("FirefliesTwoO.MapComponent_NightlySpawning:UpdateParticleSystemParameters", Type.EmptyTypes);
                if (mParams != null)
                {
                    MpCompat.harmony.Patch(mParams, postfix: new HarmonyMethod(typeof(AuditFirefliesPerf), nameof(PostUpdateParams)) { priority = Priority.Last });
                    patched++;
                }

                Log.Message($"[MPCompat - FIELD1w TPS] FirefliesTwoO: Low 1-octave noise + {MaxFireflyParticles}-particle cap active ({patched}/2 hooks).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] FirefliesTwoO perf patch failed: " + ex.Message);
            }
        }

        private static void PostConfigureNoiseModule(ParticleSystem particleSys)
        {
            if (particleSys == null) return;
            var noise = particleSys.noise;
            noise.quality = ParticleSystemNoiseQuality.Low;
            if (noise.octaveCount > 1)
                noise.octaveCount = 1;
        }

        private static void PostUpdateParams(ParticleSystem ____particleSystem)
        {
            if (____particleSystem == null) return;
            var main = ____particleSystem.main;
            if (main.maxParticles > MaxFireflyParticles)
                main.maxParticles = MaxFireflyParticles;

            var emission = ____particleSystem.emission;
            var rate = emission.rateOverTime;
            if (rate.mode == ParticleSystemCurveMode.Constant && rate.constant > MaxFireflyEmissionRate)
            {
                rate.constant = MaxFireflyEmissionRate;
                emission.rateOverTime = rate;
            }
        }
    }

    // =========================================================================
    // 4. VehicleInteriorFramework ConnectedAlerts (Chaotic.RVInterior)
    //    Saves ~60-66 ms: 120-tick (~2s) Snapshot TTL via zero-out-param Prefix +
    //    120-tick Alert.Recalculate throttle on the 6 traced heavy VIF alerts.
    // =========================================================================
    [MpCompatFor("Chaotic.RVInterior")]
    public class AuditVifConnectedAlertsPerf
    {
        private sealed class AlertRecalcStamp
        {
            public Game Game;
            public Faction PlayerFaction;
            public int Frame;
            public float RealTime;
            public int Topology;
            public int MapsCount;
        }

        private const int SnapshotTtlTicks = 30;  // ~0.5s; also invalidated on Pawn.DeSpawn & pause frame window
        private const float AlertTtlRealSeconds = 6.0f; // FIELD1x: ~6s real-time TTL while unpaused (OnClick still runs live)
        private const int PauseRefreshFrames = 45;      // FIELD1x: frame gate applied ONLY while paused
        private static readonly ConditionalWeakTable<Alert, AlertRecalcStamp> alertStamps = new ConditionalWeakTable<Alert, AlertRecalcStamp>();
        private static readonly HashSet<Type> throttledAlertTypes = new HashSet<Type>();

        private static FieldInfo fCurrent;
        private static FieldInfo fCached;
        private static FieldInfo fSnapGame;
        private static FieldInfo fSnapFrame;
        private static FieldInfo fSnapTick;
        private static FieldInfo fSnapTopology;
        private static Func<int> getTopologyRevision;

        private static object trackedSnap;
        private static Faction trackedFaction;
        private static int trackedOriginTick = int.MinValue;
        private static int trackedOriginFrame = int.MinValue;
        private static int trackedMapsCount = -1;

        public AuditVifConnectedAlertsPerf(ModContentPack mod)
        {
            try
            {
                Type caType = AccessTools.TypeByName("VehicleInteriorFramework.ConnectedMaps.ConnectedAlerts");
                Type graphType = AccessTools.TypeByName("VehicleInteriorFramework.ConnectedMaps.InteriorGraph");
                if (caType == null || graphType == null) return;

                fCurrent = AccessTools.DeclaredField(caType, "current");
                fCached = AccessTools.DeclaredField(caType, "cached");
                Type snapType = fCached?.FieldType;
                fSnapGame = snapType == null ? null : AccessTools.DeclaredField(snapType, "game");
                fSnapFrame = snapType == null ? null : AccessTools.DeclaredField(snapType, "frame");
                fSnapTick = snapType == null ? null : AccessTools.DeclaredField(snapType, "tick");
                fSnapTopology = snapType == null ? null : AccessTools.DeclaredField(snapType, "topology");
                MethodInfo mTopo = AccessTools.PropertyGetter(graphType, "TopologyRevision");
                if (mTopo != null) getTopologyRevision = AccessTools.MethodDelegate<Func<int>>(mTopo);

                MethodInfo mBegin = AccessTools.DeclaredMethod(caType, "Begin");
                if (mBegin != null && fCurrent != null && fCached != null && fSnapGame != null && fSnapFrame != null && fSnapTick != null && fSnapTopology != null && getTopologyRevision != null)
                {
                    MpCompat.harmony.Patch(mBegin,
                        prefix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(PreBegin)) { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(PostBegin)) { priority = Priority.Last });

                    var mDeinit = AccessTools.DeclaredMethod(typeof(MapDeiniter), nameof(MapDeiniter.Deinit));
                    if (mDeinit != null) MpCompat.harmony.Patch(mDeinit, postfix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(InvalidateSnapshot)));
                    var mAddMap = AccessTools.DeclaredMethod(typeof(Game), nameof(Game.AddMap));
                    if (mAddMap != null) MpCompat.harmony.Patch(mAddMap, postfix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(InvalidateSnapshot)));
                    var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                    if (mClearAll != null) MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(InvalidateSnapshot)));
                    // Seat 2 fix: invalidate cached Snapshot immediately when any pawn despawns (prevents Alert_Boredom null-map NRE).
                    var mPawnDeSpawn = AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.DeSpawn), new[] { typeof(DestroyMode) });
                    if (mPawnDeSpawn != null) MpCompat.harmony.Patch(mPawnDeSpawn, postfix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(InvalidateSnapshot)));
                }

                string[] heavyAlerts =
                {
                    "RimWorld.Alert_NeedMeditationSpot",
                    "RimWorld.Alert_LowFood",
                    "RimWorld.Alert_LowBabyFood",
                    "RimWorld.Alert_LowMedicine",
                    "RimWorld.Alert_Boredom",
                    "RimWorld.Alert_NeedJoySources"
                };
                for (int i = 0; i < heavyAlerts.Length; i++)
                {
                    Type at = AccessTools.TypeByName(heavyAlerts[i]);
                    if (at != null) throttledAlertTypes.Add(at);
                }

                MethodInfo mRecalc = AccessTools.DeclaredMethod(typeof(Alert), nameof(Alert.Recalculate), Type.EmptyTypes);
                if (mRecalc != null && throttledAlertTypes.Count > 0)
                {
                    MpCompat.harmony.Patch(mRecalc, prefix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(PreAlertRecalculate)) { priority = Priority.First });
                    MethodInfo mDrawInfo = AccessTools.DeclaredMethod(typeof(Alert), nameof(Alert.DrawInfoPane), Type.EmptyTypes);
                    if (mDrawInfo != null)
                    {
                        MpCompat.harmony.Patch(mDrawInfo,
                            prefix: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(PreDrawInfoPane)) { priority = Priority.First },
                            finalizer: new HarmonyMethod(typeof(AuditVifConnectedAlertsPerf), nameof(FinDrawInfoPane)) { priority = Priority.Last });
                    }
                }

                Log.Message($"[MPCompat - FIELD1w TPS] VIF ConnectedAlerts: {SnapshotTtlTicks}-tick Snapshot TTL (DeSpawn-invalidated, Faction+pause aware) + {throttledAlertTypes.Count} heavy UI alert throttles active.");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] VIF ConnectedAlerts perf patch failed: " + ex.Message);
            }
        }

        private static void InvalidateSnapshot()
        {
            trackedSnap = null;
            trackedFaction = null;
            trackedOriginTick = int.MinValue;
            trackedOriginFrame = int.MinValue;
            trackedMapsCount = -1;
            try { fCached?.SetValue(null, null); } catch { }
        }

        private static void PreBegin()
        {
            if (!UnityData.IsInMainThread || fCurrent.GetValue(null) != null)
                return;
            Game game = Current.Game;
            if (game == null) return;

            object snap = fCached.GetValue(null);
            if (snap == null) return;

            int nowTick = Find.TickManager?.TicksGame ?? -1;
            int nowFrame = Time.frameCount;
            int topo = getTopologyRevision();
            int mapsCount = Find.Maps?.Count ?? 0;
            Faction playerFac = Faction.OfPlayerSilentFail;

            if (!ReferenceEquals(snap, trackedSnap))
            {
                trackedSnap = snap;
                trackedFaction = playerFac;
                trackedOriginTick = (int)fSnapTick.GetValue(snap);
                trackedOriginFrame = nowFrame;
                trackedMapsCount = mapsCount;
            }

            if (ReferenceEquals(fSnapGame.GetValue(snap), game)
                && ReferenceEquals(trackedFaction, playerFac)
                && (int)fSnapTopology.GetValue(snap) == topo
                && mapsCount == trackedMapsCount
                && nowTick >= 0
                && Math.Abs(nowTick - trackedOriginTick) < SnapshotTtlTicks
                && Math.Abs(nowFrame - trackedOriginFrame) < PauseRefreshFrames)
            {
                fSnapFrame.SetValue(snap, nowFrame);
                fSnapTick.SetValue(snap, nowTick);
            }
            else
            {
                fCached.SetValue(null, null);
                trackedSnap = null;
            }
        }

        private static void PostBegin()
        {
            object snap = fCached.GetValue(null);
            if (snap != null && !ReferenceEquals(snap, trackedSnap))
            {
                trackedSnap = snap;
                trackedFaction = Faction.OfPlayerSilentFail;
                trackedOriginTick = Find.TickManager?.TicksGame ?? -1;
                trackedOriginFrame = Time.frameCount;
                trackedMapsCount = Find.Maps?.Count ?? 0;
            }
        }

        private static bool inDrawInfoPane;

        private static void PreDrawInfoPane()
        {
            inDrawInfoPane = true;
        }

        private static void FinDrawInfoPane()
        {
            inDrawInfoPane = false;
        }

        private static bool PreAlertRecalculate(Alert __instance)
        {
            // R1B-02 fix: always let hovered DrawInfoPane recalculate live so Alert_Boredom / Alert_NeedJoySources never NRE on stale cachedActive.
            if (inDrawInfoPane)
                return true;
            if (__instance == null || !throttledAlertTypes.Contains(__instance.GetType()))
                return true;
            Game game = Current.Game;
            if (game == null || Find.TickManager == null)
                return true;

            int nowFrame = Time.frameCount;
            float nowReal = Time.realtimeSinceStartup;
            bool paused = Find.TickManager.Paused;
            int topo = getTopologyRevision != null ? getTopologyRevision() : 0;
            int mapsCount = Find.Maps?.Count ?? 0;
            Faction playerFac = Faction.OfPlayerSilentFail;

            var stamp = alertStamps.GetOrCreateValue(__instance);
            bool ttlValid = paused
                ? Math.Abs(nowFrame - stamp.Frame) < PauseRefreshFrames
                : (nowReal >= stamp.RealTime && (nowReal - stamp.RealTime) < AlertTtlRealSeconds);
            if (ReferenceEquals(stamp.Game, game)
                && ReferenceEquals(stamp.PlayerFaction, playerFac)
                && stamp.Topology == topo
                && stamp.MapsCount == mapsCount
                && ttlValid)
            {
                return false;
            }

            stamp.Game = game;
            stamp.PlayerFaction = playerFac;
            stamp.Frame = nowFrame;
            stamp.RealTime = nowReal;
            stamp.Topology = topo;
            stamp.MapsCount = mapsCount;
            return true;
        }
    }

    // =========================================================================
    // 10. WeaponRequirement (ShunTheWitch.CVNmechanoidwarfarecore)
    //     Replaces AllEquipmentListForReading.ToList() allocation on every
    //     Pawn.Tick() (~131 ms / 10 s in live 1.7 trace) with zero-alloc reverse loop.
    // =========================================================================
    [MpCompatFor("ShunTheWitch.CVNmechanoidwarfarecore")]
    public class AuditWeaponRequirementPerf
    {
        private static Type compWeaponReqType;
        private static bool loggedFirstHit;

        public AuditWeaponRequirementPerf(ModContentPack mod)
        {
            try
            {
                compWeaponReqType = AccessTools.TypeByName("WeaponRequirement.CompWeaponRequirement");
                var patchType = AccessTools.TypeByName("WeaponRequirement.Pawn_EquipmentTracker_EquipmentTrackerTick_Patch");
                var mPost = patchType == null ? null : AccessTools.DeclaredMethod(patchType, "Postfix", new[] { typeof(Pawn_EquipmentTracker) });
                if (compWeaponReqType != null && mPost != null)
                {
                    MpCompat.harmony.Patch(mPost, prefix: new HarmonyMethod(typeof(AuditWeaponRequirementPerf), nameof(PreEquipmentTickPostfix)) { priority = Priority.First });
                    Log.Message("[MPCompat - FIELD1w TPS] WeaponRequirement EquipmentTrackerTick zero-alloc reverse loop active.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] WeaponRequirement perf hook failed: " + ex.Message);
            }
        }

        // Patched target is a static Postfix(Pawn_EquipmentTracker __instance); Harmony reserves __instance for
        // instance methods, so bind the static method's arg 0 via __0.
        private static bool PreEquipmentTickPostfix(Pawn_EquipmentTracker __0)
        {
            if (__0 == null) return true;
            if (!loggedFirstHit)
            {
                loggedFirstHit = true;
                Log.Message("[MPCompat - FIELD1w TPS] WeaponRequirement zero-alloc prefix verified non-null hit.");
            }
            var list = __0.AllEquipmentListForReading;
            if (list == null || list.Count == 0) return false;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (i >= list.Count) continue;
                var item = list[i];
                var comps = item?.AllComps;
                if (comps == null || comps.Count == 0) continue;
                for (int c = 0; c < comps.Count; c++)
                {
                    var comp = comps[c];
                    if (comp != null && compWeaponReqType.IsInstanceOfType(comp))
                    {
                        comp.CompTick();
                        break;
                    }
                }
            }
            return false;
        }
    }
}
