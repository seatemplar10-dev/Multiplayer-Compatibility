using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Wave 1 Platform Determinism fixes (RimWorld 1.7 / .NET 10 CoreCLR + VehicleFramework + Graphic.MatSingle).
    ///
    /// 1. CoreCLR Def.ResolveDefNameHash() + Def hash self-check:
    ///    WaylithClr.MonoStringHashCode is enabled in RimWorld.runtimeconfig.json on 1.7.5028, making string.GetHashCode()
    ///    stable on Waylith, while patching ResolveDefNameHash() to GenText.StableStringHash + post-load zero-hash repair +
    ///    taranchuk_nomadcrafting.CloneRecipe guarantees deterministic defNameHash across runtimes and repairs zero-hash defs.
    /// 2. MP-only Graphic_{Random,Cluster,Flicker}.get_MatSingle RNG isolation (Desync-10 universal fix, zero SP overhead).
    /// 3. Explicit defName.GetHashCode() (emitted as callvirt Object::GetHashCode()) RNG seeds in MIM40k Asuryani Path &amp;
    ///    BetterTradersGuild -> GenText.StableStringHash.
    /// 4. VehicleFramework VehicleDrawTracker.get_DrawPos (deterministic TweenedPosRoot + Altitude outside MP.InInterface)
    ///    + Vehicles.World.CrashSite.ReinforcementsArrived Find.CurrentMap -> Map.
    /// 5. Shared isolated-RNG helpers for transpiling visual-only Rand/MakeThing calls inside mixed sim/visual methods.
    /// </summary>
    internal static class Wave1PlatformDeterminism
    {
        private const string Tag = "[MPCompat - Wave1Platform] ";
        private static bool earlyInstalled;
        private static bool mpEngineInstalled;
        private static int visualSeedCounter;

        private static readonly MethodInfo ObjectGetHashCodeM = AccessTools.Method(typeof(object), nameof(object.GetHashCode), Type.EmptyTypes);
        private static readonly MethodInfo StringGetHashCodeM = AccessTools.Method(typeof(string), nameof(string.GetHashCode), Type.EmptyTypes);
        private static readonly MethodInfo SafeStableHashM = AccessTools.Method(typeof(Wave1PlatformDeterminism), nameof(SafeStableHash), new[] { typeof(object) });
        private static readonly MethodInfo RandRangeFloatM = AccessTools.Method(typeof(Rand), nameof(Rand.Range), new[] { typeof(float), typeof(float) });
        private static readonly MethodInfo RandRangeIntM = AccessTools.Method(typeof(Rand), nameof(Rand.Range), new[] { typeof(int), typeof(int) });
        private static readonly MethodInfo FloatRangeRandomInRangeM = AccessTools.PropertyGetter(typeof(FloatRange), nameof(FloatRange.RandomInRange));
        private static readonly MethodInfo ThingMakerMakeThingM = AccessTools.Method(typeof(ThingMaker), nameof(ThingMaker.MakeThing), new[] { typeof(ThingDef), typeof(ThingDef) });

        internal static void InstallEarly(Harmony harmony)
        {
            if (earlyInstalled) return;
            earlyInstalled = true;
            try
            {
                var resolveM = AccessTools.DeclaredMethod(typeof(Def), nameof(Def.ResolveDefNameHash));
                if (resolveM != null)
                {
                    harmony.Patch(resolveM, prefix: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(PreResolveDefNameHash)) { priority = Priority.First });
                    Log.Message(Tag + "Installed deterministic Verse.Def.ResolveDefNameHash (GenText.StableStringHash) before XML load.");
                }
                else
                {
                    Log.Error(Tag + "Verse.Def.ResolveDefNameHash not found!");
                }

                // Fix taranchuk_nomadcrafting (Coventech 3047564391) CloneRecipe leaving stale parent defNameHash
                // on CVN_* Biotech mech RecipeDefs before inserting them into resurrectionRecipes / gestationRecipes HashSets.
                var nomadT = AccessTools.TypeByName("taranchuk_nomadcrafting.GenerateImpliedDefs_PreResolve_Patch");
                var cloneM = nomadT == null ? null : AccessTools.DeclaredMethod(nomadT, "CloneRecipe", new[] { typeof(RecipeDef) });
                if (cloneM != null)
                {
                    harmony.Patch(cloneM, postfix: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(PostNomadCloneRecipe)));
                    Log.Message(Tag + "Patched taranchuk_nomadcrafting.CloneRecipe to recompute deterministic defNameHash.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "InstallEarly failed: " + ex);
            }
        }

        internal static void InstallMpEngineHooks(Harmony harmony)
        {
            if (mpEngineInstalled) return;
            mpEngineInstalled = true;
            try
            {
                // Desync-10 universal engine fix (MP-gated -> zero SP overhead/change):
                // Graphic_Random / Graphic_Cluster / Graphic_Flicker .MatSingle call Rand.Range(0, subGraphics.Length).
                // When Graphic.Shader -> MatSingle runs lazily during a sim tick (e.g. Blueprint.TryReplaceWithSolidThing
                // on a tinted/styled/ToggleableOverlays blueprint that only one PC rendered), it consumes +1 unguarded Rand call.
                int matPatched = 0;
                foreach (var gType in new[] { typeof(Graphic_Random), typeof(Graphic_Cluster), typeof(Graphic_Flicker) })
                {
                    var getter = AccessTools.DeclaredPropertyGetter(gType, nameof(Graphic.MatSingle));
                    if (getter != null && Track2SMF.PatchPushPopRandMp(getter, $"{gType.Name}.get_MatSingle"))
                        matPatched++;
                }
                Log.Message($"{Tag}Isolated MP Rand in {matPatched}/3 Graphic_{{Random,Cluster,Flicker}}.get_MatSingle getters.");

                // FIELD1w (S4-01): Verse.FishShadowComponent.MapComponentTick calls unbracketed body.GetHashCode() +
                // FindFishFleckLocation (body.cells.RandomElement() early-exit loop over unsaved HashSet). Entire method is pure visual flecks.
                var fishTick = AccessTools.DeclaredMethod(typeof(FishShadowComponent), nameof(FishShadowComponent.MapComponentTick), Type.EmptyTypes);
                if (fishTick != null && Track2SMF.PatchPushPopRandMp(fishTick, "FishShadowComponent.MapComponentTick"))
                    Log.Message(Tag + "Isolated MP Rand in Verse.FishShadowComponent.MapComponentTick (S4-01).");

                // Load-time deterministic per-pawn RNG alignment (prevents windowed-vs-headless or UI-cache load Rand shifts
                // from drifting Pawn_AgeTracker.ageReversalDemandedAtAgeTicks or Pawn_PsychicEntropyTracker.currentPsyfocus).
                int loadRandPatched = 0;
                var resetAgeRevM = AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.ResetAgeReversalDemand));
                if (resetAgeRevM != null)
                {
                    harmony.Patch(resetAgeRevM,
                        prefix: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(PreLoadSeedAgeReversalDemand)),
                        finalizer: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(FinPopLoadSeed)));
                    loadRandPatched++;
                }
                var initPsyfocusM = AccessTools.DeclaredMethod(typeof(RimWorld.Pawn_PsychicEntropyTracker), nameof(RimWorld.Pawn_PsychicEntropyTracker.SetInitialPsyfocusLevel), Type.EmptyTypes);
                if (initPsyfocusM != null)
                {
                    harmony.Patch(initPsyfocusM,
                        prefix: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(PreLoadSeedInitialPsyfocus)),
                        finalizer: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(FinPopLoadSeed)));
                    loadRandPatched++;
                }
                var simGrowthM = AccessTools.DeclaredMethod(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.TrySimulateGrowthPoints), Type.EmptyTypes);
                if (simGrowthM != null)
                {
                    harmony.Patch(simGrowthM,
                        prefix: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(PreLoadSeedGrowthPoints)),
                        finalizer: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(FinPopLoadSeed)));
                    loadRandPatched++;
                }
                Log.Message($"{Tag}Installed load-time per-pawn RNG seeding on {loadRandPatched}/3 vanilla Scribe init hooks.");

                // Post-load self-check over all loaded DefDatabases (including implied Blueprint_*/Frame_*/Corpse_*/Meat_* defs).
                LongEventHandler.ExecuteWhenFinished(VerifyDefHashesPostLoad);
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "InstallMpEngineHooks failed: " + ex);
            }
        }

        private static void PreLoadSeedAgeReversalDemand(Pawn ___pawn, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || Scribe.mode == LoadSaveMode.Inactive || ___pawn == null)
                return;
            Rand.PushState(Gen.HashCombineInt(___pawn.thingIDNumber, 0x4A6E5256));
            __state = true;
        }

        private static void PreLoadSeedInitialPsyfocus(Pawn ___pawn, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || Scribe.mode == LoadSaveMode.Inactive || ___pawn == null)
                return;
            Rand.PushState(Gen.HashCombineInt(___pawn.thingIDNumber, 0x50737946));
            __state = true;
        }

        private static void PreLoadSeedGrowthPoints(Pawn ___pawn, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || Scribe.mode == LoadSaveMode.Inactive || ___pawn == null)
                return;
            Rand.PushState(Gen.HashCombineInt(___pawn.thingIDNumber, 0x47726F77));
            __state = true;
        }

        private static void FinPopLoadSeed(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static bool PreResolveDefNameHash(Def __instance)
        {
            __instance.defNameHash = GenText.StableStringHash(__instance.defName);
            return false;
        }

        private static void PostNomadCloneRecipe(Def __result)
        {
            if (__result != null && !string.IsNullOrEmpty(__result.defName))
                __result.defNameHash = GenText.StableStringHash(__result.defName);
        }

        private static void VerifyDefHashesPostLoad()
        {
            try
            {
                int checkedCount = 0;
                int repairedCount = 0;
                int mismatchCount = 0;
                int collisionCount = 0;
                var perTypeCounts = new Dictionary<string, (int mismatches, int collisions)>();
                foreach (var defType in typeof(Def).AllSubclassesNonAbstract())
                {
                    var dbType = typeof(DefDatabase<>).MakeGenericType(defType);
                    var listProp = AccessTools.Property(dbType, "AllDefsListForReading");
                    var list = listProp?.GetValue(null) as System.Collections.IList;
                    if (list == null || list.Count == 0) continue;

                    var seen = new Dictionary<int, string>(list.Count);
                    int typeMismatches = 0;
                    int typeCollisions = 0;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var d = list[i] as Def;
                        if (d == null || d.defName == null) continue;
                        if (d.defNameHash == 0 && !string.IsNullOrEmpty(d.defName))
                        {
                            d.ResolveDefNameHash();
                            repairedCount++;
                        }
                        checkedCount++;
                        int expected = GenText.StableStringHash(d.defName);
                        if (d.defNameHash != expected)
                        {
                            mismatchCount++;
                            typeMismatches++;
                            if (mismatchCount <= 5)
                                Log.Error($"{Tag}Def hash mismatch on {defType.Name}.{d.defName}: actual={d.defNameHash}, expected={expected}");
                        }
                        if (seen.TryGetValue(d.defNameHash, out var other) && other != d.defName)
                        {
                            collisionCount++;
                            typeCollisions++;
                            if (collisionCount <= 5)
                                Log.Error($"{Tag}Same-type Def hash collision in {defType.Name}: '{other}' vs '{d.defName}' (hash={d.defNameHash})");
                        }
                        else
                        {
                            seen[d.defNameHash] = d.defName;
                        }
                    }
                    if (typeMismatches > 0 || typeCollisions > 0)
                        perTypeCounts[defType.FullName ?? defType.Name] = (typeMismatches, typeCollisions);
                }
                if (mismatchCount == 0 && collisionCount == 0)
                {
                    Log.Message($"{Tag}Def hash self-check OK: {checkedCount} loaded+implied defs (repaired {repairedCount} hash-0 defs), 0 mismatches, 0 same-type collisions.");
                }
                else
                {
                    var parts = string.Join(", ", perTypeCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => $"{kv.Key}(mismatch={kv.Value.mismatches},collision={kv.Value.collisions})"));
                    Log.Error($"{Tag}Def hash self-check SUMMARY: checked={checkedCount}, totalMismatches={mismatchCount}, totalCollisions={collisionCount} [{parts}]");
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "VerifyDefHashesPostLoad skipped: " + ex.Message);
            }
        }

        internal static int SafeStableHash(object obj)
        {
            if (obj is string s) return GenText.StableStringHash(s);
            return obj == null ? 0 : obj.GetHashCode();
        }

        internal static IEnumerable<CodeInstruction> TranspileStringGetHashCodeToStable(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            int replaced = 0;
            CodeInstruction prev = null;
            foreach (var ci in instructions)
            {
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call)
                    && ci.operand is MethodInfo mi
                    && (mi == ObjectGetHashCodeM || mi == StringGetHashCodeM)
                    && (prev == null || prev.opcode != OpCodes.Constrained))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = SafeStableHashM;
                    replaced++;
                }
                prev = ci;
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Tag}TranspileStringGetHashCodeToStable replaced 0 calls in {original?.DeclaringType?.FullName}:{original?.Name}!");
        }

        private static int NextVisualSeed()
        {
            return unchecked(Environment.TickCount ^ (++visualSeedCounter * -1640531527));
        }

        internal static float SafeRandRangeF(float min, float max)
        {
            if (!MP.IsInMultiplayer) return Rand.Range(min, max);
            Rand.PushState(NextVisualSeed());
            try { return Rand.Range(min, max); }
            finally { Rand.PopState(); }
        }

        internal static int SafeRandRangeI(int min, int max)
        {
            if (!MP.IsInMultiplayer) return Rand.Range(min, max);
            Rand.PushState(NextVisualSeed());
            try { return Rand.Range(min, max); }
            finally { Rand.PopState(); }
        }

        internal static float SafeFloatRangeRandom(ref FloatRange range)
        {
            if (!MP.IsInMultiplayer) return range.RandomInRange;
            Rand.PushState(NextVisualSeed());
            try { return range.RandomInRange; }
            finally { Rand.PopState(); }
        }

        internal static Thing SafeMakeThingIsolated(ThingDef def, ThingDef stuff)
        {
            if (!MP.IsInMultiplayer) return ThingMaker.MakeThing(def, stuff);
            Rand.PushState(NextVisualSeed());
            try { return ThingMaker.MakeThing(def, stuff); }
            finally { Rand.PopState(); }
        }

        internal static IEnumerable<CodeInstruction> TranspileRandRangeToIsolated(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var safeF = AccessTools.Method(typeof(Wave1PlatformDeterminism), nameof(SafeRandRangeF));
            var safeI = AccessTools.Method(typeof(Wave1PlatformDeterminism), nameof(SafeRandRangeI));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo mi)
                {
                    if (mi == RandRangeFloatM) { ci.operand = safeF; replaced++; }
                    else if (mi == RandRangeIntM) { ci.operand = safeI; replaced++; }
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Tag}TranspileRandRangeToIsolated replaced 0 calls in {original?.DeclaringType?.FullName}:{original?.Name}!");
        }

        /// <summary>
        /// Isolates BOTH direct Rand.Range calls AND ThingMaker.MakeThing (which invokes Verse.Mote..ctor()
        /// calling 2x Rand.Range for skidSpeedMultiplierPerTick and offsetRandom) inside KCSG_Skyfaller.{SaveImpact,Tick}.
        /// </summary>
        internal static IEnumerable<CodeInstruction> TranspileKcsgSkyfallerVisuals(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var safeF = AccessTools.Method(typeof(Wave1PlatformDeterminism), nameof(SafeRandRangeF));
            var safeI = AccessTools.Method(typeof(Wave1PlatformDeterminism), nameof(SafeRandRangeI));
            var safeMk = AccessTools.Method(typeof(Wave1PlatformDeterminism), nameof(SafeMakeThingIsolated));
            int randReplaced = 0, mkReplaced = 0;
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo mi)
                {
                    if (mi == RandRangeFloatM) { ci.operand = safeF; randReplaced++; }
                    else if (mi == RandRangeIntM) { ci.operand = safeI; randReplaced++; }
                    else if (mi == ThingMakerMakeThingM) { ci.operand = safeMk; mkReplaced++; }
                }
                yield return ci;
            }
            if (randReplaced == 0 || mkReplaced == 0)
                Log.Warning($"{Tag}TranspileKcsgSkyfallerVisuals matched rand={randReplaced}, makeThing={mkReplaced} in {original?.DeclaringType?.FullName}:{original?.Name}!");
        }

        internal static IEnumerable<CodeInstruction> TranspileFloatRangeToIsolated(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var safeFr = AccessTools.Method(typeof(Wave1PlatformDeterminism), nameof(SafeFloatRangeRandom));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi && mi == FloatRangeRandomInRangeM)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = safeFr;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Tag}TranspileFloatRangeToIsolated replaced 0 calls in {original?.DeclaringType?.FullName}:{original?.Name}!");
        }
    }

    /// <summary>MIM WH40k Core: CoreCLR-deterministic defName hash in Utility_AsuryaniPath RNG seeds.</summary>
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    public class Wave1MimAsuryaniHash
    {
        public Wave1MimAsuryaniHash(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MIM40kFactions.Aeldari.Utility_AsuryaniPath");
                if (t == null) return;
                var tr = new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(Wave1PlatformDeterminism.TranspileStringGetHashCodeToStable));
                int n = 0;
                foreach (var name in new[] { "CreateInitialPathData", "GetImmersionGrowthMultiplier", "GetExarchThresholdOffset" })
                {
                    var m = AccessTools.DeclaredMethod(t, name);
                    if (m != null) { MpCompat.harmony.Patch(m, transpiler: tr); n++; }
                }
                Log.Message($"[MPCompat - Wave1Platform] MIM40k AsuryaniPath: patched {n}/3 CoreCLR defName.GetHashCode seeds.");
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Wave1Platform] MIM40k AsuryaniPath patch failed: " + ex);
            }
        }
    }

    /// <summary>Better Traders Guild: CoreCLR-deterministic defName hash in CargoSpawner &amp; CargoPlacementHelper.</summary>
    [MpCompatFor("shunter.bettertradersguild")]
    public class Wave1BetterTradersGuildHash
    {
        public Wave1BetterTradersGuildHash(ModContentPack mod)
        {
            try
            {
                var tr = new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(Wave1PlatformDeterminism.TranspileStringGetHashCodeToStable));
                int n = 0;
                var spawner = AccessTools.TypeByName("BetterTradersGuild.RoomContents.CargoVault.CargoSpawner")
                    ?? AccessTools.TypeByName("BetterTradersGuild.Helpers.RoomContents.CargoSpawner")
                    ?? AccessTools.TypeByName("BetterTradersGuild.CargoSpawner");
                if (spawner != null)
                {
                    foreach (var name in new[] { "SpawnWithDeterministicPlacement", "GetDeterministicCellIndex" })
                    {
                        var m = AccessTools.DeclaredMethod(spawner, name);
                        if (m != null) { MpCompat.harmony.Patch(m, transpiler: tr); n++; }
                    }
                }
                var helper = AccessTools.TypeByName("BetterTradersGuild.RoomContents.CargoVault.CargoPlacementHelper")
                    ?? AccessTools.TypeByName("BetterTradersGuild.Helpers.RoomContents.CargoPlacementHelper")
                    ?? AccessTools.TypeByName("BetterTradersGuild.CargoPlacementHelper");
                if (helper != null)
                {
                    var m = AccessTools.DeclaredMethod(helper, "GetDeterministicShelfIndex");
                    if (m != null) { MpCompat.harmony.Patch(m, transpiler: tr); n++; }
                }
                Log.Message($"[MPCompat - Wave1Platform] BetterTradersGuild: patched {n}/3 CoreCLR defName.GetHashCode sites.");
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Wave1Platform] BetterTradersGuild patch failed: " + ex);
            }
        }
    }

    /// <summary>
    /// Vehicle Framework:
    /// 1. VehicleDrawTracker.get_DrawPos -> deterministic TweenedPosRoot + Altitude outside MP.InInterface
    ///    (eliminates RealTime.frameCount / deltaTime / view-gated recoilTracker.Recoil from CE bullet hitboxes &amp; shooting).
    /// 2. Vehicles.World.CrashSite.ReinforcementsArrived -> replace Find.CurrentMap with MapParent.Map.
    /// </summary>
    [MpCompatFor("smashphil.vehicleframework")]
    public class Wave1VehicleDeterminism
    {
        private static AccessTools.FieldRef<object, Thing> vdtVehicleRef;
        private static AccessTools.FieldRef<object, object> vdtTweenerRef;
        private static FastInvokeHandler tweenerRootInvoker;

        public Wave1VehicleDeterminism(ModContentPack mod)
        {
            try
            {
                var vdtType = AccessTools.TypeByName("Vehicles.Rendering.VehicleDrawTracker");
                var tweenerType = AccessTools.TypeByName("Vehicles.VehicleTweener");
                if (vdtType != null && tweenerType != null)
                {
                    var vehF = AccessTools.Field(vdtType, "vehicle");
                    var twF = AccessTools.Field(vdtType, "tweener");
                    var rootM = AccessTools.DeclaredMethod(tweenerType, "TweenedPosRoot");
                    var drawPosGet = AccessTools.DeclaredPropertyGetter(vdtType, "DrawPos");
                    if (vehF != null && twF != null && rootM != null && drawPosGet != null)
                    {
                        vdtVehicleRef = AccessTools.FieldRefAccess<object, Thing>(vehF);
                        vdtTweenerRef = AccessTools.FieldRefAccess<object, object>(twF);
                        tweenerRootInvoker = MethodInvoker.GetHandler(rootM);
                        MpCompat.harmony.Patch(drawPosGet, prefix: new HarmonyMethod(typeof(Wave1VehicleDeterminism), nameof(PreVehicleDrawPos)) { priority = Priority.First });
                        Log.Message("[MPCompat - Wave1Platform] VehicleFramework: VehicleDrawTracker.get_DrawPos deterministic in sim.");
                    }
                }

                var crashType = AccessTools.TypeByName("Vehicles.World.CrashSite");
                var reinfM = crashType == null ? null : AccessTools.DeclaredMethod(crashType, "ReinforcementsArrived");
                if (reinfM != null)
                {
                    MpCompat.harmony.Patch(reinfM, transpiler: new HarmonyMethod(typeof(Wave1VehicleDeterminism), nameof(TranspileCrashSiteCurrentMap)));
                    Log.Message("[MPCompat - Wave1Platform] VehicleFramework: CrashSite.ReinforcementsArrived Find.CurrentMap -> Map.");
                }
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Wave1Platform] VehicleFramework patch failed: " + ex);
            }
        }

        private static bool PreVehicleDrawPos(object __instance, ref Vector3 __result)
        {
            if (!MP.IsInMultiplayer || MP.InInterface || __instance == null)
                return true;

            var vehicle = vdtVehicleRef(__instance);
            var tweener = vdtTweenerRef(__instance);
            if (vehicle == null || tweener == null)
                return true;

            Vector3 root = (Vector3)tweenerRootInvoker(tweener);
            root.y = vehicle.def.Altitude;
            __result = root;
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspileCrashSiteCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            var curMapGet = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var resolveM = AccessTools.Method(typeof(Wave1VehicleDeterminism), nameof(ResolveCrashSiteMap));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (ci.Calls(curMapGet))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return new CodeInstruction(OpCodes.Call, resolveM);
                    replaced++;
                }
                else
                {
                    yield return ci;
                }
            }
            if (replaced == 0)
                Log.Warning("[MPCompat - Wave1Platform] TranspileCrashSiteCurrentMap replaced 0 Find.CurrentMap calls!");
        }

        private static Map ResolveCrashSiteMap(MapParent crashSite)
        {
            if (crashSite?.Map != null)
                return crashSite.Map;
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;

            var maps = Find.Maps;
            if (maps == null || maps.Count == 0)
                return null;

            Map best = null;
            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m != null && m.IsPlayerHome && m.ParentFaction != null && m.ParentFaction.IsPlayer
                    && !FullCust3.IsSpectator(m.ParentFaction) && (best == null || m.uniqueID < best.uniqueID))
                    best = m;
            }
            if (best != null) return best;

            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m != null && (best == null || m.uniqueID < best.uniqueID))
                    best = m;
            }
            return best;
        }
    }
}
