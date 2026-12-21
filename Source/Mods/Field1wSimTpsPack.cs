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
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// FIELD1w Core Engine SIM_TICK TPS Optimization Pack (100% deterministic / MP lockstep-safe).
    ///
    /// Targets verified directly against 4s live co-op trace (rw_live.speedscope.json) + Field 1.7 decomp:
    ///   1. Verse.ThingWithComps.RebuildCompsByType + GenTypes.IsSealedWithCache + Hospitality BedComponentTransfer (~60-65 ms)
    ///   2. Verse.Pawn_HealthTracker.HealthTick / HealthTickInterval _version-keyed Hediff[] snapshot (~155-160 ms)
    ///   3. RimWorld.WeatherManager.AmbientSoundsTick WorldCurrentMapPin ShowView/HideView fix (~39 ms)
    ///   4. Verse.FreezeManager.DoWaterFreezing canFreeze-first check (NEVER DoIceMelting) (~27 ms)
    ///   5. Verse.FleckManager.CreateFleck off-map / off-camera short-lived soundless fleck cull (~10-14 ms)
    ///   6. Multiplayer17 DoorTickRotation IsHashIntervalTick(60) + Building_Door.SpawnSetup (~11.3 ms)
    ///   7. RimWorld.ThoughtWorker_Pyrophobia.NearFire ThingsOfDef + FireFlamework union (~9.5 ms)
    ///   8. BM_WeaponSummon.Pawn_EquipmentTracker_EquipmentTrackerTick_Patch zero-alloc reverse loop (~8.4 ms)
    /// </summary>
    internal static class Field1wSimTpsPack
    {
        internal const string Tag = "[MPCompat - FIELD1w TPS] ";
        private static bool installed;

        private static Func<bool> pinActiveGetter;
        private static Func<Map> pinViewedMapGetter;
        private static Func<bool> pinShowView;
        private static Action pinHideView;

        private static Func<Map, object> vmfGetCachedVehicle;
        private static FieldInfo vmfVehicleField;

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            installed = true;

            BindWorldCurrentMapPin();
            BindVmfCachedVehicle();

            TryInstall("FastGetComp", () => Field1wFastGetComp.Install(harmony));
            TryInstall("HealthTickSnapshot", () => Field1wHealthTickSnapshot.Install(harmony));
            TryInstall("AmbientSoundsPin", () => Field1wAmbientSoundsPin.Install(harmony, pinShowView, pinHideView));
            TryInstall("WaterFreezing", () => Field1wWaterFreezing.Install(harmony));
            TryInstall("FleckCull", () => Field1wFleckCull.Install(harmony));
            TryInstall("DoorTickRotation", () => Field1wDoorTickRotation.Install(harmony));
            TryInstall("PyrophobiaNearFire", () => Field1wPyrophobiaNearFire.Install(harmony));
            TryInstall("BMWeaponSummon", () => Field1wBmWeaponSummon.Install(harmony));
        }

        private static void TryInstall(string name, Action install)
        {
            try { install(); }
            catch (Exception ex) { Log.Error($"{Tag}{name} install failed: {ex}"); }
        }

        private static void BindWorldCurrentMapPin()
        {
            try
            {
                Type pinType = AccessTools.TypeByName("Multiplayer.Client.AsyncTime.WorldCurrentMapPin");
                if (pinType == null) return;

                MethodInfo mActive = AccessTools.PropertyGetter(pinType, "Active");
                MethodInfo mViewed = AccessTools.PropertyGetter(pinType, "ViewedMap");
                MethodInfo mShow = AccessTools.DeclaredMethod(pinType, "ShowView", Type.EmptyTypes);
                MethodInfo mHide = AccessTools.DeclaredMethod(pinType, "HideView", Type.EmptyTypes);

                if (mActive != null) pinActiveGetter = AccessTools.MethodDelegate<Func<bool>>(mActive);
                if (mViewed != null) pinViewedMapGetter = AccessTools.MethodDelegate<Func<Map>>(mViewed);
                if (mShow != null) pinShowView = AccessTools.MethodDelegate<Func<bool>>(mShow);
                if (mHide != null) pinHideView = AccessTools.MethodDelegate<Action>(mHide);
            }
            catch (Exception ex)
            {
                Log.Warning($"{Tag}WorldCurrentMapPin bind warning: {ex.Message}");
            }
        }

        private static void BindVmfCachedVehicle()
        {
            try
            {
                Type parentsType = AccessTools.TypeByName("VehicleMapFramework.VehicleMapParentsComponent");
                MethodInfo mGet = parentsType == null ? null : AccessTools.DeclaredMethod(parentsType, "GetCachedVehicle", new[] { typeof(Map) });
                if (mGet == null) return;
                vmfVehicleField = AccessTools.Field(mGet.ReturnType, "vehicle");
                if (vmfVehicleField == null) return;
                vmfGetCachedVehicle = AccessTools.MethodDelegate<Func<Map, object>>(mGet);
            }
            catch (Exception ex)
            {
                Log.Warning($"{Tag}VMF GetCachedVehicle bind warning: {ex.Message}");
            }
        }

        // R1A-03 fix: allow flecks/footsteps on vehicle maps whose parent vehicle is spawned on the viewed base map.
        // Uses VehicleMapParentsComponent.GetCachedVehicle (never IsNonFocusedVehicleMapOf, which reads CurrentMap).
        internal static bool IsVehicleMapOnViewedBase(Map map, Map viewed)
        {
            if (map == null || viewed == null || vmfGetCachedVehicle == null || vmfVehicleField == null)
                return false;
            object mpv = vmfGetCachedVehicle(map);
            if (mpv == null) return false;
            return vmfVehicleField.GetValue(mpv) is Thing vehicle && vehicle.Spawned && vehicle.Map == viewed;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Map GetViewedMap()
        {
            if (pinActiveGetter != null && pinViewedMapGetter != null && pinActiveGetter())
                return pinViewedMapGetter();
            return Find.CurrentMap;
        }
    }

    // -------------------------------------------------------------------------
    // 1. ThingWithComps ancestor-indexed GetComp<T>() (~60-65 ms saved)
    // -------------------------------------------------------------------------
    internal static class Field1wFastGetComp
    {
        private static readonly Dictionary<Type, ThingComp[]> EmptyCompsByType = new Dictionary<Type, ThingComp[]>(0);
        private static readonly ConcurrentDictionary<Type, Type[]> AncestorChainCache = new ConcurrentDictionary<Type, Type[]>();
        private static readonly Type ThingCompType = typeof(ThingComp);

        private static readonly AccessTools.FieldRef<ThingWithComps, List<ThingComp>> CompsRef =
            AccessTools.FieldRefAccess<ThingWithComps, List<ThingComp>>("comps");
        private static readonly AccessTools.FieldRef<ThingWithComps, Dictionary<Type, ThingComp[]>> CompsByTypeRef =
            AccessTools.FieldRefAccess<ThingWithComps, Dictionary<Type, ThingComp[]>>("compsByType");
        private static readonly AccessTools.FieldRef<ThingWithComps, int> CompsByTypeCountRef =
            AccessTools.FieldRefAccess<ThingWithComps, int>("compsByTypeCount");
        private static readonly AccessTools.FieldRef<ThingWithComps, ThingComp> CompsByTypeLastRef =
            AccessTools.FieldRefAccess<ThingWithComps, ThingComp>("compsByTypeLast");

        internal static void Install(Harmony harmony)
        {
            MethodInfo mRebuild = AccessTools.DeclaredMethod(typeof(ThingWithComps), "RebuildCompsByType", Type.EmptyTypes);
            MethodInfo mIsSealed = AccessTools.DeclaredMethod(typeof(GenTypes), "IsSealedWithCache", new[] { typeof(Type) });
            if (mRebuild == null || mIsSealed == null)
            {
                Log.Warning(Field1wSimTpsPack.Tag + "FastGetComp skipped: target method missing.");
                return;
            }

            harmony.Patch(mRebuild, prefix: new HarmonyMethod(typeof(Field1wFastGetComp), nameof(RebuildCompsByTypePrefix)) { priority = Priority.First });
            harmony.Patch(mIsSealed, transpiler: new HarmonyMethod(typeof(Field1wFastGetComp), nameof(IsSealedWithCacheTranspiler)) { priority = Priority.Last });

            MethodInfo mHospRefresh = AccessTools.DeclaredMethod("Hospitality.Utilities.BedComponentTransfer:RefreshComponentCache", new[] { typeof(ThingWithComps) });
            if (mHospRefresh != null)
            {
                harmony.Patch(mHospRefresh, prefix: new HarmonyMethod(typeof(Field1wFastGetComp), nameof(HospitalityRefreshPrefix)) { priority = Priority.First });
            }

            Log.Message($"{Field1wSimTpsPack.Tag}FastGetComp active (ancestor-indexed compsByType, Hospitality hook={mHospRefresh != null}).");
        }

        private static Type[] GetAncestorChain(Type leaf)
        {
            if (AncestorChainCache.TryGetValue(leaf, out Type[] cached))
                return cached;

            var list = new List<Type>(4);
            for (Type t = leaf; t != null && t != typeof(object); t = t.BaseType)
            {
                list.Add(t);
                if (t == ThingCompType)
                    break;
            }
            Type[] arr = list.ToArray();
            AncestorChainCache.TryAdd(leaf, arr);
            return arr;
        }

        private static bool RebuildCompsByTypePrefix(ThingWithComps __instance)
        {
            RebuildCore(__instance);
            return false;
        }

        private static bool HospitalityRefreshPrefix(ThingWithComps thing)
        {
            if (thing != null)
                RebuildCore(thing);
            return false;
        }

        private static void RebuildCore(ThingWithComps thing)
        {
            List<ThingComp> comps = CompsRef(thing);
            if (comps == null)
            {
                CompsByTypeRef(thing) = null;
                CompsByTypeCountRef(thing) = 0;
                CompsByTypeLastRef(thing) = null;
                return;
            }

            int count = comps.Count;
            if (count < 3)
            {
                // Non-null sentinel with count = -1 guarantees rebuild if a 3rd comp is ever added dynamically.
                CompsByTypeRef(thing) = EmptyCompsByType;
                CompsByTypeCountRef(thing) = -1;
                CompsByTypeLastRef(thing) = null;
                return;
            }

            // Two-pass build: Pass 1 indexes exact leaf types first (matching vanilla compsByType priority so an earlier
            // subtype SubA : Base never shadows a later exact Base comp); Pass 2 fills ancestor chain entries via TryAdd.
            var dict = new Dictionary<Type, ThingComp[]>(count * 2);
            for (int i = 0; i < count; i++)
            {
                ThingComp comp = comps[i];
                if (comp == null) continue;
                Type leaf = comp.GetType();
                if (!dict.ContainsKey(leaf))
                    dict.Add(leaf, new ThingComp[1] { comp });
            }
            for (int i = 0; i < count; i++)
            {
                ThingComp comp = comps[i];
                if (comp == null) continue;

                Type[] chain = GetAncestorChain(comp.GetType());
                for (int j = 1; j < chain.Length; j++)
                {
                    Type t = chain[j];
                    if (!dict.ContainsKey(t))
                        dict.Add(t, new ThingComp[1] { comp });
                }
            }

            CompsByTypeRef(thing) = dict;
            CompsByTypeCountRef(thing) = count;
            CompsByTypeLastRef(thing) = comps[count - 1];
        }

        private static bool IsSealedOrThingComp(Type type)
        {
            if (type == null) return false;
            return type.IsSealed || ThingCompType.IsAssignableFrom(type);
        }

        private static IEnumerable<CodeInstruction> IsSealedWithCacheTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            // Runs at Priority.Last (after SeaWaylithCompat.SealedCacheFix) without removing its transpiler entry.
            // Passes SealedCacheFix's 10-type self-test (none derive from ThingComp).
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Field1wFastGetComp), nameof(IsSealedOrThingComp)));
            yield return new CodeInstruction(OpCodes.Ret);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Pawn_HealthTracker.HealthTick / HealthTickInterval _version snapshot (~155-160 ms saved)
    // -------------------------------------------------------------------------
    internal static class Field1wHealthTickSnapshot
    {
        private sealed class SnapshotEntry
        {
            public int Version = int.MinValue;
            public Hediff[] Snapshot = Array.Empty<Hediff>();
        }

        private static readonly ConditionalWeakTable<List<Hediff>, SnapshotEntry> Cache = new ConditionalWeakTable<List<Hediff>, SnapshotEntry>();
        private static Func<List<Hediff>, int> getListVersion;
        private static HashSet<Hediff> vanillaTmpRemovedHediffs;
        private static AccessTools.FieldRef<Pawn_HealthTracker, Pawn> pawnFieldRef;
        private static bool patchedTick;
        private static bool patchedInterval;

        internal static void Install(Harmony harmony)
        {
            getListVersion = MakeListVersionGetter();
            FieldInfo fRemoved = AccessTools.DeclaredField(typeof(Pawn_HealthTracker), "tmpRemovedHediffs");
            vanillaTmpRemovedHediffs = fRemoved?.GetValue(null) as HashSet<Hediff>;
            pawnFieldRef = AccessTools.FieldRefAccess<Pawn_HealthTracker, Pawn>("pawn");

            if (getListVersion == null || vanillaTmpRemovedHediffs == null || pawnFieldRef == null)
            {
                Log.Warning(Field1wSimTpsPack.Tag + "HealthTickSnapshot skipped: missing List._version, tmpRemovedHediffs, or pawn field.");
                return;
            }

            MethodInfo mHealthTick = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), "HealthTick", Type.EmptyTypes);
            MethodInfo mHealthTickInt = AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), "HealthTickInterval", new[] { typeof(int) });
            if (mHealthTick != null)
                harmony.Patch(mHealthTick, transpiler: new HarmonyMethod(typeof(Field1wHealthTickSnapshot), nameof(HealthTickTranspiler)));
            if (mHealthTickInt != null)
                harmony.Patch(mHealthTickInt, transpiler: new HarmonyMethod(typeof(Field1wHealthTickSnapshot), nameof(HealthTickIntervalTranspiler)));

            Log.Message($"{Field1wSimTpsPack.Tag}HealthTickSnapshot active (HealthTick={patchedTick}, HealthTickInterval={patchedInterval}).");
        }

        private static Func<List<Hediff>, int> MakeListVersionGetter()
        {
            FieldInfo field = typeof(List<Hediff>).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null || field.FieldType != typeof(int)) return null;
            var dm = new DynamicMethod("FastGet_HediffList_version", typeof(int), new[] { typeof(List<Hediff>) }, typeof(Field1wHealthTickSnapshot), skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<List<Hediff>, int>)dm.CreateDelegate(typeof(Func<List<Hediff>, int>));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Hediff[] GetOrBuildSnapshot(List<Hediff> hediffs, out int startVer)
        {
            startVer = getListVersion(hediffs);
            int count = hediffs.Count;
            if (count == 0)
            {
                if (Cache.TryGetValue(hediffs, out SnapshotEntry existing) && existing.Snapshot.Length != 0)
                {
                    existing.Snapshot = Array.Empty<Hediff>();
                    existing.Version = startVer;
                }
                return Array.Empty<Hediff>();
            }

            SnapshotEntry entry = Cache.GetOrCreateValue(hediffs);

            if (entry.Version != startVer || entry.Snapshot.Length != count)
            {
                var snap = new Hediff[count];
                hediffs.CopyTo(snap, 0);
                entry.Snapshot = snap;
                entry.Version = startVer;
            }
            return entry.Snapshot;
        }

        public static bool TickHediffsSnapshot(Pawn_HealthTracker tracker)
        {
            List<Hediff> hediffs = tracker.hediffSet.hediffs;
            Hediff[] snap = GetOrBuildSnapshot(hediffs, out _);
            if (snap.Length == 0)
                return false;

            HashSet<Hediff> removed = vanillaTmpRemovedHediffs;
            if (removed.Count > 0)
                removed.Clear();

            for (int i = 0; i < snap.Length; i++)
            {
                Hediff h = snap[i];
                if (removed.Count > 0 && removed.Contains(h))
                    continue;
                try
                {
                    h.Tick();
                    h.PostTick();
                }
                catch (Exception ex)
                {
                    Log.Error($"Exception ticking hediff {h.ToStringSafe()} for pawn {pawnFieldRef(tracker).ToStringSafe()}. Removing hediff... Exception: {ex}");
                    try { tracker.RemoveHediff(h); }
                    catch (Exception ex2) { Log.Error($"Error while removing hediff: {ex2}"); }
                }
                if (tracker.Dead)
                    return true;
            }
            return false;
        }

        public static bool TickHediffsIntervalSnapshot(Pawn_HealthTracker tracker, int delta)
        {
            List<Hediff> hediffs = tracker.hediffSet.hediffs;
            Hediff[] snap = GetOrBuildSnapshot(hediffs, out _);
            if (snap.Length == 0)
                return false;

            HashSet<Hediff> removed = vanillaTmpRemovedHediffs;
            if (removed.Count > 0)
                removed.Clear();

            for (int i = 0; i < snap.Length; i++)
            {
                Hediff h = snap[i];
                if (removed.Count > 0 && removed.Contains(h))
                    continue;
                try
                {
                    h.TickInterval(delta);
                    h.PostTickInterval(delta);
                }
                catch (Exception ex)
                {
                    Log.Error($"Exception interval ticking hediff {h.ToStringSafe()} for pawn {pawnFieldRef(tracker).ToStringSafe()}. Removing hediff... Exception: {ex}");
                    try { tracker.RemoveHediff(h); }
                    catch (Exception ex2) { Log.Error($"Error while removing hediff: {ex2}"); }
                }
                if (tracker.Dead)
                    return true;
            }
            return false;
        }

        private static IEnumerable<CodeInstruction> HealthTickTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator il) =>
            ReplaceSnapshotLoop(instructions, il, isInterval: false);

        private static IEnumerable<CodeInstruction> HealthTickIntervalTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator il) =>
            ReplaceSnapshotLoop(instructions, il, isInterval: true);

        private static IEnumerable<CodeInstruction> ReplaceSnapshotLoop(IEnumerable<CodeInstruction> instructions, ILGenerator il, bool isInterval)
        {
            var codes = instructions.ToList();
            FieldInfo fTmpRemoved = AccessTools.DeclaredField(typeof(Pawn_HealthTracker), "tmpRemovedHediffs");
            MethodInfo mGetShouldRemove = AccessTools.PropertyGetter(typeof(Hediff), nameof(Hediff.ShouldRemove));
            FieldInfo fHediffSet = AccessTools.DeclaredField(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.hediffSet));

            int startIdx = codes.FindIndex(c => c.opcode == OpCodes.Ldsfld && Equals(c.operand, fTmpRemoved));
            int shouldRemoveIdx = codes.FindIndex(c => c.Calls(mGetShouldRemove));
            int endIdx = -1;
            if (startIdx >= 0 && shouldRemoveIdx > startIdx)
            {
                // Walk backward from ShouldRemove to the first `ldarg.0; ldfld hediffSet` right after the foreach endfinally.
                for (int i = shouldRemoveIdx - 1; i >= startIdx + 1; i--)
                {
                    if (codes[i].opcode == OpCodes.Ldfld && Equals(codes[i].operand, fHediffSet) && codes[i - 1].opcode == OpCodes.Ldarg_0)
                    {
                        endIdx = i - 1;
                    }
                    if (codes[i].opcode == OpCodes.Endfinally)
                        break;
                }
            }

            if (startIdx < 0 || endIdx <= startIdx)
            {
                Log.Error($"{Field1wSimTpsPack.Tag}HealthTickSnapshot anchor mismatch (isInterval={isInterval}, start={startIdx}, end={endIdx}) — falling back to vanilla.");
                return codes;
            }

            // Fail-closed safety check: no instruction outside [startIdx..endIdx-1] may branch into (startIdx+1..endIdx-1),
            // and exception blocks inside [startIdx..endIdx-1] must be strictly balanced.
            int blockDepth = 0;
            for (int i = startIdx; i < endIdx; i++)
            {
                foreach (var blk in codes[i].blocks)
                {
                    if (blk.blockType == ExceptionBlockType.BeginExceptionBlock) blockDepth++;
                    else if (blk.blockType == ExceptionBlockType.EndExceptionBlock) blockDepth--;
                    if (blockDepth < 0)
                    {
                        Log.Error($"{Field1wSimTpsPack.Tag}HealthTickSnapshot unbalanced exception block (isInterval={isInterval}, at IL idx {i}) — falling back to vanilla.");
                        return codes;
                    }
                }
            }
            if (blockDepth != 0)
            {
                Log.Error($"{Field1wSimTpsPack.Tag}HealthTickSnapshot unclosed exception block (isInterval={isInterval}, depth={blockDepth}) — falling back to vanilla.");
                return codes;
            }
            var interiorLabels = new HashSet<Label>();
            for (int i = startIdx + 1; i < endIdx; i++)
            {
                foreach (Label lbl in codes[i].labels)
                    interiorLabels.Add(lbl);
            }
            for (int i = 0; i < codes.Count; i++)
            {
                if (i >= startIdx && i < endIdx) continue;
                if (codes[i].operand is Label target && interiorLabels.Contains(target))
                {
                    Log.Error($"{Field1wSimTpsPack.Tag}HealthTickSnapshot external jump into removed loop (isInterval={isInterval}, at IL idx {i}) — falling back to vanilla.");
                    return codes;
                }
                if (codes[i].operand is Label[] targets)
                {
                    for (int t = 0; t < targets.Length; t++)
                    {
                        if (interiorLabels.Contains(targets[t]))
                        {
                            Log.Error($"{Field1wSimTpsPack.Tag}HealthTickSnapshot switch jump into removed loop (isInterval={isInterval}, at IL idx {i}) — falling back to vanilla.");
                            return codes;
                        }
                    }
                }
            }

            Label continueLabel = il.DefineLabel();
            codes[endIdx].labels.Add(continueLabel);

            var replacement = new List<CodeInstruction>(5);
            var ldThis = new CodeInstruction(OpCodes.Ldarg_0);
            ldThis.labels.AddRange(codes[startIdx].labels);
            ldThis.blocks.AddRange(codes[startIdx].blocks);
            replacement.Add(ldThis);
            if (isInterval)
                replacement.Add(new CodeInstruction(OpCodes.Ldarg_1));
            replacement.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Field1wHealthTickSnapshot),
                isInterval ? nameof(TickHediffsIntervalSnapshot) : nameof(TickHediffsSnapshot))));
            replacement.Add(new CodeInstruction(OpCodes.Brfalse, continueLabel));
            replacement.Add(new CodeInstruction(OpCodes.Ret));

            var result = new List<CodeInstruction>(codes.Count - (endIdx - startIdx) + replacement.Count);
            for (int i = 0; i < startIdx; i++) result.Add(codes[i]);
            result.AddRange(replacement);
            for (int i = endIdx; i < codes.Count; i++) result.Add(codes[i]);

            if (isInterval) patchedInterval = true;
            else patchedTick = true;
            return result;
        }
    }

    // -------------------------------------------------------------------------
    // 3. WeatherManager.AmbientSoundsTick WorldCurrentMapPin fix (~39 ms saved)
    // -------------------------------------------------------------------------
    internal static class Field1wAmbientSoundsPin
    {
        private static Func<bool> showView;
        private static Action hideView;

        internal static void Install(Harmony harmony, Func<bool> show, Action hide)
        {
            if (show == null || hide == null)
            {
                Log.Warning(Field1wSimTpsPack.Tag + "AmbientSoundsPin skipped: WorldCurrentMapPin ShowView/HideView unavailable.");
                return;
            }
            MethodInfo target = AccessTools.DeclaredMethod(typeof(WeatherManager), "AmbientSoundsTick", Type.EmptyTypes);
            if (target == null) return;

            showView = show;
            hideView = hide;
            harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(Field1wAmbientSoundsPin), nameof(Prefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(Field1wAmbientSoundsPin), nameof(Finalizer)) { priority = Priority.Last });
            Log.Message(Field1wSimTpsPack.Tag + "AmbientSoundsPin active (unpins non-viewed map Find.CurrentMap in WeatherManager.AmbientSoundsTick).");
        }

        private static void Prefix(out bool __state)
        {
            __state = showView();
        }

        private static void Finalizer(bool __state)
        {
            if (__state) hideView();
        }
    }

    // -------------------------------------------------------------------------
    // 4. FreezeManager.DoWaterFreezing canFreeze-first early exit (~27 ms saved)
    //    NEVER applied to DoIceMelting (which calls Rand.Chance + melts radius 2.9f around non-ice cells!).
    // -------------------------------------------------------------------------
    internal static class Field1wWaterFreezing
    {
        private static readonly AccessTools.FieldRef<FreezeManager, Map> FreezeMapRef =
            AccessTools.FieldRefAccess<FreezeManager, Map>("map");

        internal static void Install(Harmony harmony)
        {
            MethodInfo target = AccessTools.DeclaredMethod(typeof(FreezeManager), "DoWaterFreezing", new[] { typeof(IntVec3) });
            if (target == null) return;

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(Field1wWaterFreezing), nameof(Prefix)) { priority = Priority.First });
            Log.Message(Field1wSimTpsPack.Tag + "FreezeManager.DoWaterFreezing canFreeze-first prefix active.");
        }

        private static bool Prefix(FreezeManager __instance, IntVec3 c)
        {
            Map map = FreezeMapRef(__instance);
            return map != null && map.terrainGrid.TerrainAt(c).canFreeze;
        }
    }

    // -------------------------------------------------------------------------
    // 5. FleckManager.CreateFleck off-map / off-camera short-lived cull (~10-14 ms saved)
    // -------------------------------------------------------------------------
    internal static class Field1wFleckCull
    {
        internal static void Install(Harmony harmony)
        {
            MethodInfo target = AccessTools.DeclaredMethod(typeof(FleckManager), nameof(FleckManager.CreateFleck), new[] { typeof(FleckCreationData) });
            if (target == null) return;

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(Field1wFleckCull), nameof(Prefix)) { priority = Priority.First });
            Log.Message(Field1wSimTpsPack.Tag + "FleckManager.CreateFleck off-map/off-camera cull active.");
        }

        private static bool Prefix(FleckManager __instance, ref FleckCreationData fleckData)
        {
            Map map = __instance?.parent;
            if (map == null || fleckData.def == null)
                return true;
            if (fleckData.def == FleckDefOf.FeedbackGoto || fleckData.def.drawOffscreen
                || fleckData.def.Lifetime > 15f || (fleckData.solidTimeOverride.HasValue && fleckData.solidTimeOverride.Value > 15f))
                return true;

            if (WorldRendererUtility.WorldSelected)
                return false;

            Map viewed = Field1wSimTpsPack.GetViewedMap();
            if (map != viewed)
                return Field1wSimTpsPack.IsVehicleMapOnViewedBase(map, viewed);

            if (fleckData.def.landSound.NullOrUndefined())
            {
                CameraDriver cam = Find.CameraDriver;
                if (cam != null)
                {
                    CellRect rect = cam.CurrentViewRect.ExpandedBy(12);
                    if (!rect.Contains(new IntVec3(fleckData.spawnPosition)))
                        return false;
                }
            }
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 6. MP17 DoorTickRotation IsHashIntervalTick(60) + Building_Door.SpawnSetup (~11.3 ms saved)
    // -------------------------------------------------------------------------
    internal static class Field1wDoorTickRotation
    {
        internal static void Install(Harmony harmony)
        {
            MethodInfo mDoorTickPostfix = AccessTools.DeclaredMethod("Multiplayer.Client.Patches.DoorTickRotation:Postfix", new[] { typeof(Building_Door) });
            if (mDoorTickPostfix == null)
            {
                Log.Warning(Field1wSimTpsPack.Tag + "DoorTickRotation skipped: MP17 DoorTickRotation.Postfix not found.");
                return;
            }

            harmony.Patch(mDoorTickPostfix, prefix: new HarmonyMethod(typeof(Field1wDoorTickRotation), nameof(PreDoorTickRotation)) { priority = Priority.First });

            MethodInfo mSpawnSetup = AccessTools.DeclaredMethod(typeof(Building_Door), nameof(Building_Door.SpawnSetup), new[] { typeof(Map), typeof(bool) });
            if (mSpawnSetup != null)
                harmony.Patch(mSpawnSetup, postfix: new HarmonyMethod(typeof(Field1wDoorTickRotation), nameof(PostDoorSpawnSetup)));

            Log.Message(Field1wSimTpsPack.Tag + "DoorTickRotation throttled to deterministic IsHashIntervalTick(60) + SpawnSetup.");
        }

        private static bool PreDoorTickRotation(Building_Door __0)
        {
            return __0 != null && __0.Spawned && __0.def.size == IntVec2.One && __0.IsHashIntervalTick(60);
        }

        private static void PostDoorSpawnSetup(Building_Door __instance, bool respawningAfterLoad)
        {
            // R1A-05 fix: preserve loaded rotation on 1x1 doors while neighbouring walls may not have respawned yet.
            if (respawningAfterLoad || !MP.IsInMultiplayer || __instance == null || !__instance.Spawned || __instance.def.size != IntVec2.One || __instance.Map == null)
                return;
            Rot4 rot = DoorUtility.DoorRotationAt(__instance.Position, __instance.Map, __instance.def.building.preferConnectingToFences);
            if (__instance.Rotation != rot)
                __instance.Rotation = rot;
        }
    }

    // -------------------------------------------------------------------------
    // 7. ThoughtWorker_Pyrophobia.NearFire ThingsOfDef + FireFlamework union (~9.5 ms saved)
    // -------------------------------------------------------------------------
    internal static class Field1wPyrophobiaNearFire
    {
        private static ThingDef[] allStaticFireDefs;

        internal static void Install(Harmony harmony)
        {
            MethodInfo target = AccessTools.DeclaredMethod(typeof(ThoughtWorker_Pyrophobia), nameof(ThoughtWorker_Pyrophobia.NearFire), new[] { typeof(Pawn) });
            if (target == null) return;

            harmony.Patch(target, prefix: new HarmonyMethod(typeof(Field1wPyrophobiaNearFire), nameof(Prefix)) { priority = Priority.First });
            Log.Message(Field1wSimTpsPack.Tag + "ThoughtWorker_Pyrophobia.NearFire ThingsOfDef fast-path active.");
        }

        private static ThingDef[] GetAllStaticFireDefs()
        {
            if (allStaticFireDefs != null) return allStaticFireDefs;

            var set = new HashSet<ThingDef>();
            if (ThingDefOf.Fire != null) set.Add(ThingDefOf.Fire);
            List<ThingDef> defs = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < defs.Count; i++)
            {
                ThingDef d = defs[i];
                if (d?.thingClass != null && typeof(Fire).IsAssignableFrom(d.thingClass))
                    set.Add(d);
            }

            // Include FireFlamework.FF_Core.AllModFireThings if loaded (3654547350)
            FieldInfo fModFires = AccessTools.Field("FireFlamework.FF_Core:AllModFireThings");
            if (fModFires?.GetValue(null) is IEnumerable<ThingDef> modFires)
            {
                foreach (ThingDef md in modFires)
                    if (md != null) set.Add(md);
            }

            allStaticFireDefs = set.ToArray();
            return allStaticFireDefs;
        }

        private static bool Prefix(Pawn pawn, ref bool __result)
        {
            Map mapHeld = pawn?.MapHeld;
            if (mapHeld == null) { __result = false; return false; }

            ThingDef[] fireDefs = GetAllStaticFireDefs();
            ListerThings lister = mapHeld.listerThings;
            int totalFires = 0;
            for (int d = 0; d < fireDefs.Length; d++)
                totalFires += lister.ThingsOfDef(fireDefs[d]).Count;

            if (totalFires == 0)
            {
                __result = false;
                return false;
            }

            IntVec3 posHeld = pawn.PositionHeld;
            IntVec3 origin = pawn.Position;

            if (totalFires <= 400)
            {
                for (int d = 0; d < fireDefs.Length; d++)
                {
                    List<Thing> list = lister.ThingsOfDef(fireDefs[d]);
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] is not AttachableThing { parent: null } fire)
                            continue;
                        IntVec3 cell = fire.Position;
                        int dx = cell.x - origin.x;
                        int dz = cell.z - origin.z;
                        if (dx * dx + dz * dz > 396) // 19.9f^2 = 396.01 exact GenRadial parity
                            continue;
                        if (cell.InBounds(mapHeld) && !cell.Fogged(mapHeld) &&
                            GenSight.LineOfSight(posHeld, cell, mapHeld, skipFirstCell: true))
                        {
                            __result = true;
                            return false;
                        }
                    }
                }
                __result = false;
                return false;
            }

            // Wildfire fallback (>400 fires): radial scan checking ContainsStaticFire BEFORE LineOfSight
            int num = GenRadial.NumCellsInRadius(19.9f);
            for (int i = 0; i < num; i++)
            {
                IntVec3 cell = origin + GenRadial.RadialPattern[i];
                if (cell.InBounds(mapHeld) && !cell.Fogged(mapHeld) &&
                    cell.ContainsStaticFire(mapHeld) &&
                    GenSight.LineOfSight(posHeld, cell, mapHeld, skipFirstCell: true))
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 8. BM_WeaponSummon.Pawn_EquipmentTracker_EquipmentTrackerTick_Patch zero-alloc (~8.4 ms saved)
    // -------------------------------------------------------------------------
    internal static class Field1wBmWeaponSummon
    {
        private static Type compSummonedType;
        private static Type compPropsSummonedType;
        private static HashSet<ThingDef> summonedDefs;

        internal static void Install(Harmony harmony)
        {
            Type patchType = AccessTools.TypeByName("BM_WeaponSummon.Pawn_EquipmentTracker_EquipmentTrackerTick_Patch");
            compSummonedType = AccessTools.TypeByName("BM_WeaponSummon.CompSummonedWeapon");
            compPropsSummonedType = AccessTools.TypeByName("BM_WeaponSummon.CompProperties_SummonedWeapon");
            if (patchType == null || compSummonedType == null || compPropsSummonedType == null)
                return;

            MethodInfo mPostfix = AccessTools.DeclaredMethod(patchType, "Postfix", new[] { typeof(Pawn_EquipmentTracker) });
            if (mPostfix == null) return;

            harmony.Patch(mPostfix, prefix: new HarmonyMethod(typeof(Field1wBmWeaponSummon), nameof(Prefix)) { priority = Priority.First });
            Log.Message(Field1wSimTpsPack.Tag + "BM_WeaponSummon EquipmentTrackerTick zero-alloc reverse loop active.");
        }

        private static void InitDefs()
        {
            var set = new HashSet<ThingDef>();
            List<ThingDef> all = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                List<CompProperties> cps = all[i]?.comps;
                if (cps == null) continue;
                for (int j = 0; j < cps.Count; j++)
                {
                    CompProperties cp = cps[j];
                    if (cp != null && (cp.compClass == compSummonedType || compPropsSummonedType.IsInstanceOfType(cp)))
                    {
                        set.Add(all[i]);
                        break;
                    }
                }
            }
            summonedDefs = set;
        }

        private static bool Prefix(Pawn_EquipmentTracker __0)
        {
            List<ThingWithComps> list = __0?.AllEquipmentListForReading;
            if (list == null || list.Count == 0)
                return false;

            if (summonedDefs == null) InitDefs();
            if (summonedDefs.Count == 0)
                return false;

            // Reverse loop is safe against CompSummonedWeapon.CompTick calling parent.Destroy() + AddEquipment(replacement) at tail.
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (i >= list.Count) continue;
                ThingWithComps eq = list[i];
                if (eq != null && summonedDefs.Contains(eq.def))
                {
                    List<ThingComp> comps = eq.AllComps;
                    for (int c = 0; c < comps.Count; c++)
                    {
                        if (compSummonedType.IsInstanceOfType(comps[c]))
                        {
                            comps[c].CompTick();
                            break;
                        }
                    }
                }
            }
            return false;
        }
    }
}
