using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Noise;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Wave C2 — Class 2 Unsaved Load / Joinpoint State Fixes
    // Covers Group A Universal P0s (P0-01..P0-12), Group B Core P0s
    // (P0-14, P0-17, P0-18, P0-20..P0-32), High-Value P1s (VEF, DBH/DBH-E,
    // VME, EBSG, Minstrels, SWSaber, Fortified 1.7, CVN, MIM40k, Tyranid),
    // and Group C Hegemony Standalone P0s (P0-33..P0-38).
    // =========================================================================

    internal static class FieldV2C2Dispatcher
    {
        public const string Tag = "[MPCompat - WaveC2 LoadState] ";

        private sealed class Bucket
        {
            public readonly Dictionary<Type, Action<object>> Exact = new Dictionary<Type, Action<object>>();
            public readonly List<(Type BaseType, Action<object> Handler)> Bases = new List<(Type, Action<object>)>();
            public readonly Dictionary<Type, Action<object>> Cache = new Dictionary<Type, Action<object>>();
            public bool Hooked;

            public void Register(Type type, Action<object> handler, bool includeSubclasses)
            {
                if (type == null || handler == null) return;
                if (includeSubclasses)
                {
                    Bases.Add((type, handler));
                }
                else if (Exact.TryGetValue(type, out var existing))
                {
                    Exact[type] = existing + handler;
                }
                else
                {
                    Exact[type] = handler;
                }
                Cache.Clear();
            }

            public void Dispatch(object instance)
            {
                if (!MP.IsInMultiplayer || instance == null) return;
                var type = instance.GetType();
                if (!Cache.TryGetValue(type, out var handler))
                {
                    handler = Resolve(type);
                    Cache[type] = handler;
                }
                handler?.Invoke(instance);
            }

            private Action<object> Resolve(Type type)
            {
                Action<object> combined = null;
                if (Exact.TryGetValue(type, out var exact))
                    combined = WrapWithScope(type, exact);
                for (int i = 0; i < Bases.Count; i++)
                {
                    if (Bases[i].BaseType.IsAssignableFrom(type))
                    {
                        var wrapped = WrapWithScope(Bases[i].BaseType, Bases[i].Handler);
                        combined = combined == null ? wrapped : combined + wrapped;
                    }
                }
                return combined;
            }

            private static Action<object> WrapWithScope(Type regType, Action<object> handler)
            {
                return inst =>
                {
                    var prev = CurrentDispatchType;
                    CurrentDispatchType = regType;
                    try
                    {
                        handler(inst);
                    }
                    finally
                    {
                        CurrentDispatchType = prev;
                    }
                };
            }
        }

        [ThreadStatic]
        internal static Type CurrentDispatchType;

        private static readonly Bucket ThingCompBucket = new Bucket();
        private static readonly Bucket HediffCompBucket = new Bucket();
        private static readonly Bucket MapCompBucket = new Bucket();
        private static readonly Bucket WorldCompBucket = new Bucket();
        private static readonly Bucket JobDriverBucket = new Bucket();

        public static void RegisterThingComp(Type type, Action<object> handler, bool includeSubclasses = false)
        {
            if (type == null || handler == null) return;
            ThingCompBucket.Register(type, handler, includeSubclasses);
            if (!ThingCompBucket.Hooked)
            {
                ThingCompBucket.Hooked = true;
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.PostExposeData), Type.EmptyTypes),
                    typeof(FieldV2C2Dispatcher),
                    postfix: nameof(PostThingCompExpose),
                    label: "WaveC2 ThingComp.PostExposeData dispatcher");
            }
        }

        public static void RegisterHediffComp(Type type, Action<object> handler, bool includeSubclasses = false)
        {
            if (type == null || handler == null) return;
            HediffCompBucket.Register(type, handler, includeSubclasses);
            if (!HediffCompBucket.Hooked)
            {
                HediffCompBucket.Hooked = true;
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(HediffComp), nameof(HediffComp.CompExposeData), Type.EmptyTypes),
                    typeof(FieldV2C2Dispatcher),
                    postfix: nameof(PostHediffCompExpose),
                    label: "WaveC2 HediffComp.CompExposeData dispatcher");
            }
        }

        public static void RegisterMapComponent(Type type, Action<object> handler, bool includeSubclasses = false)
        {
            if (type == null || handler == null) return;
            MapCompBucket.Register(type, handler, includeSubclasses);
            if (!MapCompBucket.Hooked)
            {
                MapCompBucket.Hooked = true;
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.ExposeData), Type.EmptyTypes),
                    typeof(FieldV2C2Dispatcher),
                    postfix: nameof(PostMapCompExpose),
                    label: "WaveC2 MapComponent.ExposeData dispatcher");
            }
        }

        public static void RegisterWorldComponent(Type type, Action<object> handler, bool includeSubclasses = false)
        {
            if (type == null || handler == null) return;
            WorldCompBucket.Register(type, handler, includeSubclasses);
            if (!WorldCompBucket.Hooked)
            {
                WorldCompBucket.Hooked = true;
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(WorldComponent), nameof(WorldComponent.ExposeData), Type.EmptyTypes),
                    typeof(FieldV2C2Dispatcher),
                    postfix: nameof(PostWorldCompExpose),
                    label: "WaveC2 WorldComponent.ExposeData dispatcher");
            }
        }

        public static void RegisterJobDriver(Type type, Action<object> handler, bool includeSubclasses = false)
        {
            if (type == null || handler == null) return;
            JobDriverBucket.Register(type, handler, includeSubclasses);
            if (!JobDriverBucket.Hooked)
            {
                JobDriverBucket.Hooked = true;
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(JobDriver), nameof(JobDriver.ExposeData), Type.EmptyTypes),
                    typeof(FieldV2C2Dispatcher),
                    postfix: nameof(PostJobDriverExpose),
                    label: "WaveC2 JobDriver.ExposeData dispatcher");
            }
        }

        private static void PostThingCompExpose(ThingComp __instance) => ThingCompBucket.Dispatch(__instance);
        private static void PostHediffCompExpose(HediffComp __instance) => HediffCompBucket.Dispatch(__instance);
        private static void PostMapCompExpose(MapComponent __instance) => MapCompBucket.Dispatch(__instance);
        private static void PostWorldCompExpose(WorldComponent __instance) => WorldCompBucket.Dispatch(__instance);
        private static void PostJobDriverExpose(JobDriver __instance) => JobDriverBucket.Dispatch(__instance);
    }

    internal static class FieldV2C2Scribe
    {
        // Vlad note #7 + Council M2/L11: HediffWithComps.ExposeData() and ThingWithComps.ExposeData() expose all comps
        // into the same parent XML node in def.comps order. Disambiguate ONLY among comps sharing the same registered
        // handler/base type using ReferenceEquals so:
        // - Single-instance comps (ordinal == 0) stay unsuffixed (backwards compatible with d4290da saves and immune to
        //   BigAndSmall RaceMorpher shuffling unrelated pawn comps).
        // - 2nd+ comps of the same handler/base class (e.g. EBSG SetterBase/ExplosionBase, CVN HediffOnCondition,
        //   FunnelBit) get deterministic _1, _2 suffixes without XML tag collision.
        public static string ResolveTag(object inst, string label, Type scopeType = null)
        {
            if (inst == null) return label;
            var matchType = scopeType ?? FieldV2C2Dispatcher.CurrentDispatchType ?? inst.GetType();
            if (inst is HediffComp hc)
            {
                var comps = hc.parent?.comps;
                if (comps != null && comps.Count > 1)
                {
                    int ordinal = 0;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (ReferenceEquals(c, hc))
                            return ordinal > 0 ? label + "_" + ordinal : label;
                        if (c != null && matchType.IsInstanceOfType(c))
                            ordinal++;
                    }
                }
            }
            else if (inst is ThingComp tc)
            {
                var comps = tc.parent?.AllComps;
                if (comps != null && comps.Count > 1)
                {
                    int ordinal = 0;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (ReferenceEquals(c, tc))
                            return ordinal > 0 ? label + "_" + ordinal : label;
                        if (c != null && matchType.IsInstanceOfType(c))
                            ordinal++;
                    }
                }
            }
            return label;
        }

        public static void LookInt(object inst, Func<object, int> get, Action<object, int> set, string label, int defaultValue = 0)
        {
            if (get == null || set == null) return;
            string tag = ResolveTag(inst, label);
            int val = get(inst);
            Scribe_Values.Look(ref val, tag, defaultValue);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(inst, val);
        }

        public static void LookFloat(object inst, Func<object, float> get, Action<object, float> set, string label, float defaultValue = 0f)
        {
            if (get == null || set == null) return;
            string tag = ResolveTag(inst, label);
            float val = get(inst);
            Scribe_Values.Look(ref val, tag, defaultValue);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(inst, val);
        }

        public static void LookBool(object inst, Func<object, bool> get, Action<object, bool> set, string label, bool defaultValue = false)
        {
            if (get == null || set == null) return;
            string tag = ResolveTag(inst, label);
            bool val = get(inst);
            Scribe_Values.Look(ref val, tag, defaultValue);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(inst, val);
        }

        public static void LookIntVec3(object inst, Func<object, IntVec3> get, Action<object, IntVec3> set, string label, IntVec3 defaultValue)
        {
            if (get == null || set == null) return;
            string tag = ResolveTag(inst, label);
            IntVec3 val = get(inst);
            Scribe_Values.Look(ref val, tag, defaultValue);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(inst, val);
        }

        public static void LookVector3(object inst, Func<object, Vector3> get, Action<object, Vector3> set, string label, Vector3 defaultValue)
        {
            if (get == null || set == null) return;
            string tag = ResolveTag(inst, label);
            Vector3 val = get(inst);
            Scribe_Values.Look(ref val, tag, defaultValue);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(inst, val);
        }

        public static void LookStaticInt(Func<int> get, Action<int> set, string label, int defaultValue = 0)
        {
            if (get == null || set == null) return;
            int val = get();
            Scribe_Values.Look(ref val, label, defaultValue);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(val);
        }

        public static void LookStaticBool(Func<bool> get, Action<bool> set, string label, bool defaultValue = false)
        {
            if (get == null || set == null) return;
            bool val = get();
            Scribe_Values.Look(ref val, label, defaultValue);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(val);
        }

        public static List<Pawn> CopyLivePawns(List<Pawn> src)
        {
            var copy = new List<Pawn>();
            if (src == null) return copy;
            for (int i = 0; i < src.Count; i++)
            {
                var p = src[i];
                if (p != null && !p.Destroyed && !p.Discarded)
                    copy.Add(p);
            }
            return copy;
        }
    }

    // =========================================================================
    // 1. P0-01: mortstrudel.mortideology — MI_WorldComponentTickImpressivenessUpdater
    // =========================================================================
    [MpCompatFor("mortstrudel.mortideology")]
    internal class FieldV2C2MortIdeology
    {
        private static Func<object, int> getTickCounter;
        private static Action<object, int> setTickCounter;
        private static Func<int> getThoughtEqual, getHighestImp, getLowestImp, getPeasantAvg;
        private static Action<int> setThoughtEqual, setHighestImp, setLowestImp, setPeasantAvg;
        private static Func<bool> getHomelessness;
        private static Action<bool> setHomelessness;

        public FieldV2C2MortIdeology(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MortsIdeologies.MI_WorldComponentTickImpressivenessUpdater");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "mortstrudel.mortideology: MI_WorldComponentTickImpressivenessUpdater not found");
                    return;
                }

                getTickCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                setTickCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                getThoughtEqual = FastField.MakeStaticGetter<int>(AccessTools.DeclaredField(t, "thoughtIntEqualHousing"));
                setThoughtEqual = FastField.MakeStaticSetter<int>(AccessTools.DeclaredField(t, "thoughtIntEqualHousing"));
                getHighestImp = FastField.MakeStaticGetter<int>(AccessTools.DeclaredField(t, "highestImp"));
                setHighestImp = FastField.MakeStaticSetter<int>(AccessTools.DeclaredField(t, "highestImp"));
                getLowestImp = FastField.MakeStaticGetter<int>(AccessTools.DeclaredField(t, "lowestImp"));
                setLowestImp = FastField.MakeStaticSetter<int>(AccessTools.DeclaredField(t, "lowestImp"));
                getPeasantAvg = FastField.MakeStaticGetter<int>(AccessTools.DeclaredField(t, "peasantImpAvg"));
                setPeasantAvg = FastField.MakeStaticSetter<int>(AccessTools.DeclaredField(t, "peasantImpAvg"));
                getHomelessness = FastField.MakeStaticGetter<bool>(AccessTools.DeclaredField(t, "homelessness"));
                setHomelessness = FastField.MakeStaticSetter<bool>(AccessTools.DeclaredField(t, "homelessness"));

                FieldV2C2Dispatcher.RegisterWorldComponent(t, ExposeImpressiveness);
                Track2SMF.RegisterReset(ResetStatics);
                Log.Message(FieldV2C2Dispatcher.Tag + "mortstrudel.mortideology: MI_WorldComponentTickImpressivenessUpdater scribed + static reset active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "mortstrudel.mortideology init failed: " + e);
            }
        }

        private static void ResetStatics()
        {
            setThoughtEqual?.Invoke(-1);
            setHighestImp?.Invoke(0);
            setLowestImp?.Invoke(0);
            setPeasantAvg?.Invoke(0);
            setHomelessness?.Invoke(false);
        }

        private static void ExposeImpressiveness(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getTickCounter, setTickCounter, "mp_c2_mi_tickCounter", 6000);
            FieldV2C2Scribe.LookStaticInt(getThoughtEqual, setThoughtEqual, "mp_c2_mi_thoughtEqual", -1);
            FieldV2C2Scribe.LookStaticInt(getHighestImp, setHighestImp, "mp_c2_mi_highestImp", 0);
            FieldV2C2Scribe.LookStaticInt(getLowestImp, setLowestImp, "mp_c2_mi_lowestImp", 0);
            FieldV2C2Scribe.LookStaticInt(getPeasantAvg, setPeasantAvg, "mp_c2_mi_peasantImpAvg", 0);
            FieldV2C2Scribe.LookStaticBool(getHomelessness, setHomelessness, "mp_c2_mi_homelessness", false);
        }
    }

    // =========================================================================
    // 2. P0-02/03 & P1-07..10: dubwise.dubsbadhygiene + farxmai2.dbh.expanded
    // =========================================================================
    [MpCompatFor("dubwise.dubsbadhygiene")]
    [MpCompatFor("farxmai2.dbh.expanded")]
    internal class FieldV2C2DubsBadHygiene
    {
        private static bool initialized;

        private static Func<object, int> getCycleIndex, getTicksSinceCycle, getWaterGridSeed;
        private static Action<object, int> setCycleIndex, setTicksSinceCycle;
        private static Func<object, object> getRainNoise;
        private static Action<object, object> setRainNoise;

        private static Func<object, int> getSteamTicks;
        private static Action<object, int> setSteamTicks;

        private static Func<object, bool> getGivenUp;
        private static Action<object, bool> setGivenUp;

        public FieldV2C2DubsBadHygiene(ModContentPack mod)
        {
            if (initialized) return;
            initialized = true;

            try
            {
                var me = typeof(FieldV2C2DubsBadHygiene);
                int count = 0;

                // P0-02/03: MapComponent_Hygiene
                var tHygiene = AccessTools.TypeByName("DubsBadHygiene.MapComponent_Hygiene");
                if (tHygiene != null)
                {
                    getCycleIndex = FastField.MakeGetter<int>(AccessTools.DeclaredField(tHygiene, "cycleIndex"));
                    setCycleIndex = FastField.MakeSetter<int>(AccessTools.DeclaredField(tHygiene, "cycleIndex"));
                    getTicksSinceCycle = FastField.MakeGetter<int>(AccessTools.DeclaredField(tHygiene, "ticksincelastcycle"));
                    setTicksSinceCycle = FastField.MakeSetter<int>(AccessTools.DeclaredField(tHygiene, "ticksincelastcycle"));
                    getWaterGridSeed = FastField.MakeGetter<int>(AccessTools.DeclaredField(tHygiene, "WaterGridSeed"));
                    getRainNoise = FastField.MakeGetter<object>(AccessTools.DeclaredField(tHygiene, "rainNoise"));
                    setRainNoise = FastField.MakeSetter<object>(AccessTools.DeclaredField(tHygiene, "rainNoise"));

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tHygiene, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostHygieneExpose),
                        label: "WaveC2 DBH MapComponent_Hygiene.ExposeData"))
                        count++;

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tHygiene, "DampenCell", new[] { typeof(IntVec3) }),
                        me,
                        prefix: nameof(PreDampenCell),
                        prefixPriority: Priority.First,
                        label: "WaveC2 DBH MapComponent_Hygiene.DampenCell rainNoise"))
                        count++;
                }

                // P1-07/08: Comp_SaunaHeater
                var tSauna = AccessTools.TypeByName("DubsBadHygiene.Comp_SaunaHeater");
                if (tSauna != null)
                {
                    getSteamTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSauna, "steamTicks"));
                    setSteamTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSauna, "steamTicks"));
                    FieldV2C2Dispatcher.RegisterThingComp(tSauna, ExposeSaunaHeater);
                    count++;
                }

                // P1-09/10: Need_Bladder
                var tBladder = AccessTools.TypeByName("DubsBadHygiene.Need_Bladder");
                if (tBladder != null)
                {
                    getGivenUp = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tBladder, "GivenUp"));
                    setGivenUp = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tBladder, "GivenUp"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tBladder, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostBladderExpose),
                        label: "WaveC2 DBH Need_Bladder.ExposeData"))
                        count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "DBH/DBH-E: active (" + count + " hooks)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "DBH/DBH-E init failed: " + e);
            }
        }

        private static void PostHygieneExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getCycleIndex, setCycleIndex, "mp_c2_dbh_cycleIndex", 0);
            FieldV2C2Scribe.LookInt(__instance, getTicksSinceCycle, setTicksSinceCycle, "mp_c2_dbh_ticksSinceCycle", 0);
        }

        private static void PreDampenCell(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || getRainNoise == null || setRainNoise == null) return;
            if (getRainNoise(__instance) != null) return;

            int waterSeed = getWaterGridSeed != null ? getWaterGridSeed(__instance) : 0;
            if (waterSeed == 0 && __instance is MapComponent mc && mc.map != null && Find.World != null)
                waterSeed = Gen.HashCombineInt(Find.World.ConstantRandSeed, mc.map.Tile.tileId);

            int seed = (int)(((uint)(waterSeed ^ 0x5A3C)) % 651431u);
            setRainNoise(__instance, new Perlin(0.03999999910593033, 2.0, 0.5, 5, seed, QualityMode.Medium));
        }

        private static void ExposeSaunaHeater(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getSteamTicks, setSteamTicks, "mp_c2_dbh_steamTicks", 0);
        }

        private static void PostBladderExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookBool(__instance, getGivenUp, setGivenUp, "mp_c2_dbh_givenUp", false);
        }
    }

    // =========================================================================
    // 3. P0-04/05/06/26/27/28/29 & P1-22/23/24: shunthewitch.cvnmechanoidwarfarecore
    // =========================================================================
    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    internal class FieldV2C2CvnMechanoidCore
    {
        // P0-04: HediffComp_LarvaGestation
        private static Func<object, int> getTickToHatch;
        private static Action<object, int> setTickToHatch;

        // P0-05: CompHiveFisher
        private static Func<object, int> getTickTillNextFish;
        private static Action<object, int> setTickTillNextFish;
        private static Func<object, IntRange> getFishingInterval;

        // P0-06: CompHandheldShield
        private static Func<object, float> getShieldHp;
        private static Action<object, float> setShieldHp;
        private static Func<object, int> getShieldDmgTick;
        private static Action<object, int> setShieldDmgTick;
        private static Func<object, bool> getShieldUseItemHp;
        private static Func<object, float> getShieldMaxHp;

        // P0-26/27: HediffComp_HediffOnCondition (2 assemblies)
        private sealed class CondAccess
        {
            public Func<object, bool> GetActive;
            public Action<object, bool> SetActive;
            public Func<object, int> GetCooldown;
            public Action<object, int> SetCooldown;
            public string ActiveTag;
            public string CooldownTag;
        }

        // P0-28: CompTurretGun_FunnelBit
        private static Func<object, bool> getFbWarmingUp;
        private static Action<object, bool> setFbWarmingUp;
        private static Func<object, int> getFbWarmupStart, getFbLastAtk, getFbLastWorkHit, getFbWorkRr;
        private static Action<object, int> setFbWarmupStart, setFbLastAtk, setFbLastWorkHit, setFbWorkRr;
        private static Func<object, int[]> getFbNextWorkTicks, getFbWorkMisses;
        private static Action<object, int[]> setFbNextWorkTicks, setFbWorkMisses;

        // P0-29: TC_ProjectileInterceptor_base
        private static Func<object, int> getInterceptTicks;
        private static Action<object, int> setInterceptTicks;

        // P1-22/23: CompMechWeatherController (2 assemblies)
        private sealed class WeatherAccess
        {
            public Func<object, bool> GetActive;
            public Action<object, bool> SetActive;
            public Func<object, object> GetCurInfo;
            public Action<object, object> SetCurInfo;
            public Func<object, IList> GetWeatherInfos;
            public string ActiveTag;
            public string IndexTag;
        }
        private static WeatherAccess patronWeatherAccess;

        // P1-24: CompChangeAndReplace
        private static Func<object, bool> getIsProcessing;
        private static Action<object, bool> setIsProcessing;

        public FieldV2C2CvnMechanoidCore(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2CvnMechanoidCore);
                int count = 0;

                // P0-04: Cvn_XenoBiology.HediffComp_LarvaGestation
                var tLarva = AccessTools.TypeByName("Cvn_XenoBiology.HediffComp_LarvaGestation");
                if (tLarva != null)
                {
                    getTickToHatch = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLarva, "tickToHatch"));
                    setTickToHatch = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLarva, "tickToHatch"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tLarva, "CompExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostLarvaExpose),
                        label: "WaveC2 CVN HediffComp_LarvaGestation.CompExposeData"))
                        count++;
                }

                // P0-05: Cvn_XenoBiology.CompHiveFisher
                var tFisher = AccessTools.TypeByName("Cvn_XenoBiology.CompHiveFisher");
                if (tFisher != null)
                {
                    getTickTillNextFish = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFisher, "tickTillNextFish"));
                    setTickTillNextFish = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFisher, "tickTillNextFish"));
                    var tFisherProps = AccessTools.TypeByName("Cvn_XenoBiology.CompProperties_HiveFisher");
                    if (tFisherProps != null)
                        getFishingInterval = FastField.MakeGetter<IntRange>(AccessTools.DeclaredField(tFisherProps, "fishingInterval"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tFisher, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostHiveFisherExpose),
                        label: "WaveC2 CVN CompHiveFisher.PostExposeData"))
                        count++;
                }

                // P0-06: CVN_HandShield.CompHandheldShield
                var tShield = AccessTools.TypeByName("CVN_HandShield.CompHandheldShield");
                if (tShield != null)
                {
                    getShieldHp = FastField.MakeGetter<float>(AccessTools.DeclaredField(tShield, "curHpCached"));
                    setShieldHp = FastField.MakeSetter<float>(AccessTools.DeclaredField(tShield, "curHpCached"));
                    getShieldDmgTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tShield, "tickSinceLastDamage"));
                    setShieldDmgTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tShield, "tickSinceLastDamage"));
                    var tShieldProps = AccessTools.TypeByName("CVN_HandShield.CompProperties_HandheldShield");
                    if (tShieldProps != null)
                    {
                        getShieldUseItemHp = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tShieldProps, "useItemHPasShieldHP"));
                        getShieldMaxHp = FastField.MakeGetter<float>(AccessTools.DeclaredField(tShieldProps, "shieldMaxHP"));
                    }
                    FieldV2C2Dispatcher.RegisterThingComp(tShield, ExposeHandheldShield);
                    count++;
                }

                // P0-26 & P0-27: HediffComp_HediffOnCondition (both namespaces)
                if (RegisterHediffOnCondition("CVNPatronAbilities.HediffComp_HediffOnCondition", "mp_c2_cvn_patronCondActive", "mp_c2_cvn_patronCondCd"))
                    count++;
                if (RegisterHediffOnCondition("ReveMechAbilities.HediffComp_HediffOnCondition", "mp_c2_cvn_reveCondActive", "mp_c2_cvn_reveCondCd"))
                    count++;

                // P0-28: FunnelBit.CompTurretGun_FunnelBit
                var tFunnel = AccessTools.TypeByName("FunnelBit.CompTurretGun_FunnelBit");
                if (tFunnel != null)
                {
                    getFbWarmingUp = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tFunnel, "isWarmingUp"));
                    setFbWarmingUp = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tFunnel, "isWarmingUp"));
                    getFbWarmupStart = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFunnel, "warmupStartedTick"));
                    setFbWarmupStart = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFunnel, "warmupStartedTick"));
                    getFbLastAtk = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFunnel, "lastAttackTargetTick"));
                    setFbLastAtk = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFunnel, "lastAttackTargetTick"));
                    getFbLastWorkHit = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFunnel, "lastWorkScanHitTick"));
                    setFbLastWorkHit = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFunnel, "lastWorkScanHitTick"));
                    getFbWorkRr = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFunnel, "workScanRoundRobinIndex"));
                    setFbWorkRr = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFunnel, "workScanRoundRobinIndex"));
                    getFbNextWorkTicks = FastField.MakeGetter<int[]>(AccessTools.DeclaredField(tFunnel, "nextWorkScanTicks"));
                    setFbNextWorkTicks = FastField.MakeSetter<int[]>(AccessTools.DeclaredField(tFunnel, "nextWorkScanTicks"));
                    getFbWorkMisses = FastField.MakeGetter<int[]>(AccessTools.DeclaredField(tFunnel, "workScanMissCounts"));
                    setFbWorkMisses = FastField.MakeSetter<int[]>(AccessTools.DeclaredField(tFunnel, "workScanMissCounts"));

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tFunnel, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostFunnelBitExpose),
                        label: "WaveC2 CVN CompTurretGun_FunnelBit.PostExposeData"))
                        count++;
                }

                // P0-29: MstToyBox.TC_ProjectileInterceptor_base (abstract base -> includeSubclasses)
                var tIntercept = AccessTools.TypeByName("MstToyBox.TC_ProjectileInterceptor_base");
                if (tIntercept != null)
                {
                    getInterceptTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tIntercept, "ticksSinceLastIntercept"));
                    setInterceptTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tIntercept, "ticksSinceLastIntercept"));
                    FieldV2C2Dispatcher.RegisterThingComp(tIntercept, ExposeInterceptorBase, includeSubclasses: true);
                    count++;
                }

                // P1-22 & P1-23: CompMechWeatherController (both namespaces)
                patronWeatherAccess = RegisterWeatherController(
                    "CVNPatronAbilities.CompMechWeatherController",
                    "CVNPatronAbilities.CompProperties_MechWeatherController",
                    "mp_c2_cvn_patronWeatherAct",
                    "mp_c2_cvn_patronWeatherIdx");
                if (patronWeatherAccess != null)
                {
                    count++;
                    var tPatronW = AccessTools.TypeByName("CVNPatronAbilities.CompMechWeatherController");
                    var mPatronSpawn = tPatronW == null ? null : AccessTools.DeclaredMethod(tPatronW, "PostSpawnSetup", new[] { typeof(bool) });
                    if (mPatronSpawn != null)
                        Track2SMF.Patch(mPatronSpawn, me, prefix: nameof(PrePatronWeatherPostSpawn), prefixPriority: Priority.First, label: "WaveC2 CVN Patron CompMechWeatherController.PostSpawnSetup");
                }
                if (RegisterWeatherController(
                    "MechWeatherController.CompMechWeatherController",
                    "MechWeatherController.CompProperties_MechWeatherController",
                    "mp_c2_cvn_mechWeatherAct",
                    "mp_c2_cvn_mechWeatherIdx") != null)
                    count++;

                // P1-24: CVNPlantUtils.CompChangeAndReplace
                var tChange = AccessTools.TypeByName("CVNPlantUtils.CompChangeAndReplace");
                if (tChange != null)
                {
                    getIsProcessing = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tChange, "isProcessing"));
                    setIsProcessing = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tChange, "isProcessing"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tChange, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostChangeAndReplaceExpose),
                        label: "WaveC2 CVN CompChangeAndReplace.PostExposeData"))
                        count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "shunthewitch.cvnmechanoidwarfarecore: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "shunthewitch.cvnmechanoidwarfarecore init failed: " + e);
            }
        }

        private static bool RegisterHediffOnCondition(string typeName, string activeTag, string cdTag)
        {
            var t = AccessTools.TypeByName(typeName);
            if (t == null) return false;
            var acc = new CondAccess
            {
                GetActive = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "shouldActive")),
                SetActive = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "shouldActive")),
                GetCooldown = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "cooldown")),
                SetCooldown = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "cooldown")),
                ActiveTag = activeTag,
                CooldownTag = cdTag
            };
            FieldV2C2Dispatcher.RegisterHediffComp(t, inst =>
            {
                FieldV2C2Scribe.LookBool(inst, acc.GetActive, acc.SetActive, acc.ActiveTag, true);
                FieldV2C2Scribe.LookInt(inst, acc.GetCooldown, acc.SetCooldown, acc.CooldownTag, 0);
            });
            return true;
        }

        private static WeatherAccess RegisterWeatherController(string typeName, string propsTypeName, string activeTag, string idxTag)
        {
            var t = AccessTools.TypeByName(typeName);
            if (t == null) return null;
            var tProps = AccessTools.TypeByName(propsTypeName);
            var acc = new WeatherAccess
            {
                GetActive = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "IsWeatherActive")),
                SetActive = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "IsWeatherActive")),
                GetCurInfo = FastField.MakeGetter<object>(AccessTools.DeclaredField(t, "curWeatherInfoCached")),
                SetCurInfo = FastField.MakeSetter<object>(AccessTools.DeclaredField(t, "curWeatherInfoCached")),
                GetWeatherInfos = tProps == null ? null : FastField.MakeGetter<IList>(AccessTools.DeclaredField(tProps, "WeatherInfos")),
                ActiveTag = activeTag,
                IndexTag = idxTag
            };
            FieldV2C2Dispatcher.RegisterThingComp(t, inst => ExposeWeatherController(inst, acc));
            return acc;
        }

        private static void ExposeWeatherController(object inst, WeatherAccess acc)
        {
            FieldV2C2Scribe.LookBool(inst, acc.GetActive, acc.SetActive, acc.ActiveTag, false);
            if (acc.GetCurInfo == null || acc.SetCurInfo == null || acc.GetWeatherInfos == null || inst is not ThingComp tc || tc.props == null)
                return;

            var list = acc.GetWeatherInfos(tc.props);
            int idx = -1;
            if (Scribe.mode == LoadSaveMode.Saving && list != null)
            {
                var cur = acc.GetCurInfo(inst);
                if (cur != null)
                    idx = list.IndexOf(cur);
            }
            Scribe_Values.Look(ref idx, FieldV2C2Scribe.ResolveTag(inst, acc.IndexTag), -1);
            if (Scribe.mode == LoadSaveMode.LoadingVars && list != null && idx >= 0 && idx < list.Count)
                acc.SetCurInfo(inst, list[idx]);
        }

        private static bool PrePatronWeatherPostSpawn(object __instance, bool respawningAfterLoad)
        {
            // Class 4 P0-10: PostSpawnSetup unconditionally calls HediffMaker.MakeHediff(baseInActiveHediff) + AddHediff
            // even when respawningAfterLoad == true and IsWeatherActive == false, leaking a duplicate hediff + HediffID on every load.
            if (MP.IsInMultiplayer && respawningAfterLoad && __instance != null)
                return false;
            return true;
        }

        private static void PostLarvaExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getTickToHatch, setTickToHatch, "mp_c2_cvn_tickToHatch", 0);
        }

        private static void PostHiveFisherExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getTickTillNextFish, setTickTillNextFish, "mp_c2_cvn_tickTillNextFish", 0);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && getTickTillNextFish != null && setTickTillNextFish != null)
            {
                if (getTickTillNextFish(__instance) <= 0)
                {
                    int fallback = 1;
                    if (getFishingInterval != null && __instance is ThingComp tc && tc.props != null)
                        fallback = Math.Max(1, getFishingInterval(tc.props).min);
                    setTickTillNextFish(__instance, fallback);
                }
            }
        }

        private static void ExposeHandheldShield(object inst)
        {
            if (getShieldHp != null && setShieldHp != null)
            {
                float hp = getShieldHp(inst);
                Scribe_Values.Look(ref hp, FieldV2C2Scribe.ResolveTag(inst, "mp_c2_cvn_shieldHp"), -1f);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                    setShieldHp(inst, hp);
            }
            FieldV2C2Scribe.LookInt(inst, getShieldDmgTick, setShieldDmgTick, "mp_c2_cvn_shieldDmgTick", 0);

            if (Scribe.mode == LoadSaveMode.PostLoadInit && getShieldHp != null && setShieldHp != null && getShieldHp(inst) < 0f && inst is ThingComp tc && tc.props != null)
            {
                bool useItemHp = getShieldUseItemHp != null && getShieldUseItemHp(tc.props);
                if (useItemHp && tc.parent != null)
                    setShieldHp(inst, tc.parent.HitPoints);
                else if (getShieldMaxHp != null)
                    setShieldHp(inst, getShieldMaxHp(tc.props));
            }
        }

        private static void PostFunnelBitExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookBool(__instance, getFbWarmingUp, setFbWarmingUp, "mp_c2_fb_isWarmingUp", false);
            FieldV2C2Scribe.LookInt(__instance, getFbWarmupStart, setFbWarmupStart, "mp_c2_fb_warmupStart", 0);
            FieldV2C2Scribe.LookInt(__instance, getFbLastAtk, setFbLastAtk, "mp_c2_fb_lastAtkTick", 0);
            FieldV2C2Scribe.LookInt(__instance, getFbLastWorkHit, setFbLastWorkHit, "mp_c2_fb_lastWorkHit", -9999);
            FieldV2C2Scribe.LookInt(__instance, getFbWorkRr, setFbWorkRr, "mp_c2_fb_workRR", 0);

            LookIntArray(__instance, getFbNextWorkTicks, setFbNextWorkTicks, "mp_c2_fb_nextWorkTicks");
            LookIntArray(__instance, getFbWorkMisses, setFbWorkMisses, "mp_c2_fb_workMisses");
        }

        private static void LookIntArray(object inst, Func<object, int[]> get, Action<object, int[]> set, string tag)
        {
            if (get == null || set == null) return;
            List<int> list = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var arr = get(inst);
                if (arr != null)
                    list = new List<int>(arr);
            }
            Scribe_Collections.Look(ref list, FieldV2C2Scribe.ResolveTag(inst, tag), LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars && list != null)
                set(inst, list.ToArray());
        }

        private static void ExposeInterceptorBase(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getInterceptTicks, setInterceptTicks, "mp_c2_mst_interceptTicks", 0);
        }

        private static void PostChangeAndReplaceExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookBool(__instance, getIsProcessing, setIsProcessing, "mp_c2_cvn_isProcessing", false);
        }
    }

    // =========================================================================
    // 4. P0-07: erin.fluffyfauna — Comp_VisibleLitter
    // =========================================================================
    [MpCompatFor("erin.fluffyfauna")]
    internal class FieldV2C2FluffyFauna
    {
        private static Func<object, int> getTicksSinceUpdate, getLitterSize;
        private static Action<object, int> setTicksSinceUpdate, setLitterSize;
        private static Func<object, float> getPrevSeverity;
        private static Action<object, float> setPrevSeverity;

        private static Func<object> getScribeCacheInstance;
        private static Func<object, IList> getScribeCacheData;
        private static Func<object, int> getCachePawnId, getCacheLitterSize;

        public FieldV2C2FluffyFauna(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("ErinsFluffyFauna.Comp_VisibleLitter");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "erin.fluffyfauna: Comp_VisibleLitter not found");
                    return;
                }

                getTicksSinceUpdate = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "ticksSinceLastUpdate"));
                setTicksSinceUpdate = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "ticksSinceLastUpdate"));
                getLitterSize = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "litterSize"));
                setLitterSize = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "litterSize"));
                getPrevSeverity = FastField.MakeGetter<float>(AccessTools.DeclaredField(t, "prevSeverity"));
                setPrevSeverity = FastField.MakeSetter<float>(AccessTools.DeclaredField(t, "prevSeverity"));

                var tCache = AccessTools.TypeByName("ErinsFluffyFauna.ScribeCache");
                var tData = AccessTools.TypeByName("ErinsFluffyFauna.CacheData");
                if (tCache != null && tData != null)
                {
                    getScribeCacheInstance = FastField.MakeStaticGetter<object>(AccessTools.DeclaredField(tCache, "instance"));
                    getScribeCacheData = FastField.MakeGetter<IList>(AccessTools.DeclaredField(tCache, "data"));
                    getCachePawnId = FastField.MakeGetter<int>(AccessTools.DeclaredField(tData, "pawnId"));
                    getCacheLitterSize = FastField.MakeGetter<int>(AccessTools.DeclaredField(tData, "litterSize"));
                }

                FieldV2C2Dispatcher.RegisterThingComp(t, ExposeVisibleLitter);
                Log.Message(FieldV2C2Dispatcher.Tag + "erin.fluffyfauna: Comp_VisibleLitter active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "erin.fluffyfauna init failed: " + e);
            }
        }

        private static void ExposeVisibleLitter(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getTicksSinceUpdate, setTicksSinceUpdate, "mp_c2_eff_ticks", 99999999);
            FieldV2C2Scribe.LookInt(inst, getLitterSize, setLitterSize, "mp_c2_eff_litterSize", -1);
            FieldV2C2Scribe.LookFloat(inst, getPrevSeverity, setPrevSeverity, "mp_c2_eff_prevSev", 0f);

            if (Scribe.mode == LoadSaveMode.PostLoadInit && getLitterSize != null && setLitterSize != null && getLitterSize(inst) == -1
                && inst is ThingComp tc && tc.parent != null && getScribeCacheInstance != null && getScribeCacheData != null
                && getCachePawnId != null && getCacheLitterSize != null)
            {
                var cacheInst = getScribeCacheInstance();
                var data = cacheInst == null ? null : getScribeCacheData(cacheInst);
                if (data != null)
                {
                    int id = tc.parent.thingIDNumber;
                    for (int i = 0; i < data.Count; i++)
                    {
                        var entry = data[i];
                        if (entry != null && getCachePawnId(entry) == id)
                        {
                            int cachedSize = getCacheLitterSize(entry);
                            if (cachedSize != -1)
                                setLitterSize(inst, cachedSize);
                            break;
                        }
                    }
                }
            }
        }
    }

    // =========================================================================
    // 5. P0-08/31/32 & P1-29/30/31: lee4733.tyranid
    //    (CompTyrannofexRuptureCannon P1-32 skipped — owned by Wave B2)
    // =========================================================================
    public sealed class C2SavedFlameBurst : IExposable
    {
        public Pawn caster;
        public Vector3 origin;
        public Vector3 direction;
        public float range;
        public float halfAngle;
        public float damageAmount;
        public float armorPenetration;
        public float accuracyTouch;
        public float accuracyShort;
        public float accuracyMedium;
        public float accuracyLong;
        public float touchRange;
        public float shortRange;
        public float mediumRange;
        public float attachFireChance;
        public float fireSize;
        public int startTick;
        public int endTick;
        public int nextEmitTick;

        public void ExposeData()
        {
            Scribe_References.Look(ref caster, "caster");
            Scribe_Values.Look(ref origin, "origin");
            Scribe_Values.Look(ref direction, "direction");
            Scribe_Values.Look(ref range, "range", 0f);
            Scribe_Values.Look(ref halfAngle, "halfAngle", 0f);
            Scribe_Values.Look(ref damageAmount, "damageAmount", 0f);
            Scribe_Values.Look(ref armorPenetration, "armorPenetration", 0f);
            Scribe_Values.Look(ref accuracyTouch, "accuracyTouch", 0f);
            Scribe_Values.Look(ref accuracyShort, "accuracyShort", 0f);
            Scribe_Values.Look(ref accuracyMedium, "accuracyMedium", 0f);
            Scribe_Values.Look(ref accuracyLong, "accuracyLong", 0f);
            Scribe_Values.Look(ref touchRange, "touchRange", 0f);
            Scribe_Values.Look(ref shortRange, "shortRange", 0f);
            Scribe_Values.Look(ref mediumRange, "mediumRange", 0f);
            Scribe_Values.Look(ref attachFireChance, "attachFireChance", 0f);
            Scribe_Values.Look(ref fireSize, "fireSize", 0f);
            Scribe_Values.Look(ref startTick, "startTick", 0);
            Scribe_Values.Look(ref endTick, "endTick", 0);
            Scribe_Values.Look(ref nextEmitTick, "nextEmitTick", 0);
        }
    }

    [MpCompatFor("lee4733.tyranid")]
    internal class FieldV2C2Tyranid
    {
        // P0-08: CompLictorStealth
        private static Func<object, int> getLictorVisUntil, getLictorLastHostile;
        private static Action<object, int> setLictorVisUntil, setLictorLastHostile;
        private static Func<object, bool> getLictorCurInvis;
        private static Action<object, bool> setLictorCurInvis;
        private static MethodInfo mLictorTryBecomeVisible;
        private static object lictorPreserveVisibleTarget;

        // P0-31: HediffComp_CarnifexBuffAura
        private static Func<object, int> getCarnifexTick;
        private static Action<object, int> setCarnifexTick;

        // P0-32: Comp_TyranidWeaponAbilitySync
        private static Func<object, int> getNextWeaponAbilRecheck;
        private static Action<object, int> setNextWeaponAbilRecheck;

        // P1-29: CompBossleaperAmbush
        private sealed class BossleaperBox
        {
            public bool hasSaved;
            public int nextPrepareTick = -1;
            public List<Pawn> preparedPawns;
        }
        private static readonly ConditionalWeakTable<object, BossleaperBox> BossleaperBoxes = new ConditionalWeakTable<object, BossleaperBox>();
        private static Func<object, List<Pawn>> getBlPrepared;
        private static Action<object, List<Pawn>> setBlPrepared;
        private static Func<object, int> getBlNextPrepare;
        private static Action<object, int> setBlNextPrepare;

        // P1-30: CompTyranidMucolidSpore
        private static Func<object, int> getMucolidVisTick;
        private static Action<object, int> setMucolidVisTick;

        // P1-31: MapComponent_TyranidFlameVFX
        private sealed class FlameVfxBox
        {
            public bool hasSaved;
            public List<C2SavedFlameBurst> saved;
        }
        private static readonly ConditionalWeakTable<object, FlameVfxBox> FlameBoxes = new ConditionalWeakTable<object, FlameVfxBox>();
        private static Func<object, IList> getFlameBursts;
        private static Type tFlameBurst;
        private static MethodInfo mBuildDamageCellCache;
        private static Func<object, Pawn> getFbCaster;
        private static Action<object, Pawn> setFbCaster;
        private static Func<object, Vector3> getFbOrigin, getFbDirection;
        private static Action<object, Vector3> setFbOrigin, setFbDirection;
        private static Func<object, float> getFbRange, getFbHalfAngle, getFbDamage, getFbAp, getFbAccTouch, getFbAccShort, getFbAccMed, getFbAccLong, getFbTouchR, getFbShortR, getFbMedR, getFbFireChance, getFbFireSize;
        private static Action<object, float> setFbRange, setFbHalfAngle, setFbDamage, setFbAp, setFbAccTouch, setFbAccShort, setFbAccMed, setFbAccLong, setFbTouchR, setFbShortR, setFbMedR, setFbFireChance, setFbFireSize;
        private static Func<object, int> getFbStartTick, getFbEndTick, getFbNextEmitTick;
        private static Action<object, int> setFbStartTick, setFbEndTick, setFbNextEmitTick;

        public FieldV2C2Tyranid(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2Tyranid);
                int count = 0;

                // P0-08: Tyranid_Stealth.CompLictorStealth
                var tLictor = AccessTools.TypeByName("Tyranid_Stealth.CompLictorStealth");
                if (tLictor != null)
                {
                    getLictorVisUntil = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLictor, "visibleUntilTick"));
                    setLictorVisUntil = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLictor, "visibleUntilTick"));
                    getLictorLastHostile = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLictor, "lastHostileQualifiedTick"));
                    setLictorLastHostile = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLictor, "lastHostileQualifiedTick"));
                    getLictorCurInvis = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tLictor, "currentlyInvisible"));
                    setLictorCurInvis = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tLictor, "currentlyInvisible"));
                    mLictorTryBecomeVisible = AccessTools.DeclaredMethod(tLictor, "TryBecomeVisible", new[] { typeof(bool) });

                    FieldV2C2Dispatcher.RegisterThingComp(tLictor, ExposeLictorStealth);
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tLictor, "PostSpawnSetup", new[] { typeof(bool) }),
                        me,
                        prefix: nameof(PreLictorPostSpawn),
                        finalizer: nameof(FinLictorPostSpawn),
                        prefixPriority: Priority.First,
                        label: "WaveC2 Tyranid CompLictorStealth.PostSpawnSetup");
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tLictor, "TryBecomeInvisible", new[] { typeof(bool) }),
                        me,
                        prefix: nameof(PreLictorTryBecomeInvisible),
                        prefixPriority: Priority.First,
                        label: "WaveC2 Tyranid CompLictorStealth.TryBecomeInvisible");
                    Track2SMF.RegisterReset(() => lictorPreserveVisibleTarget = null);
                    count++;
                }

                // P0-31: CarnifexAbility.HediffComp_CarnifexBuffAura
                var tCarnifex = AccessTools.TypeByName("CarnifexAbility.HediffComp_CarnifexBuffAura");
                if (tCarnifex != null)
                {
                    getCarnifexTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tCarnifex, "tickCounter"));
                    setCarnifexTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tCarnifex, "tickCounter"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tCarnifex, ExposeCarnifexBuffAura);
                    Track2SMF.PatchPushPopRandMp(
                        AccessTools.DeclaredMethod(tCarnifex, "CompPostTick", new[] { typeof(float).MakeByRefType() }),
                        "WaveC2 Tyranid HediffComp_CarnifexBuffAura.CompPostTick");
                    count++;
                }

                // P0-32: Tyranid_WeaponAbilities.Comp_TyranidWeaponAbilitySync
                var tWepSync = AccessTools.TypeByName("Tyranid_WeaponAbilities.Comp_TyranidWeaponAbilitySync");
                if (tWepSync != null)
                {
                    getNextWeaponAbilRecheck = FastField.MakeGetter<int>(AccessTools.DeclaredField(tWepSync, "nextCombatAbilityRecheckTick"));
                    setNextWeaponAbilRecheck = FastField.MakeSetter<int>(AccessTools.DeclaredField(tWepSync, "nextCombatAbilityRecheckTick"));
                    FieldV2C2Dispatcher.RegisterThingComp(tWepSync, ExposeWeaponAbilitySync);
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tWepSync, "PostSpawnSetup", new[] { typeof(bool) }),
                        me,
                        prefix: nameof(PreWeaponSyncPostSpawn),
                        postfix: nameof(PostWeaponSyncPostSpawn),
                        label: "WaveC2 Tyranid Comp_TyranidWeaponAbilitySync.PostSpawnSetup");
                    count++;
                }

                // P1-29: Tyranid_Stealth.CompBossleaperAmbush
                var tBossleaper = AccessTools.TypeByName("Tyranid_Stealth.CompBossleaperAmbush");
                if (tBossleaper != null)
                {
                    getBlPrepared = FastField.MakeGetter<List<Pawn>>(AccessTools.DeclaredField(tBossleaper, "preparedIllusionPawns"));
                    setBlPrepared = FastField.MakeSetter<List<Pawn>>(AccessTools.DeclaredField(tBossleaper, "preparedIllusionPawns"));
                    getBlNextPrepare = FastField.MakeGetter<int>(AccessTools.DeclaredField(tBossleaper, "nextIllusionPrepareTick"));
                    setBlNextPrepare = FastField.MakeSetter<int>(AccessTools.DeclaredField(tBossleaper, "nextIllusionPrepareTick"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tBossleaper, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostBossleaperExpose),
                        label: "WaveC2 Tyranid CompBossleaperAmbush.PostExposeData"))
                        count++;
                }

                // P1-30: Tyranid_TyrannocyteRaid.CompTyranidMucolidSpore
                var tMucolid = AccessTools.TypeByName("Tyranid_TyrannocyteRaid.CompTyranidMucolidSpore");
                if (tMucolid != null)
                {
                    getMucolidVisTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMucolid, "lastFuseVisualTick"));
                    setMucolidVisTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tMucolid, "lastFuseVisualTick"));
                    Track2SMF.PatchPushPopRandMp(
                        AccessTools.DeclaredMethod(tMucolid, "SpawnFuseVisuals", new[] { typeof(Pawn), typeof(bool) }),
                        "WaveC2 Tyranid CompTyranidMucolidSpore.SpawnFuseVisuals");
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tMucolid, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostMucolidExpose),
                        label: "WaveC2 Tyranid CompTyranidMucolidSpore.PostExposeData"))
                        count++;
                }

                // P1-31: Tyranid_Mortar.MapComponent_TyranidFlameVFX
                var tFlameVfx = AccessTools.TypeByName("Tyranid_Mortar.MapComponent_TyranidFlameVFX");
                if (tFlameVfx != null)
                {
                    tFlameBurst = AccessTools.Inner(tFlameVfx, "FlameBurst");
                    getFlameBursts = FastField.MakeGetter<IList>(AccessTools.DeclaredField(tFlameVfx, "bursts"));
                    if (tFlameBurst != null && getFlameBursts != null)
                    {
                        mBuildDamageCellCache = AccessTools.DeclaredMethod(tFlameVfx, "BuildDamageCellCache", new[] { tFlameBurst, typeof(IntVec3) });
                        getFbCaster = FastField.MakeGetter<Pawn>(AccessTools.DeclaredField(tFlameBurst, "caster"));
                        setFbCaster = FastField.MakeSetter<Pawn>(AccessTools.DeclaredField(tFlameBurst, "caster"));
                        getFbOrigin = FastField.MakeGetter<Vector3>(AccessTools.DeclaredField(tFlameBurst, "origin"));
                        setFbOrigin = FastField.MakeSetter<Vector3>(AccessTools.DeclaredField(tFlameBurst, "origin"));
                        getFbDirection = FastField.MakeGetter<Vector3>(AccessTools.DeclaredField(tFlameBurst, "direction"));
                        setFbDirection = FastField.MakeSetter<Vector3>(AccessTools.DeclaredField(tFlameBurst, "direction"));
                        getFbRange = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "range"));
                        setFbRange = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "range"));
                        getFbHalfAngle = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "halfAngle"));
                        setFbHalfAngle = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "halfAngle"));
                        getFbDamage = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "damageAmount"));
                        setFbDamage = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "damageAmount"));
                        getFbAp = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "armorPenetration"));
                        setFbAp = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "armorPenetration"));
                        getFbAccTouch = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyTouch"));
                        setFbAccTouch = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyTouch"));
                        getFbAccShort = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyShort"));
                        setFbAccShort = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyShort"));
                        getFbAccMed = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyMedium"));
                        setFbAccMed = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyMedium"));
                        getFbAccLong = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyLong"));
                        setFbAccLong = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "accuracyLong"));
                        getFbTouchR = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "touchRange"));
                        setFbTouchR = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "touchRange"));
                        getFbShortR = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "shortRange"));
                        setFbShortR = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "shortRange"));
                        getFbMedR = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "mediumRange"));
                        setFbMedR = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "mediumRange"));
                        getFbFireChance = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "attachFireChance"));
                        setFbFireChance = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "attachFireChance"));
                        getFbFireSize = FastField.MakeGetter<float>(AccessTools.DeclaredField(tFlameBurst, "fireSize"));
                        setFbFireSize = FastField.MakeSetter<float>(AccessTools.DeclaredField(tFlameBurst, "fireSize"));
                        getFbStartTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFlameBurst, "startTick"));
                        setFbStartTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFlameBurst, "startTick"));
                        getFbEndTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFlameBurst, "endTick"));
                        setFbEndTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFlameBurst, "endTick"));
                        getFbNextEmitTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFlameBurst, "nextEmitTick"));
                        setFbNextEmitTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFlameBurst, "nextEmitTick"));

                        FieldV2C2Dispatcher.RegisterMapComponent(tFlameVfx, ExposeFlameVfx);
                        count++;
                    }
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "lee4733.tyranid: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "lee4733.tyranid init failed: " + e);
            }
        }

        private static void ExposeLictorStealth(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getLictorVisUntil, setLictorVisUntil, "mp_c2_tyr_visUntil", -1);
            FieldV2C2Scribe.LookInt(inst, getLictorLastHostile, setLictorLastHostile, "mp_c2_tyr_lastHostile", -999999);
            FieldV2C2Scribe.LookBool(inst, getLictorCurInvis, setLictorCurInvis, "mp_c2_tyr_curInvis", true);
        }

        private static void PreLictorPostSpawn(object __instance, bool respawningAfterLoad, out bool __state)
        {
            if (MP.IsInMultiplayer && respawningAfterLoad && __instance != null && getLictorCurInvis != null && !getLictorCurInvis(__instance))
            {
                lictorPreserveVisibleTarget = __instance;
                __state = true;
                return;
            }
            __state = false;
        }

        private static void FinLictorPostSpawn(object __instance, bool __state)
        {
            if (__state && ReferenceEquals(lictorPreserveVisibleTarget, __instance))
                lictorPreserveVisibleTarget = null;
        }

        private static bool PreLictorTryBecomeInvisible(object __instance, bool instant, ref bool __result)
        {
            if (MP.IsInMultiplayer && __instance != null && ReferenceEquals(lictorPreserveVisibleTarget, __instance) && mLictorTryBecomeVisible != null)
            {
                __result = (bool)mLictorTryBecomeVisible.Invoke(__instance, new object[] { instant });
                return false;
            }
            return true;
        }

        private static void ExposeCarnifexBuffAura(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getCarnifexTick, setCarnifexTick, "mp_c2_tyr_carnifexTick", 0);
        }

        private static void ExposeWeaponAbilitySync(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getNextWeaponAbilRecheck, setNextWeaponAbilRecheck, "mp_c2_tyr_nextWepAbilTick", -1);
        }

        private static void PreWeaponSyncPostSpawn(object __instance, bool respawningAfterLoad, out int __state)
        {
            if (MP.IsInMultiplayer && respawningAfterLoad && __instance != null && getNextWeaponAbilRecheck != null)
                __state = getNextWeaponAbilRecheck(__instance);
            else
                __state = -1;
        }

        private static void PostWeaponSyncPostSpawn(object __instance, bool respawningAfterLoad, int __state)
        {
            if (MP.IsInMultiplayer && respawningAfterLoad && __state >= 0 && __instance != null && setNextWeaponAbilRecheck != null)
                setNextWeaponAbilRecheck(__instance, __state);
        }

        private static void PostBossleaperExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || getBlPrepared == null || setBlPrepared == null) return;
            var box = BossleaperBoxes.GetOrCreateValue(__instance);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.nextPrepareTick = getBlNextPrepare != null ? getBlNextPrepare(__instance) : -1;
                box.preparedPawns = new List<Pawn>();
                var live = getBlPrepared(__instance);
                if (live != null)
                {
                    var worldPawns = Find.WorldPawns;
                    for (int i = 0; i < live.Count; i++)
                    {
                        var p = live[i];
                        if (p != null && !p.Destroyed && !p.Discarded && !p.Spawned && (worldPawns == null || !worldPawns.Contains(p)))
                            box.preparedPawns.Add(p);
                    }
                }
            }

            Scribe_Values.Look(ref box.hasSaved, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_tyr_blSaved"), false);
            Scribe_Values.Look(ref box.nextPrepareTick, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_tyr_blNextPrep"), -1);
            Scribe_Collections.Look(ref box.preparedPawns, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_tyr_blPrepPawns"), LookMode.Deep);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.preparedPawns = null;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    var restored = box.preparedPawns ?? new List<Pawn>();
                    restored.RemoveAll(p => p == null || p.Destroyed);
                    setBlPrepared(__instance, restored);
                    setBlNextPrepare?.Invoke(__instance, box.nextPrepareTick);
                }
                box.preparedPawns = null;
                box.hasSaved = false;
            }
        }

        private static void PostMucolidExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getMucolidVisTick, setMucolidVisTick, "mp_c2_tyr_mucolidVisTick", -9999);
        }

        private static void ExposeFlameVfx(object inst)
        {
            if (getFlameBursts == null || tFlameBurst == null) return;
            var box = FlameBoxes.GetOrCreateValue(inst);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.saved = new List<C2SavedFlameBurst>();
                var live = getFlameBursts(inst);
                if (live != null)
                {
                    for (int i = 0; i < live.Count; i++)
                    {
                        var b = live[i];
                        if (b == null) continue;
                        var caster = getFbCaster(b);
                        if (caster != null && (caster.Destroyed || caster.Discarded)) continue;
                        box.saved.Add(new C2SavedFlameBurst
                        {
                            caster = caster,
                            origin = getFbOrigin(b),
                            direction = getFbDirection(b),
                            range = getFbRange(b),
                            halfAngle = getFbHalfAngle(b),
                            damageAmount = getFbDamage(b),
                            armorPenetration = getFbAp(b),
                            accuracyTouch = getFbAccTouch(b),
                            accuracyShort = getFbAccShort(b),
                            accuracyMedium = getFbAccMed(b),
                            accuracyLong = getFbAccLong(b),
                            touchRange = getFbTouchR(b),
                            shortRange = getFbShortR(b),
                            mediumRange = getFbMedR(b),
                            attachFireChance = getFbFireChance(b),
                            fireSize = getFbFireSize(b),
                            startTick = getFbStartTick(b),
                            endTick = getFbEndTick(b),
                            nextEmitTick = getFbNextEmitTick(b)
                        });
                    }
                }
            }

            Scribe_Values.Look(ref box.hasSaved, "mp_c2_tyr_flameSaved", false);
            Scribe_Collections.Look(ref box.saved, "mp_c2_tyr_flameBursts", LookMode.Deep);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.saved = null;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    var live = getFlameBursts(inst);
                    if (live != null)
                    {
                        live.Clear();
                        if (box.saved != null)
                        {
                            for (int i = 0; i < box.saved.Count; i++)
                            {
                                var sb = box.saved[i];
                                if (sb == null) continue;
                                var b = Activator.CreateInstance(tFlameBurst, nonPublic: true);
                                setFbCaster(b, sb.caster);
                                setFbOrigin(b, sb.origin);
                                setFbDirection(b, sb.direction);
                                setFbRange(b, sb.range);
                                setFbHalfAngle(b, sb.halfAngle);
                                setFbDamage(b, sb.damageAmount);
                                setFbAp(b, sb.armorPenetration);
                                setFbAccTouch(b, sb.accuracyTouch);
                                setFbAccShort(b, sb.accuracyShort);
                                setFbAccMed(b, sb.accuracyMedium);
                                setFbAccLong(b, sb.accuracyLong);
                                setFbTouchR(b, sb.touchRange);
                                setFbShortR(b, sb.shortRange);
                                setFbMedR(b, sb.mediumRange);
                                setFbFireChance(b, sb.attachFireChance);
                                setFbFireSize(b, sb.fireSize);
                                setFbStartTick(b, sb.startTick);
                                setFbEndTick(b, sb.endTick);
                                setFbNextEmitTick(b, sb.nextEmitTick);
                                mBuildDamageCellCache?.Invoke(null, new object[] { b, sb.caster?.Position ?? IntVec3.Zero });
                                live.Add(b);
                            }
                        }
                    }
                }
                box.saved = null;
                box.hasSaved = false;
            }
        }
    }

    // =========================================================================
    // 6. P0-09: veterano.mythicages.megafaunabestiary — CompPackInstinct
    // =========================================================================
    [MpCompatFor("veterano.mythicages.megafaunabestiary")]
    internal class FieldV2C2MythicAges
    {
        private static Func<object, int> getNextPack, getNextAttack, getNextGather;
        private static Action<object, int> setNextPack, setNextAttack, setNextGather;

        public FieldV2C2MythicAges(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MythicAges.CompPackInstinct");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "veterano.mythicages.megafaunabestiary: CompPackInstinct not found");
                    return;
                }

                getNextPack = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "nextPackCheckTick"));
                setNextPack = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "nextPackCheckTick"));
                getNextAttack = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "nextAttackCheckTick"));
                setNextAttack = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "nextAttackCheckTick"));
                getNextGather = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "nextAllowedGatherRetargetTick"));
                setNextGather = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "nextAllowedGatherRetargetTick"));

                FieldV2C2Dispatcher.RegisterThingComp(t, ExposePackInstinct);
                Log.Message(FieldV2C2Dispatcher.Tag + "veterano.mythicages.megafaunabestiary: CompPackInstinct active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "veterano.mythicages.megafaunabestiary init failed: " + e);
            }
        }

        private static void ExposePackInstinct(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getNextPack, setNextPack, "mp_c2_ma_nextPack", -1);
            FieldV2C2Scribe.LookInt(inst, getNextAttack, setNextAttack, "mp_c2_ma_nextAtk", -1);
            FieldV2C2Scribe.LookInt(inst, getNextGather, setNextGather, "mp_c2_ma_nextGather", 0);
        }
    }

    // =========================================================================
    // 7. P0-10/11/12 & P1-13/14: tarantio85.medievalsonganddance — Minstrels
    // =========================================================================
    [MpCompatFor("tarantio85.medievalsonganddance")]
    internal class FieldV2C2Minstrels
    {
        // P0-10/11: JobDriver_PlayInstrument (+ JobDriver_PerformAtBandSpot / JobDriver_PlayGoldenHarp)
        private static Func<object, int> getPlayLastTick, getPlayAudCheck, getPlayNextNote, getPlayArrived, getPlayHeld, getPlayPlayed;
        private static Action<object, int> setPlayLastTick, setPlayAudCheck, setPlayNextNote, setPlayArrived, setPlayHeld, setPlayPlayed;
        private static Func<object, bool> getPlayPerforming;
        private static Action<object, bool> setPlayPerforming;
        private static Func<object, IntVec3> getPlayAudCenter;
        private static Action<object, IntVec3> setPlayAudCenter;
        private static Action<object, object> setPlayRegisteredIn;
        private static MethodInfo mAudienceFor;
        private static Action<object, object> callAudienceRegister;

        // P0-12: JobDriver_SingAlong
        private static Func<object, bool> getSingSinging;
        private static Action<object, bool> setSingSinging;
        private static Func<object, int> getSingLastTick, getSingNextNote;
        private static Action<object, int> setSingLastTick, setSingNextNote;

        // P1-13: JobDriver_PlayFestivalDrum
        private static Func<object, int> getDrumNextStrike, getDrumAloneTicks;
        private static Action<object, int> setDrumNextStrike, setDrumAloneTicks;

        // P1-14: JobDriver_BardTellStory
        private static Func<object, bool> getBardTelling;
        private static Action<object, bool> setBardTelling;
        private static Func<object, int> getBardNextTale;
        private static Action<object, int> setBardNextTale;

        public FieldV2C2Minstrels(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2Minstrels);
                int count = 0;

                // P0-10/11: Minstrels.JobDriver_PlayInstrument
                var tPlay = AccessTools.TypeByName("Minstrels.JobDriver_PlayInstrument");
                if (tPlay != null)
                {
                    getPlayLastTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPlay, "lastTick"));
                    setPlayLastTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPlay, "lastTick"));
                    getPlayAudCheck = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPlay, "ticksToAudienceCheck"));
                    setPlayAudCheck = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPlay, "ticksToAudienceCheck"));
                    getPlayPerforming = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tPlay, "performing"));
                    setPlayPerforming = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tPlay, "performing"));
                    getPlayNextNote = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPlay, "ticksToNextNote"));
                    setPlayNextNote = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPlay, "ticksToNextNote"));
                    getPlayArrived = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPlay, "arrivedTick"));
                    setPlayArrived = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPlay, "arrivedTick"));
                    getPlayHeld = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPlay, "heldTicks"));
                    setPlayHeld = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPlay, "heldTicks"));
                    getPlayPlayed = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPlay, "playedTicks"));
                    setPlayPlayed = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPlay, "playedTicks"));
                    getPlayAudCenter = FastField.MakeGetter<IntVec3>(AccessTools.DeclaredField(tPlay, "audienceCenter"));
                    setPlayAudCenter = FastField.MakeSetter<IntVec3>(AccessTools.DeclaredField(tPlay, "audienceCenter"));
                    setPlayRegisteredIn = FastField.MakeSetter<object>(AccessTools.DeclaredField(tPlay, "registeredIn"));

                    var tAudience = AccessTools.TypeByName("Minstrels.MapComponent_MusicAudience");
                    if (tAudience != null)
                    {
                        mAudienceFor = AccessTools.DeclaredMethod(tAudience, "For", new[] { typeof(Map) });
                        var mReg = AccessTools.DeclaredMethod(tAudience, "Register", new[] { tPlay });
                        if (mReg != null)
                            callAudienceRegister = FastField.MakeInstanceAction1<object>(mReg);
                    }

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tPlay, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostPlayInstrumentExpose),
                        label: "WaveC2 Minstrels JobDriver_PlayInstrument.ExposeData"))
                        count++;
                }

                // P0-12: Minstrels.JobDriver_SingAlong
                var tSing = AccessTools.TypeByName("Minstrels.JobDriver_SingAlong");
                if (tSing != null)
                {
                    getSingSinging = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tSing, "singing"));
                    setSingSinging = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tSing, "singing"));
                    getSingLastTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSing, "lastTick"));
                    setSingLastTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSing, "lastTick"));
                    getSingNextNote = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSing, "nextNote"));
                    setSingNextNote = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSing, "nextNote"));
                    FieldV2C2Dispatcher.RegisterJobDriver(tSing, ExposeSingAlong);
                    count++;
                }

                // P1-13: Minstrels.JobDriver_PlayFestivalDrum
                var tDrum = AccessTools.TypeByName("Minstrels.JobDriver_PlayFestivalDrum");
                if (tDrum != null)
                {
                    getDrumNextStrike = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDrum, "nextStrike"));
                    setDrumNextStrike = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDrum, "nextStrike"));
                    getDrumAloneTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDrum, "aloneTicks"));
                    setDrumAloneTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDrum, "aloneTicks"));
                    FieldV2C2Dispatcher.RegisterJobDriver(tDrum, ExposeFestivalDrum);
                    count++;
                }

                // P1-14: Minstrels.JobDriver_BardTellStory
                var tBard = AccessTools.TypeByName("Minstrels.JobDriver_BardTellStory");
                if (tBard != null)
                {
                    getBardTelling = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tBard, "telling"));
                    setBardTelling = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tBard, "telling"));
                    getBardNextTale = FastField.MakeGetter<int>(AccessTools.DeclaredField(tBard, "nextTaleTick"));
                    setBardNextTale = FastField.MakeSetter<int>(AccessTools.DeclaredField(tBard, "nextTaleTick"));
                    FieldV2C2Dispatcher.RegisterJobDriver(tBard, ExposeBardTellStory);
                    count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "tarantio85.medievalsonganddance: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "tarantio85.medievalsonganddance init failed: " + e);
            }
        }

        private static void PostPlayInstrumentExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getPlayLastTick, setPlayLastTick, "mp_c2_msd_lastTick", -1);
            FieldV2C2Scribe.LookInt(__instance, getPlayAudCheck, setPlayAudCheck, "mp_c2_msd_audCheck", 0);
            FieldV2C2Scribe.LookBool(__instance, getPlayPerforming, setPlayPerforming, "mp_c2_msd_performing", false);
            FieldV2C2Scribe.LookInt(__instance, getPlayNextNote, setPlayNextNote, "mp_c2_msd_nextNote", 0);
            FieldV2C2Scribe.LookInt(__instance, getPlayArrived, setPlayArrived, "mp_c2_msd_arrivedTick", -1);
            FieldV2C2Scribe.LookInt(__instance, getPlayHeld, setPlayHeld, "mp_c2_msd_heldTicks", 0);
            FieldV2C2Scribe.LookInt(__instance, getPlayPlayed, setPlayPlayed, "mp_c2_msd_playedTicks", 0);
            FieldV2C2Scribe.LookIntVec3(__instance, getPlayAudCenter, setPlayAudCenter, "mp_c2_msd_audCenter", IntVec3.Invalid);

            if (Scribe.mode == LoadSaveMode.PostLoadInit && getPlayPerforming != null && getPlayPerforming(__instance)
                && __instance is JobDriver jd && jd.pawn?.Map != null && mAudienceFor != null)
            {
                var aud = mAudienceFor.Invoke(null, new object[] { jd.pawn.Map });
                if (aud != null)
                {
                    setPlayRegisteredIn?.Invoke(__instance, aud);
                    callAudienceRegister?.Invoke(aud, __instance);
                }
            }
        }

        private static void ExposeSingAlong(object inst)
        {
            FieldV2C2Scribe.LookBool(inst, getSingSinging, setSingSinging, "mp_c2_msd_singing", false);
            FieldV2C2Scribe.LookInt(inst, getSingLastTick, setSingLastTick, "mp_c2_msd_singLastTick", -1);
            FieldV2C2Scribe.LookInt(inst, getSingNextNote, setSingNextNote, "mp_c2_msd_singNextNote", 0);
        }

        private static void ExposeFestivalDrum(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getDrumNextStrike, setDrumNextStrike, "mp_c2_msd_drumNextStrike", 0);
            FieldV2C2Scribe.LookInt(inst, getDrumAloneTicks, setDrumAloneTicks, "mp_c2_msd_drumAloneTicks", 0);
        }

        private static void ExposeBardTellStory(object inst)
        {
            FieldV2C2Scribe.LookBool(inst, getBardTelling, setBardTelling, "mp_c2_msd_bardTelling", false);
            FieldV2C2Scribe.LookInt(inst, getBardNextTale, setBardNextTale, "mp_c2_msd_bardNextTale", 0);
        }
    }

    // =========================================================================
    // 8. P0-14: ceteam.combatextended — CompTacticalManager
    //    (CompSuppressable P0-13 skipped — owned by Wave B2)
    // =========================================================================
    [MpCompatFor("ceteam.combatextended")]
    internal class FieldV2C2CombatExtended
    {
        private sealed class TacticalBox
        {
            public bool hasSaved;
            public List<Pawn> targetedByCache;
            public List<Pawn> targetedByEnemyCache;
            public List<Pawn> targetedByWeakPawns;
        }
        private static readonly ConditionalWeakTable<object, TacticalBox> TacticalBoxes = new ConditionalWeakTable<object, TacticalBox>();

        private static Func<object, int> getCounter, getTargetedByTick, getTargetedByEnemyTick;
        private static Action<object, int> setCounter, setTargetedByTick, setTargetedByEnemyTick;
        private static Func<object, List<Pawn>> getTargetedByCache, getTargetedByEnemyCache;
        private static Action<object, List<Pawn>> setTargetedByCache, setTargetedByEnemyCache;
        private static Func<object, List<Verse.WeakReference<Pawn>>> getTargetedBy;
        private static Action<object, List<Verse.WeakReference<Pawn>>> setTargetedBy;

        public FieldV2C2CombatExtended(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("CombatExtended.CompTacticalManager");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "ceteam.combatextended: CompTacticalManager not found");
                    return;
                }

                getCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "_counter"));
                setCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "_counter"));
                getTargetedByTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "_targetedByTick"));
                setTargetedByTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "_targetedByTick"));
                getTargetedByEnemyTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "_targetedByEnemyTick"));
                setTargetedByEnemyTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "_targetedByEnemyTick"));
                getTargetedByCache = FastField.MakeGetter<List<Pawn>>(AccessTools.DeclaredField(t, "_targetedByCache"));
                setTargetedByCache = FastField.MakeSetter<List<Pawn>>(AccessTools.DeclaredField(t, "_targetedByCache"));
                getTargetedByEnemyCache = FastField.MakeGetter<List<Pawn>>(AccessTools.DeclaredField(t, "_targetedByEnemyCache"));
                setTargetedByEnemyCache = FastField.MakeSetter<List<Pawn>>(AccessTools.DeclaredField(t, "_targetedByEnemyCache"));
                getTargetedBy = FastField.MakeGetter<List<Verse.WeakReference<Pawn>>>(AccessTools.DeclaredField(t, "targetedBy"));
                setTargetedBy = FastField.MakeSetter<List<Verse.WeakReference<Pawn>>>(AccessTools.DeclaredField(t, "targetedBy"));

                bool ok = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "PostExposeData", Type.EmptyTypes),
                    typeof(FieldV2C2CombatExtended),
                    postfix: nameof(PostTacticalManagerExpose),
                    label: "WaveC2 CE CompTacticalManager.PostExposeData");
                Log.Message(FieldV2C2Dispatcher.Tag + "ceteam.combatextended: CompTacticalManager=" + ok);
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "ceteam.combatextended init failed: " + e);
            }
        }

        private static void PostTacticalManagerExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;

            FieldV2C2Scribe.LookInt(__instance, getCounter, setCounter, "mp_c2_ce_tacCounter", 0);
            FieldV2C2Scribe.LookInt(__instance, getTargetedByTick, setTargetedByTick, "mp_c2_ce_tgtByTick", -1);
            FieldV2C2Scribe.LookInt(__instance, getTargetedByEnemyTick, setTargetedByEnemyTick, "mp_c2_ce_tgtEnemyTick", -1);

            var box = TacticalBoxes.GetOrCreateValue(__instance);
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.targetedByCache = FieldV2C2Scribe.CopyLivePawns(getTargetedByCache?.Invoke(__instance));
                box.targetedByEnemyCache = FieldV2C2Scribe.CopyLivePawns(getTargetedByEnemyCache?.Invoke(__instance));
                box.targetedByWeakPawns = new List<Pawn>();
                var weakList = getTargetedBy?.Invoke(__instance);
                if (weakList != null)
                {
                    for (int i = 0; i < weakList.Count; i++)
                    {
                        var p = weakList[i]?.Target;
                        if (p != null && !p.Destroyed && !p.Discarded)
                            box.targetedByWeakPawns.Add(p);
                    }
                }
            }

            Scribe_Values.Look(ref box.hasSaved, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_ce_tacSaved"), false);
            Scribe_Collections.Look(ref box.targetedByCache, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_ce_tgtByCache"), LookMode.Reference);
            Scribe_Collections.Look(ref box.targetedByEnemyCache, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_ce_tgtEnemyCache"), LookMode.Reference);
            Scribe_Collections.Look(ref box.targetedByWeakPawns, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_ce_tgtByWeak"), LookMode.Reference);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.targetedByCache = null;
                box.targetedByEnemyCache = null;
                box.targetedByWeakPawns = null;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    var cache = box.targetedByCache ?? new List<Pawn>();
                    cache.RemoveAll(p => p == null);
                    setTargetedByCache?.Invoke(__instance, cache);

                    var enemyCache = box.targetedByEnemyCache ?? new List<Pawn>();
                    enemyCache.RemoveAll(p => p == null);
                    setTargetedByEnemyCache?.Invoke(__instance, enemyCache);

                    var rebuiltWeak = new List<Verse.WeakReference<Pawn>>();
                    if (box.targetedByWeakPawns != null)
                    {
                        for (int i = 0; i < box.targetedByWeakPawns.Count; i++)
                        {
                            var p = box.targetedByWeakPawns[i];
                            if (p != null)
                                rebuiltWeak.Add(new Verse.WeakReference<Pawn>(p));
                        }
                    }
                    setTargetedBy?.Invoke(__instance, rebuiltWeak);
                }
                box.targetedByCache = null;
                box.targetedByEnemyCache = null;
                box.targetedByWeakPawns = null;
                box.hasSaved = false;
            }
        }
    }

    // =========================================================================
    // 9. P0-17/18 & P1-01..06: oskarpotocki.vanillafactionsexpanded.core
    // =========================================================================
    [MpCompatFor("oskarpotocki.vanillafactionsexpanded.core")]
    internal class FieldV2C2VefCore
    {
        // P0-17: PipeSystem.PipeNetManager + PipeNetMaker
        private static Func<object, IList> getPipeNets;
        private static Func<object, int> getPipeNetsCount;
        private static Func<object, int> getPipeNetNextTick;
        private static Action<object, int> setPipeNetNextTick;
        private static Action<object> callPipeSystemTick;

        // P0-18: PipeSystem.CompSpillWhenDamaged
        private static Func<object, int> getSpillAtTick;
        private static Action<object, int> setSpillAtTick;

        // P1-01: PipeSystem.CompAdvancedResourceProcessor
        private static Func<object, int> getArpNoPower, getArpNoLight, getArpNoWeather, getArpNoTemp;
        private static Action<object, int> setArpNoPower, setArpNoLight, setArpNoWeather, setArpNoTemp;

        // P1-02: AnimalBehaviours.Comp_FactionAfterHealthLoss
        private static Func<object, int> getFacLossTick;
        private static Action<object, int> setFacLossTick;
        private static Func<object, bool> getFacLossOnce;
        private static Action<object, bool> setFacLossOnce;

        // P1-03: VEF.AnimalBehaviours.CompTerrainChanger
        private static Func<object, int> getExtraFert;
        private static Action<object, int> setExtraFert;

        // P1-04: VEF.AnimalBehaviours.HediffComp_Ability
        private static Func<object, int> getHediffAbilityTick;
        private static Action<object, int> setHediffAbilityTick;
        private static MethodInfo mAddAbilityUsingAnimal;

        // P1-05: VEF.Apparels.CompShieldField
        private static Func<object, int> getShieldLastAbsorb;
        private static Action<object, int> setShieldLastAbsorb;

        // P1-06: VEF.Weapons.CompHomingProjectile
        private static Func<object, bool> getHomingIsOffset;
        private static Action<object, bool> setHomingIsOffset;
        private static Func<object, Vector3> getHomingHeading;
        private static Action<object, Vector3> setHomingHeading;
        private static Func<object, int> getHomingTicksAlive;
        private static Action<object, int> setHomingTicksAlive;

        public FieldV2C2VefCore(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2VefCore);
                int count = 0;

                // P0-17: PipeSystem.PipeNetManager & PipeNetMaker
                var tMgr = AccessTools.TypeByName("PipeSystem.PipeNetManager");
                var tNet = AccessTools.TypeByName("PipeSystem.PipeNet");
                var tMaker = AccessTools.TypeByName("PipeSystem.PipeNetMaker");
                if (tMgr != null && tNet != null)
                {
                    getPipeNets = FastField.MakeGetter<IList>(AccessTools.DeclaredField(tMgr, "pipeNets"));
                    getPipeNetsCount = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMgr, "pipeNetsCount"));
                    getPipeNetNextTick = FastField.MakeInstanceFunc0<int>(AccessTools.PropertyGetter(tNet, "NextTick"));
                    setPipeNetNextTick = FastField.MakeInstanceAction1<int>(AccessTools.PropertySetter(tNet, "NextTick"));
                    callPipeSystemTick = FastField.MakeInstanceVoid0(AccessTools.DeclaredMethod(tNet, "PipeSystemTick", Type.EmptyTypes));

                    if (getPipeNets != null && getPipeNetsCount != null && getPipeNetNextTick != null && setPipeNetNextTick != null && callPipeSystemTick != null)
                    {
                        if (Track2SMF.Patch(
                            AccessTools.DeclaredMethod(tMgr, "MapComponentTick", Type.EmptyTypes),
                            me,
                            prefix: nameof(PrePipeNetManagerTick),
                            prefixPriority: Priority.First,
                            label: "WaveC2 VEF PipeNetManager.MapComponentTick grid"))
                            count++;

                        if (tMaker != null)
                            Track2SMF.Patch(
                                AccessTools.DeclaredMethod(tMaker, "MakePipeNet"),
                                me,
                                postfix: nameof(PostMakePipeNet),
                                label: "WaveC2 VEF PipeNetMaker.MakePipeNet grid");
                    }
                }

                // P0-18: PipeSystem.CompSpillWhenDamaged
                var tSpill = AccessTools.TypeByName("PipeSystem.CompSpillWhenDamaged");
                if (tSpill != null)
                {
                    getSpillAtTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSpill, "atTick"));
                    setSpillAtTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSpill, "atTick"));
                    FieldV2C2Dispatcher.RegisterThingComp(tSpill, ExposeSpillWhenDamaged);
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tSpill, "PostSpawnSetup", new[] { typeof(bool) }),
                        me,
                        prefix: nameof(PreSpillPostSpawn),
                        postfix: nameof(PostSpillPostSpawn),
                        label: "WaveC2 VEF CompSpillWhenDamaged.PostSpawnSetup");
                    count++;
                }

                // P1-01: PipeSystem.CompAdvancedResourceProcessor
                var tArp = AccessTools.TypeByName("PipeSystem.CompAdvancedResourceProcessor");
                if (tArp != null)
                {
                    getArpNoPower = FastField.MakeGetter<int>(AccessTools.DeclaredField(tArp, "noPowerDestructionCounter"));
                    setArpNoPower = FastField.MakeSetter<int>(AccessTools.DeclaredField(tArp, "noPowerDestructionCounter"));
                    getArpNoLight = FastField.MakeGetter<int>(AccessTools.DeclaredField(tArp, "noGoodLightDestructionCounter"));
                    setArpNoLight = FastField.MakeSetter<int>(AccessTools.DeclaredField(tArp, "noGoodLightDestructionCounter"));
                    getArpNoWeather = FastField.MakeGetter<int>(AccessTools.DeclaredField(tArp, "noGoodWeatherDestructionCounter"));
                    setArpNoWeather = FastField.MakeSetter<int>(AccessTools.DeclaredField(tArp, "noGoodWeatherDestructionCounter"));
                    getArpNoTemp = FastField.MakeGetter<int>(AccessTools.DeclaredField(tArp, "noGoodTempDestructionCounter"));
                    setArpNoTemp = FastField.MakeSetter<int>(AccessTools.DeclaredField(tArp, "noGoodTempDestructionCounter"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tArp, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostArpExpose),
                        label: "WaveC2 VEF CompAdvancedResourceProcessor.PostExposeData"))
                        count++;
                }

                // P1-02: AnimalBehaviours.Comp_FactionAfterHealthLoss
                var tFacLoss = AccessTools.TypeByName("AnimalBehaviours.Comp_FactionAfterHealthLoss");
                if (tFacLoss != null)
                {
                    getFacLossTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFacLoss, "tickCounter"));
                    setFacLossTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFacLoss, "tickCounter"));
                    getFacLossOnce = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tFacLoss, "SetFactionOnce"));
                    setFacLossOnce = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tFacLoss, "SetFactionOnce"));
                    FieldV2C2Dispatcher.RegisterThingComp(tFacLoss, ExposeFactionAfterHealthLoss);
                    count++;
                }

                // P1-03: VEF.AnimalBehaviours.CompTerrainChanger
                var tTerrain = AccessTools.TypeByName("VEF.AnimalBehaviours.CompTerrainChanger");
                if (tTerrain != null)
                {
                    getExtraFert = FastField.MakeGetter<int>(AccessTools.DeclaredField(tTerrain, "extraFertCounter"));
                    setExtraFert = FastField.MakeSetter<int>(AccessTools.DeclaredField(tTerrain, "extraFertCounter"));
                    FieldV2C2Dispatcher.RegisterThingComp(tTerrain, ExposeTerrainChanger);
                    count++;
                }

                // P1-04: VEF.AnimalBehaviours.HediffComp_Ability
                var tHediffAbil = AccessTools.TypeByName("VEF.AnimalBehaviours.HediffComp_Ability");
                if (tHediffAbil != null)
                {
                    getHediffAbilityTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tHediffAbil, "tickCounter"));
                    setHediffAbilityTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tHediffAbil, "tickCounter"));
                    var tStaticCols = AccessTools.TypeByName("VEF.AnimalBehaviours.StaticCollectionsClass");
                    if (tStaticCols != null)
                        mAddAbilityUsingAnimal = AccessTools.DeclaredMethod(tStaticCols, "AddAbilityUsingAnimalToList", new[] { typeof(Pawn) });
                    FieldV2C2Dispatcher.RegisterHediffComp(tHediffAbil, ExposeHediffAbility);
                    count++;
                }

                // P1-05: VEF.Apparels.CompShieldField
                var tShieldField = AccessTools.TypeByName("VEF.Apparels.CompShieldField");
                if (tShieldField != null)
                {
                    getShieldLastAbsorb = FastField.MakeGetter<int>(AccessTools.DeclaredField(tShieldField, "lastAbsorbDamageTick"));
                    setShieldLastAbsorb = FastField.MakeSetter<int>(AccessTools.DeclaredField(tShieldField, "lastAbsorbDamageTick"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tShieldField, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostShieldFieldExpose),
                        label: "WaveC2 VEF CompShieldField.PostExposeData"))
                        count++;
                }

                // P1-06: VEF.Weapons.CompHomingProjectile
                var tHoming = AccessTools.TypeByName("VEF.Weapons.CompHomingProjectile");
                if (tHoming != null)
                {
                    getHomingIsOffset = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tHoming, "isOffset"));
                    setHomingIsOffset = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tHoming, "isOffset"));
                    getHomingHeading = FastField.MakeGetter<Vector3>(AccessTools.DeclaredField(tHoming, "smartHeading"));
                    setHomingHeading = FastField.MakeSetter<Vector3>(AccessTools.DeclaredField(tHoming, "smartHeading"));
                    getHomingTicksAlive = FastField.MakeGetter<int>(AccessTools.DeclaredField(tHoming, "smartTicksAlive"));
                    setHomingTicksAlive = FastField.MakeSetter<int>(AccessTools.DeclaredField(tHoming, "smartTicksAlive"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tHoming, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostHomingExpose),
                        label: "WaveC2 VEF CompHomingProjectile.PostExposeData"))
                        count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "oskarpotocki.vanillafactionsexpanded.core: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "oskarpotocki.vanillafactionsexpanded.core init failed: " + e);
            }
        }

        private static void PostMakePipeNet(object __result)
        {
            if (!MP.IsInMultiplayer || __result == null || Find.TickManager == null || setPipeNetNextTick == null) return;
            int ticksGame = Find.TickManager.TicksGame;
            setPipeNetNextTick(__result, ((ticksGame / 100) + 1) * 100);
        }

        private static bool PrePipeNetManagerTick(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var nets = getPipeNets(__instance);
            if (nets == null || Find.TickManager == null) return false;

            for (int i = 0; i < getPipeNetsCount(__instance) && i < nets.Count; i++)
            {
                var pipeNet = nets[i];
                if (pipeNet == null) continue;
                int ticksGame = Find.TickManager.TicksGame;
                if (getPipeNetNextTick(pipeNet) <= ticksGame)
                {
                    callPipeSystemTick(pipeNet);
                    setPipeNetNextTick(pipeNet, ((ticksGame / 100) + 1) * 100);
                }
            }
            return false;
        }

        private static void ExposeSpillWhenDamaged(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getSpillAtTick, setSpillAtTick, "mp_c2_vef_spillAtTick", -1);
        }

        private static void PreSpillPostSpawn(object __instance, bool respawningAfterLoad, out int __state)
        {
            if (MP.IsInMultiplayer && respawningAfterLoad && __instance != null && getSpillAtTick != null)
                __state = getSpillAtTick(__instance);
            else
                __state = -1;
        }

        private static void PostSpillPostSpawn(object __instance, bool respawningAfterLoad, int __state)
        {
            if (MP.IsInMultiplayer && respawningAfterLoad && __state >= 0 && __instance != null && setSpillAtTick != null)
                setSpillAtTick(__instance, __state);
        }

        private static void PostArpExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getArpNoPower, setArpNoPower, "mp_c2_vef_noPowCnt", 0);
            FieldV2C2Scribe.LookInt(__instance, getArpNoLight, setArpNoLight, "mp_c2_vef_noLightCnt", 0);
            FieldV2C2Scribe.LookInt(__instance, getArpNoWeather, setArpNoWeather, "mp_c2_vef_noWeathCnt", 0);
            FieldV2C2Scribe.LookInt(__instance, getArpNoTemp, setArpNoTemp, "mp_c2_vef_noTempCnt", 0);
        }

        private static void ExposeFactionAfterHealthLoss(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getFacLossTick, setFacLossTick, "mp_c2_vef_facLossTick", 0);
            FieldV2C2Scribe.LookBool(inst, getFacLossOnce, setFacLossOnce, "mp_c2_vef_facLossOnce", true);
        }

        private static void ExposeTerrainChanger(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getExtraFert, setExtraFert, "mp_c2_vef_extraFert", 5);
        }

        private static void ExposeHediffAbility(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getHediffAbilityTick, setHediffAbilityTick, "mp_c2_vef_hediffAbilTick", 0);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && mAddAbilityUsingAnimal != null && inst is HediffComp hc && hc.parent?.pawn != null)
                mAddAbilityUsingAnimal.Invoke(null, new object[] { hc.parent.pawn });
        }

        private static void PostShieldFieldExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getShieldLastAbsorb, setShieldLastAbsorb, "mp_c2_vef_shieldAbsTick", 0);
        }

        private static void PostHomingExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookBool(__instance, getHomingIsOffset, setHomingIsOffset, "mp_c2_vef_homingOff", false);
            FieldV2C2Scribe.LookVector3(__instance, getHomingHeading, setHomingHeading, "mp_c2_vef_homingHead", Vector3.zero);
            FieldV2C2Scribe.LookInt(__instance, getHomingTicksAlive, setHomingTicksAlive, "mp_c2_vef_homingTicks", 0);
        }
    }

    // =========================================================================
    // 10. P0-20: dankpyon.medieval.overhaul — CompRefuelableCustom
    // =========================================================================
    [MpCompatFor("dankpyon.medieval.overhaul")]
    internal class FieldV2C2MedievalOverhaul
    {
        private static Func<object, int> getTickCounterWork;
        private static Action<object, int> setTickCounterWork;

        public FieldV2C2MedievalOverhaul(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MedievalOverhaul.CompRefuelableCustom");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "dankpyon.medieval.overhaul: CompRefuelableCustom not found");
                    return;
                }

                getTickCounterWork = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "tickCounterWork"));
                setTickCounterWork = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "tickCounterWork"));
                bool ok = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "PostExposeData", Type.EmptyTypes),
                    typeof(FieldV2C2MedievalOverhaul),
                    postfix: nameof(PostRefuelableCustomExpose),
                    label: "WaveC2 MO CompRefuelableCustom.PostExposeData");
                Log.Message(FieldV2C2Dispatcher.Tag + "dankpyon.medieval.overhaul: CompRefuelableCustom=" + ok);
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "dankpyon.medieval.overhaul init failed: " + e);
            }
        }

        private static void PostRefuelableCustomExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getTickCounterWork, setTickCounterWork, "mp_c2_mo_tickCounterWork", 0);
        }
    }

    // =========================================================================
    // 11. P0-21: sarg.alphamemes — WorldComponent_GenericIdeosTracker
    // =========================================================================
    [MpCompatFor("sarg.alphamemes")]
    internal class FieldV2C2AlphaMemes
    {
        private static Func<object, int> getTickCounter;
        private static Action<object, int> setTickCounter;
        private static Func<object, bool> getTeaBoost, getCoffeeBoost;
        private static Action<object, bool> setTeaBoost, setCoffeeBoost;

        public FieldV2C2AlphaMemes(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("AlphaMemes.WorldComponent_GenericIdeosTracker");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "sarg.alphamemes: WorldComponent_GenericIdeosTracker not found");
                    return;
                }

                getTickCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                setTickCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                getTeaBoost = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "teaBoost"));
                setTeaBoost = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "teaBoost"));
                getCoffeeBoost = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "coffeeBoost"));
                setCoffeeBoost = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "coffeeBoost"));

                FieldV2C2Dispatcher.RegisterWorldComponent(t, ExposeGenericIdeos);
                Log.Message(FieldV2C2Dispatcher.Tag + "sarg.alphamemes: WorldComponent_GenericIdeosTracker active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "sarg.alphamemes init failed: " + e);
            }
        }

        private static void ExposeGenericIdeos(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getTickCounter, setTickCounter, "mp_c2_am_tickCounter", 60000);
            FieldV2C2Scribe.LookBool(inst, getTeaBoost, setTeaBoost, "mp_c2_am_teaBoost", false);
            FieldV2C2Scribe.LookBool(inst, getCoffeeBoost, setCoffeeBoost, "mp_c2_am_coffeeBoost", false);
        }
    }

    // =========================================================================
    // 12. P0-22 & P1-12: ebsg.framework — HediffComp_SetterBase + HediffComp_ExplosionBase
    // =========================================================================
    [MpCompatFor("ebsg.framework")]
    internal class FieldV2C2EbsgFramework
    {
        private static Func<object, int> getTicksToNextCheck, getExplosionCooldown;
        private static Action<object, int> setTicksToNextCheck, setExplosionCooldown;

        public FieldV2C2EbsgFramework(ModContentPack mod)
        {
            try
            {
                int count = 0;

                // P0-22: HediffComp_SetterBase (15 subclasses)
                var tSetter = AccessTools.TypeByName("EBSGFramework.HediffComp_SetterBase");
                if (tSetter != null)
                {
                    getTicksToNextCheck = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSetter, "ticksToNextCheck"));
                    setTicksToNextCheck = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSetter, "ticksToNextCheck"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tSetter, ExposeSetterBase, includeSubclasses: true);
                    count++;
                }

                // P1-12: HediffComp_ExplosionBase (5 subclasses)
                var tExplosion = AccessTools.TypeByName("EBSGFramework.HediffComp_ExplosionBase");
                if (tExplosion != null)
                {
                    getExplosionCooldown = FastField.MakeGetter<int>(AccessTools.DeclaredField(tExplosion, "explosionCooldown"));
                    setExplosionCooldown = FastField.MakeSetter<int>(AccessTools.DeclaredField(tExplosion, "explosionCooldown"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tExplosion, ExposeExplosionBase, includeSubclasses: true);
                    count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "ebsg.framework: active (" + count + " base targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "ebsg.framework init failed: " + e);
            }
        }

        private static void ExposeSetterBase(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getTicksToNextCheck, setTicksToNextCheck, "mp_c2_ebsg_ticksToCheck", 0);
        }

        private static void ExposeExplosionBase(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getExplosionCooldown, setExplosionCooldown, "mp_c2_ebsg_expCooldown", -1);
        }
    }

    // =========================================================================
    // 13. P0-23: jaeger972.turretperformancetweaks — MapComponent_TurretPerformanceTweaks
    // =========================================================================
    [MpCompatFor("jaeger972.turretperformancetweaks")]
    internal class FieldV2C2TurretPerformanceTweaks
    {
        private sealed class TurretPerfBox
        {
            public bool hasSaved;
            public bool dangerPresent;
            public int lastDangerUpdateTick = -1;
            public List<Building_TurretGun> turrets;
            public List<int> ticks;
        }
        private static readonly ConditionalWeakTable<object, TurretPerfBox> Boxes = new ConditionalWeakTable<object, TurretPerfBox>();

        private static Func<object, bool> getDangerPresent;
        private static Action<object, bool> setDangerPresent;
        private static Func<object, int> getLastDangerUpdate;
        private static Action<object, int> setLastDangerUpdate;
        private static Func<object, Dictionary<Building_TurretGun, int>> getLastFullScan;

        public FieldV2C2TurretPerformanceTweaks(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("TurretPerformanceTweaks.MapComponent_TurretPerformanceTweaks");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "jaeger972.turretperformancetweaks: MapComponent_TurretPerformanceTweaks not found");
                    return;
                }

                getDangerPresent = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "dangerPresent"));
                setDangerPresent = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "dangerPresent"));
                getLastDangerUpdate = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "lastDangerUpdateTick"));
                setLastDangerUpdate = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "lastDangerUpdateTick"));
                getLastFullScan = FastField.MakeGetter<Dictionary<Building_TurretGun, int>>(AccessTools.DeclaredField(t, "lastFullScanTick"));

                FieldV2C2Dispatcher.RegisterMapComponent(t, ExposeTurretPerf);
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "FinalizeInit", Type.EmptyTypes),
                    typeof(FieldV2C2TurretPerformanceTweaks),
                    prefix: nameof(PreFinalizeInit),
                    prefixPriority: Priority.First,
                    label: "WaveC2 TurretPerformanceTweaks.FinalizeInit");
                Log.Message(FieldV2C2Dispatcher.Tag + "jaeger972.turretperformancetweaks: active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "jaeger972.turretperformancetweaks init failed: " + e);
            }
        }

        private static bool PreFinalizeInit(object __instance)
        {
            if (MP.IsInMultiplayer && __instance != null && getLastDangerUpdate != null && getLastDangerUpdate(__instance) >= 0)
                return false;
            return true;
        }

        private static void ExposeTurretPerf(object inst)
        {
            var box = Boxes.GetOrCreateValue(inst);
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.dangerPresent = getDangerPresent != null && getDangerPresent(inst);
                box.lastDangerUpdateTick = getLastDangerUpdate != null ? getLastDangerUpdate(inst) : -1;
                box.turrets = new List<Building_TurretGun>();
                box.ticks = new List<int>();

                var dict = getLastFullScan?.Invoke(inst);
                if (dict != null && dict.Count > 0)
                {
                    var pairs = new List<(Building_TurretGun turret, int tick)>(dict.Count);
                    foreach (var kv in dict)
                    {
                        if (kv.Key != null && !kv.Key.Destroyed && !kv.Key.Discarded)
                            pairs.Add((kv.Key, kv.Value));
                    }
                    pairs.Sort((a, b) => a.turret.thingIDNumber.CompareTo(b.turret.thingIDNumber));
                    for (int i = 0; i < pairs.Count; i++)
                    {
                        box.turrets.Add(pairs[i].turret);
                        box.ticks.Add(pairs[i].tick);
                    }
                }
            }

            Scribe_Values.Look(ref box.hasSaved, "mp_c2_tpt_saved", false);
            Scribe_Values.Look(ref box.dangerPresent, "mp_c2_tpt_danger", false);
            Scribe_Values.Look(ref box.lastDangerUpdateTick, "mp_c2_tpt_dangerTick", -1);
            Scribe_Collections.Look(ref box.turrets, "mp_c2_tpt_scanTurrets", LookMode.Reference);
            Scribe_Collections.Look(ref box.ticks, "mp_c2_tpt_scanTicks", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.turrets = null;
                box.ticks = null;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    setDangerPresent?.Invoke(inst, box.dangerPresent);
                    setLastDangerUpdate?.Invoke(inst, box.lastDangerUpdateTick);
                    var dict = getLastFullScan?.Invoke(inst);
                    if (dict != null)
                    {
                        dict.Clear();
                        if (box.turrets != null && box.ticks != null)
                        {
                            int n = Math.Min(box.turrets.Count, box.ticks.Count);
                            for (int i = 0; i < n; i++)
                            {
                                var turret = box.turrets[i];
                                if (turret != null)
                                    dict[turret] = box.ticks[i];
                            }
                        }
                    }
                }
                box.turrets = null;
                box.ticks = null;
                box.hasSaved = false;
            }
        }
    }

    // =========================================================================
    // 14. P0-24 & P0-25: redacted.segmentum.core — seg.CompProjectileOverheat + seg.HediffComp_RandomDamage
    // =========================================================================
    [MpCompatFor("redacted.segmentum.core")]
    internal class FieldV2C2SegmentumCore
    {
        private static Func<object, List<int>> getRecentFireTicks;
        private static Action<object, List<int>> setRecentFireTicks;

        private static Func<object, int> getRandDmgTicks;
        private static Action<object, int> setRandDmgTicks;

        public FieldV2C2SegmentumCore(ModContentPack mod)
        {
            try
            {
                int count = 0;

                // P0-24: seg.CompProjectileOverheat (verified lowercase namespace "seg")
                var tOverheat = AccessTools.TypeByName("seg.CompProjectileOverheat");
                if (tOverheat != null)
                {
                    getRecentFireTicks = FastField.MakeGetter<List<int>>(AccessTools.DeclaredField(tOverheat, "recentFireTicks"));
                    setRecentFireTicks = FastField.MakeSetter<List<int>>(AccessTools.DeclaredField(tOverheat, "recentFireTicks"));
                    FieldV2C2Dispatcher.RegisterThingComp(tOverheat, ExposeOverheat);
                    count++;
                }

                // P0-25: seg.HediffComp_RandomDamage (verified lowercase namespace "seg")
                var tRandDmg = AccessTools.TypeByName("seg.HediffComp_RandomDamage");
                if (tRandDmg != null)
                {
                    getRandDmgTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tRandDmg, "ticks"));
                    setRandDmgTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tRandDmg, "ticks"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tRandDmg, ExposeRandomDamage);
                    count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "redacted.segmentum.core: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "redacted.segmentum.core init failed: " + e);
            }
        }

        private static void ExposeOverheat(object inst)
        {
            if (getRecentFireTicks == null || setRecentFireTicks == null) return;
            List<int> copy = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var live = getRecentFireTicks(inst);
                if (live != null)
                    copy = new List<int>(live);
            }
            Scribe_Collections.Look(ref copy, FieldV2C2Scribe.ResolveTag(inst, "mp_c2_seg_fireTicks"), LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars && copy != null)
                setRecentFireTicks(inst, copy);
        }

        private static void ExposeRandomDamage(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getRandDmgTicks, setRandDmgTicks, "mp_c2_seg_randDmgTicks", 0);
        }
    }

    // =========================================================================
    // 15. P0-30 & P1-25..28: emitbreaker.mim.wh40k.core
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    internal class FieldV2C2Mim40kCore
    {
        // P0-30: CompVehicleEnergy
        private static Func<object, float> getMovingTicks;
        private static Action<object, float> setMovingTicks;
        private static Func<object, int> getIdleTicks, getDepletedTicks, getSelfChargeTicks;
        private static Action<object, int> setIdleTicks, setDepletedTicks, setSelfChargeTicks;

        // P1-25: HediffComp_DarkPact
        private static Func<object, int> getDpUnsafeUntil, getDpUnsafeHealth, getDpUnsafeSince;
        private static Action<object, int> setDpUnsafeUntil, setDpUnsafeHealth, setDpUnsafeSince;

        // P1-26: HediffComp_GiveHediffOnDamage
        private sealed class GiveOnDamageBox
        {
            public bool hasSaved;
            public int lastDamageTick = -1;
            public List<Pawn> hurt;
        }
        private static readonly ConditionalWeakTable<object, GiveOnDamageBox> GiveOnDamageBoxes = new ConditionalWeakTable<object, GiveOnDamageBox>();
        private static Func<object, int> getGhodLastDmg;
        private static Action<object, int> setGhodLastDmg;
        private static Func<object, List<Pawn>> getGhodHurt;

        // P1-27: HediffComp_GiveHediffsInRangeToEnemyOnly
        private static Func<object, int> getEnemyRangeNextPulse;
        private static Action<object, int> setEnemyRangeNextPulse;

        // P1-28: HediffComp_FearSteps
        private static Func<object, int> getFearNextUpdate;
        private static Action<object, int> setFearNextUpdate;

        public FieldV2C2Mim40kCore(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2Mim40kCore);
                int count = 0;

                // P0-30: MIM40kFactions.VehiclePawn.CompVehicleEnergy
                var tEnergy = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.CompVehicleEnergy");
                if (tEnergy != null)
                {
                    getMovingTicks = FastField.MakeGetter<float>(AccessTools.DeclaredField(tEnergy, "movingTicks"));
                    setMovingTicks = FastField.MakeSetter<float>(AccessTools.DeclaredField(tEnergy, "movingTicks"));
                    getIdleTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tEnergy, "idleTicks"));
                    setIdleTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tEnergy, "idleTicks"));
                    getDepletedTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tEnergy, "depletedTicks"));
                    setDepletedTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tEnergy, "depletedTicks"));
                    getSelfChargeTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tEnergy, "selfChargeTicks"));
                    setSelfChargeTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tEnergy, "selfChargeTicks"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tEnergy, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostVehicleEnergyExpose),
                        label: "WaveC2 MIM40k CompVehicleEnergy.PostExposeData"))
                        count++;
                }

                // P1-25: MIM40kFactions.HediffComp_DarkPact
                var tDarkPact = AccessTools.TypeByName("MIM40kFactions.HediffComp_DarkPact");
                if (tDarkPact != null)
                {
                    getDpUnsafeUntil = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDarkPact, "unsafeUntilTick"));
                    setDpUnsafeUntil = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDarkPact, "unsafeUntilTick"));
                    getDpUnsafeHealth = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDarkPact, "unsafeHealth"));
                    setDpUnsafeHealth = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDarkPact, "unsafeHealth"));
                    getDpUnsafeSince = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDarkPact, "unsafeSinceTick"));
                    setDpUnsafeSince = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDarkPact, "unsafeSinceTick"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tDarkPact, "CompExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostDarkPactExpose),
                        label: "WaveC2 MIM40k HediffComp_DarkPact.CompExposeData"))
                        count++;
                }

                // P1-26: MIM40kFactions.HediffComp_GiveHediffOnDamage
                var tGhod = AccessTools.TypeByName("MIM40kFactions.HediffComp_GiveHediffOnDamage");
                if (tGhod != null)
                {
                    getGhodLastDmg = FastField.MakeGetter<int>(AccessTools.DeclaredField(tGhod, "lastDamageTick"));
                    setGhodLastDmg = FastField.MakeSetter<int>(AccessTools.DeclaredField(tGhod, "lastDamageTick"));
                    getGhodHurt = FastField.MakeGetter<List<Pawn>>(AccessTools.DeclaredField(tGhod, "hurt"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tGhod, "CompExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostGiveHediffOnDamageExpose),
                        label: "WaveC2 MIM40k HediffComp_GiveHediffOnDamage.CompExposeData"))
                        count++;
                }

                // P1-27: MIM40kFactions.HediffComp_GiveHediffsInRangeToEnemyOnly
                var tEnemyRange = AccessTools.TypeByName("MIM40kFactions.HediffComp_GiveHediffsInRangeToEnemyOnly");
                if (tEnemyRange != null)
                {
                    getEnemyRangeNextPulse = FastField.MakeGetter<int>(AccessTools.DeclaredField(tEnemyRange, "nextPulse"));
                    setEnemyRangeNextPulse = FastField.MakeSetter<int>(AccessTools.DeclaredField(tEnemyRange, "nextPulse"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tEnemyRange, ExposeEnemyRange);
                    count++;
                }

                // P1-28: MIM40kFactions.Fear.HediffComp_FearSteps
                var tFear = AccessTools.TypeByName("MIM40kFactions.Fear.HediffComp_FearSteps");
                if (tFear != null)
                {
                    getFearNextUpdate = FastField.MakeGetter<int>(AccessTools.DeclaredField(tFear, "nextUpdateTick"));
                    setFearNextUpdate = FastField.MakeSetter<int>(AccessTools.DeclaredField(tFear, "nextUpdateTick"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tFear, ExposeFearSteps);
                    count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "emitbreaker.mim.wh40k.core: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "emitbreaker.mim.wh40k.core init failed: " + e);
            }
        }

        private static void PostVehicleEnergyExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookFloat(__instance, getMovingTicks, setMovingTicks, "mp_c2_mim_movingTicks", 0f);
            FieldV2C2Scribe.LookInt(__instance, getIdleTicks, setIdleTicks, "mp_c2_mim_idleTicks", 0);
            FieldV2C2Scribe.LookInt(__instance, getDepletedTicks, setDepletedTicks, "mp_c2_mim_depletedTicks", 0);
            FieldV2C2Scribe.LookInt(__instance, getSelfChargeTicks, setSelfChargeTicks, "mp_c2_mim_selfChargeTicks", 0);
        }

        private static void PostDarkPactExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getDpUnsafeUntil, setDpUnsafeUntil, "mp_c2_mim_dpUnsafeUntil", -1);
            FieldV2C2Scribe.LookInt(__instance, getDpUnsafeHealth, setDpUnsafeHealth, "mp_c2_mim_dpUnsafeHp", 0);
            FieldV2C2Scribe.LookInt(__instance, getDpUnsafeSince, setDpUnsafeSince, "mp_c2_mim_dpUnsafeSince", -99999);
        }

        private static void PostGiveHediffOnDamageExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var box = GiveOnDamageBoxes.GetOrCreateValue(__instance);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.lastDamageTick = getGhodLastDmg != null ? getGhodLastDmg(__instance) : -1;
                box.hurt = FieldV2C2Scribe.CopyLivePawns(getGhodHurt?.Invoke(__instance));
            }

            Scribe_Values.Look(ref box.hasSaved, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_mim_ghodSaved"), false);
            Scribe_Values.Look(ref box.lastDamageTick, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_mim_ghodLastDmg"), -1);
            Scribe_Collections.Look(ref box.hurt, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2_mim_ghodHurt"), LookMode.Reference);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hurt = null;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    setGhodLastDmg?.Invoke(__instance, box.lastDamageTick);
                    var live = getGhodHurt?.Invoke(__instance);
                    if (live != null)
                    {
                        live.Clear();
                        if (box.hurt != null)
                        {
                            for (int i = 0; i < box.hurt.Count; i++)
                            {
                                var p = box.hurt[i];
                                if (p != null)
                                    live.Add(p);
                            }
                        }
                    }
                }
                box.hurt = null;
                box.hasSaved = false;
            }
        }

        private static void ExposeEnemyRange(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getEnemyRangeNextPulse, setEnemyRangeNextPulse, "mp_c2_mim_enemyRangePulse", 0);
        }

        private static void ExposeFearSteps(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getFearNextUpdate, setFearNextUpdate, "mp_c2_mim_fearNextTick", 0);
        }
    }

    // =========================================================================
    // 16. P1-11: vanillaexpanded.vmemese — JobDriver_DanceWithLove
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vmemese")]
    internal class FieldV2C2VanillaMemesExpanded
    {
        private sealed class DanceBox
        {
            public bool hasSaved;
            public bool jumping;
        }
        private static readonly ConditionalWeakTable<object, DanceBox> DanceBoxes = new ConditionalWeakTable<object, DanceBox>();
        private static Func<object, bool> getJumping;
        private static Action<object, bool> setJumping;

        public FieldV2C2VanillaMemesExpanded(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VanillaMemesExpanded.JobDriver_DanceWithLove");
                if (t == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "vanillaexpanded.vmemese: JobDriver_DanceWithLove not found");
                    return;
                }

                getJumping = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "jumping"));
                setJumping = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "jumping"));
                FieldV2C2Dispatcher.RegisterJobDriver(t, ExposeDanceWithLove);

                // Isolate Rand.Bool in MakeNewToils() iterator MoveNext during PostLoadInit
                MethodInfo mMoveNext = null;
                foreach (var nested in t.GetNestedTypes(AccessTools.all))
                {
                    if (nested.Name.Contains("MakeNewToils") && typeof(IEnumerator).IsAssignableFrom(nested))
                    {
                        mMoveNext = AccessTools.DeclaredMethod(nested, "MoveNext", Type.EmptyTypes);
                        if (mMoveNext != null) break;
                    }
                }

                bool okIter = Track2SMF.Patch(
                    mMoveNext,
                    typeof(FieldV2C2VanillaMemesExpanded),
                    prefix: nameof(PreMakeToilsMoveNext),
                    finalizer: nameof(FinMakeToilsMoveNext),
                    prefixPriority: Priority.First,
                    label: "WaveC2 VME JobDriver_DanceWithLove.MakeNewToils MoveNext");

                Log.Message(FieldV2C2Dispatcher.Tag + "vanillaexpanded.vmemese: JobDriver_DanceWithLove active (iterRand=" + okIter + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "vanillaexpanded.vmemese init failed: " + e);
            }
        }

        private static void PreMakeToilsMoveNext(out bool __state)
        {
            if (MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.PostLoadInit && UnityData.IsInMainThread)
            {
                Rand.PushState();
                __state = true;
                return;
            }
            __state = false;
        }

        private static void FinMakeToilsMoveNext(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static void ExposeDanceWithLove(object inst)
        {
            if (getJumping == null || setJumping == null) return;
            var box = DanceBoxes.GetOrCreateValue(inst);
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.jumping = getJumping(inst);
            }

            Scribe_Values.Look(ref box.hasSaved, "mp_c2_vme_danceSaved", false);
            Scribe_Values.Look(ref box.jumping, "mp_c2_vme_jumping", false);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                    setJumping(inst, box.jumping);
                box.hasSaved = false;
            }
        }
    }

    // =========================================================================
    // 17. P1-15: mlie.starwarsfullyfunctionallightsabers — SWSaber.SaberGlow
    // =========================================================================
    [MpCompatFor("mlie.starwarsfullyfunctionallightsabers")]
    internal class FieldV2C2SwSaber
    {
        private static Func<object, bool> getActive;
        private static Action<object, bool> setActive;
        private static Type tActivatableEffect;
        private static MethodInfo mMakeGlower;

        public FieldV2C2SwSaber(ModContentPack mod)
        {
            try
            {
                var tGlow = AccessTools.TypeByName("SWSaber.SaberGlow");
                if (tGlow == null)
                {
                    Log.Warning(FieldV2C2Dispatcher.Tag + "mlie.starwarsfullyfunctionallightsabers: SWSaber.SaberGlow not found");
                    return;
                }

                getActive = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tGlow, "Active"));
                setActive = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tGlow, "Active"));
                tActivatableEffect = AccessTools.TypeByName("SWSaber.CompLightsaberActivatableEffect");
                if (tActivatableEffect != null)
                    mMakeGlower = AccessTools.DeclaredMethod(tActivatableEffect, "makeGlower", Type.EmptyTypes);

                FieldV2C2Dispatcher.RegisterThingComp(tGlow, ExposeSaberGlow);
                Log.Message(FieldV2C2Dispatcher.Tag + "mlie.starwarsfullyfunctionallightsabers: SWSaber.SaberGlow active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "mlie.starwarsfullyfunctionallightsabers init failed: " + e);
            }
        }

        private static void ExposeSaberGlow(object inst)
        {
            FieldV2C2Scribe.LookBool(inst, getActive, setActive, "mp_c2_sws_saberGlowActive", false);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && getActive != null && getActive(inst) && inst is ThingComp tc && tc.parent != null)
            {
                if (tActivatableEffect != null && mMakeGlower != null)
                {
                    var comps = tc.parent.AllComps;
                    if (comps != null)
                    {
                        for (int i = 0; i < comps.Count; i++)
                        {
                            if (tActivatableEffect.IsInstanceOfType(comps[i]))
                            {
                                mMakeGlower.Invoke(comps[i], null);
                                break;
                            }
                        }
                    }
                }
                if (!(tc.props is CompProperties_Glower))
                    setActive?.Invoke(inst, false);
            }
        }
    }

    // =========================================================================
    // 18. P1-16..21: aoba.framework (Fortified 1.7 + optional FortifiedVF)
    // =========================================================================
    [MpCompatFor("aoba.framework")]
    internal class FieldV2C2Fortified
    {
        // P1-16: CompBuildingMover
        private static Func<object, bool> getNextCellConfirmed;
        private static Action<object, bool> setNextCellConfirmed;

        // P1-17: CompTowCart
        private static Func<object, int> getReturnAfterTick;
        private static Action<object, int> setReturnAfterTick;

        // P1-18: MapComponent_MissileBase
        private static Func<object, int> getNextPadIndex, getLastLauncherCacheTick;
        private static Action<object, int> setNextPadIndex, setLastLauncherCacheTick;

        // P1-19: MapComponent_Population
        private static Func<object, int> getPopNextCheck, getPopLastColonistCount;
        private static Action<object, int> setPopNextCheck, setPopLastColonistCount;

        // P1-20: WorldComponent_AirDefenseNetwork
        private sealed class AirDefBox
        {
            public bool hasSaved;
            public int lastMotionTick = -1;
            public List<int> ids;
            public List<PlanetTile> tiles;
            public List<int> ticks;
            public List<int> lastSeens;
            public List<float> speeds;
        }
        private static readonly ConditionalWeakTable<object, AirDefBox> AirDefBoxes = new ConditionalWeakTable<object, AirDefBox>();
        private static Func<object, int> getAdLastMotionTick;
        private static Action<object, int> setAdLastMotionTick;
        private static Func<object, IDictionary> getAdMotion;
        private static Type tMotionSample;
        private static FieldInfo fSampleTile, fSampleTick, fSampleLastSeen, fSampleSpeed;

        // P1-21: FortifiedVF.CompVehicleTurretFacing
        private static Func<object, Vector3> getTurretAimPos;
        private static Action<object, Vector3> setTurretAimPos;
        private static Func<object, int> getTurretAimUntil;
        private static Action<object, int> setTurretAimUntil;

        public FieldV2C2Fortified(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2Fortified);
                int count = 0;

                // P1-16: Fortified.CompBuildingMover
                var tMover = AccessTools.TypeByName("Fortified.CompBuildingMover");
                if (tMover != null)
                {
                    getNextCellConfirmed = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tMover, "nextCellConfirmed"));
                    setNextCellConfirmed = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tMover, "nextCellConfirmed"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tMover, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostBuildingMoverExpose),
                        label: "WaveC2 Fortified CompBuildingMover.PostExposeData"))
                        count++;
                }

                // P1-17: Fortified.CompTowCart
                var tCart = AccessTools.TypeByName("Fortified.CompTowCart");
                if (tCart != null)
                {
                    getReturnAfterTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tCart, "returnAfterTick"));
                    setReturnAfterTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tCart, "returnAfterTick"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tCart, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostTowCartExpose),
                        label: "WaveC2 Fortified CompTowCart.PostExposeData"))
                        count++;
                }

                // P1-18: Fortified.MapComponent_MissileBase
                var tMissileBase = AccessTools.TypeByName("Fortified.MapComponent_MissileBase");
                if (tMissileBase != null)
                {
                    getNextPadIndex = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMissileBase, "nextPadIndex"));
                    setNextPadIndex = FastField.MakeSetter<int>(AccessTools.DeclaredField(tMissileBase, "nextPadIndex"));
                    getLastLauncherCacheTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMissileBase, "lastLauncherCacheTick"));
                    setLastLauncherCacheTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tMissileBase, "lastLauncherCacheTick"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tMissileBase, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostMissileBaseExpose),
                        label: "WaveC2 Fortified MapComponent_MissileBase.ExposeData"))
                        count++;
                }

                // P1-19: Fortified.MapComponent_Population
                var tPop = AccessTools.TypeByName("Fortified.MapComponent_Population");
                if (tPop != null)
                {
                    getPopNextCheck = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPop, "nextCheckTick"));
                    setPopNextCheck = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPop, "nextCheckTick"));
                    getPopLastColonistCount = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPop, "lastColonistCount"));
                    setPopLastColonistCount = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPop, "lastColonistCount"));
                    FieldV2C2Dispatcher.RegisterMapComponent(tPop, ExposePopulation);
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tPop, "FinalizeInit", Type.EmptyTypes),
                        me,
                        prefix: nameof(PrePopFinalizeInit),
                        prefixPriority: Priority.First,
                        label: "WaveC2 Fortified MapComponent_Population.FinalizeInit");
                    count++;
                }

                // P1-20: Fortified.WorldComponent_AirDefenseNetwork
                var tAirDef = AccessTools.TypeByName("Fortified.WorldComponent_AirDefenseNetwork");
                if (tAirDef != null)
                {
                    getAdLastMotionTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tAirDef, "lastMotionSampleTick"));
                    setAdLastMotionTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tAirDef, "lastMotionSampleTick"));
                    getAdMotion = FastField.MakeGetter<IDictionary>(AccessTools.DeclaredField(tAirDef, "motion"));
                    tMotionSample = AccessTools.Inner(tAirDef, "MotionSample");
                    if (tMotionSample != null)
                    {
                        fSampleTile = AccessTools.DeclaredField(tMotionSample, "tile");
                        fSampleTick = AccessTools.DeclaredField(tMotionSample, "tick");
                        fSampleLastSeen = AccessTools.DeclaredField(tMotionSample, "lastSeen");
                        fSampleSpeed = AccessTools.DeclaredField(tMotionSample, "tilesPerTick");
                    }
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tAirDef, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostAirDefenseExpose),
                        label: "WaveC2 Fortified WorldComponent_AirDefenseNetwork.ExposeData"))
                        count++;
                }

                // P1-21: FortifiedVF.CompVehicleTurretFacing (conditional when Vehicles Framework active)
                var tTurretFacing = AccessTools.TypeByName("FortifiedVF.CompVehicleTurretFacing");
                if (tTurretFacing != null)
                {
                    getTurretAimPos = FastField.MakeGetter<Vector3>(AccessTools.DeclaredField(tTurretFacing, "aimPos"));
                    setTurretAimPos = FastField.MakeSetter<Vector3>(AccessTools.DeclaredField(tTurretFacing, "aimPos"));
                    getTurretAimUntil = FastField.MakeGetter<int>(AccessTools.DeclaredField(tTurretFacing, "aimUntilTick"));
                    setTurretAimUntil = FastField.MakeSetter<int>(AccessTools.DeclaredField(tTurretFacing, "aimUntilTick"));
                    FieldV2C2Dispatcher.RegisterThingComp(tTurretFacing, ExposeVehicleTurretFacing);
                    count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "aoba.framework: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "aoba.framework init failed: " + e);
            }
        }

        private static void PostBuildingMoverExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookBool(__instance, getNextCellConfirmed, setNextCellConfirmed, "mp_c2_ftf_nextCellConf", false);
        }

        private static void PostTowCartExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getReturnAfterTick, setReturnAfterTick, "mp_c2_ftf_returnAfter", 0);
        }

        private static void PostMissileBaseExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getNextPadIndex, setNextPadIndex, "mp_c2_ftf_nextPadIdx", 0);
            FieldV2C2Scribe.LookInt(__instance, getLastLauncherCacheTick, setLastLauncherCacheTick, "mp_c2_ftf_lastLnchTick", -1);
        }

        private static void ExposePopulation(object inst)
        {
            FieldV2C2Scribe.LookInt(inst, getPopNextCheck, setPopNextCheck, "mp_c2_ftf_popNextCheck", 0);
            FieldV2C2Scribe.LookInt(inst, getPopLastColonistCount, setPopLastColonistCount, "mp_c2_ftf_popLastCount", -1);
        }

        private static bool PrePopFinalizeInit(object __instance)
        {
            if (MP.IsInMultiplayer && __instance != null && getPopLastColonistCount != null && getPopLastColonistCount(__instance) >= 0)
                return false;
            return true;
        }

        private static void PostAirDefenseExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var box = AirDefBoxes.GetOrCreateValue(__instance);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.lastMotionTick = getAdLastMotionTick != null ? getAdLastMotionTick(__instance) : -1;
                box.ids = new List<int>();
                box.tiles = new List<PlanetTile>();
                box.ticks = new List<int>();
                box.lastSeens = new List<int>();
                box.speeds = new List<float>();

                var dict = getAdMotion?.Invoke(__instance);
                if (dict != null && dict.Count > 0 && fSampleTile != null && fSampleTick != null && fSampleLastSeen != null && fSampleSpeed != null)
                {
                    var entries = new List<(int id, PlanetTile tile, int tick, int lastSeen, float speed)>(dict.Count);
                    foreach (DictionaryEntry de in dict)
                    {
                        if (de.Key is not int id || de.Value == null) continue;
                        entries.Add((
                            id,
                            (PlanetTile)fSampleTile.GetValue(de.Value),
                            (int)fSampleTick.GetValue(de.Value),
                            (int)fSampleLastSeen.GetValue(de.Value),
                            (float)fSampleSpeed.GetValue(de.Value)));
                    }
                    entries.Sort((a, b) => a.id.CompareTo(b.id));
                    for (int i = 0; i < entries.Count; i++)
                    {
                        box.ids.Add(entries[i].id);
                        box.tiles.Add(entries[i].tile);
                        box.ticks.Add(entries[i].tick);
                        box.lastSeens.Add(entries[i].lastSeen);
                        box.speeds.Add(entries[i].speed);
                    }
                }
            }

            Scribe_Values.Look(ref box.hasSaved, "mp_c2_ftf_adSaved", false);
            Scribe_Values.Look(ref box.lastMotionTick, "mp_c2_ftf_adLastMotion", -1);
            Scribe_Collections.Look(ref box.ids, "mp_c2_ftf_adIds", LookMode.Value);
            Scribe_Collections.Look(ref box.tiles, "mp_c2_ftf_adTiles", LookMode.Value);
            Scribe_Collections.Look(ref box.ticks, "mp_c2_ftf_adTicks", LookMode.Value);
            Scribe_Collections.Look(ref box.lastSeens, "mp_c2_ftf_adLastSeens", LookMode.Value);
            Scribe_Collections.Look(ref box.speeds, "mp_c2_ftf_adSpeeds", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                ClearAirDefBoxLists(box);
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    setAdLastMotionTick?.Invoke(__instance, box.lastMotionTick);
                    var dict = getAdMotion?.Invoke(__instance);
                    if (dict != null && tMotionSample != null && fSampleTile != null && fSampleTick != null && fSampleLastSeen != null && fSampleSpeed != null)
                    {
                        dict.Clear();
                        if (box.ids != null && box.tiles != null && box.ticks != null && box.lastSeens != null && box.speeds != null)
                        {
                            int n = Math.Min(box.ids.Count, Math.Min(box.tiles.Count, Math.Min(box.ticks.Count, Math.Min(box.lastSeens.Count, box.speeds.Count))));
                            for (int i = 0; i < n; i++)
                            {
                                object sample = Activator.CreateInstance(tMotionSample);
                                fSampleTile.SetValue(sample, box.tiles[i]);
                                fSampleTick.SetValue(sample, box.ticks[i]);
                                fSampleLastSeen.SetValue(sample, box.lastSeens[i]);
                                fSampleSpeed.SetValue(sample, box.speeds[i]);
                                dict[box.ids[i]] = sample;
                            }
                        }
                    }
                }
                ClearAirDefBoxLists(box);
                box.hasSaved = false;
            }
        }

        private static void ClearAirDefBoxLists(AirDefBox box)
        {
            box.ids = null;
            box.tiles = null;
            box.ticks = null;
            box.lastSeens = null;
            box.speeds = null;
        }

        private static void ExposeVehicleTurretFacing(object inst)
        {
            FieldV2C2Scribe.LookVector3(inst, getTurretAimPos, setTurretAimPos, "mp_c2_ftf_turretAimPos", Vector3.zero);
            FieldV2C2Scribe.LookInt(inst, getTurretAimUntil, setTurretAimUntil, "mp_c2_ftf_turretAimUntil", -1);
        }
    }

    // =========================================================================
    // 19. Group C P0-33..38: jaeger972.factionterritories2 — Hegemony Standalone
    // =========================================================================
    [MpCompatFor("jaeger972.factionterritories2")]
    internal class FieldV2C2Hegemony
    {
        // P0-33: Operations (scheduler ints only — never touches queue / in-flight counters)
        private sealed class IntFieldSpec
        {
            public readonly string Tag;
            public readonly int DefaultVal;
            public readonly Func<object, int> Get;
            public readonly Action<object, int> Set;

            public IntFieldSpec(Type type, string fieldName, string tag, int defaultVal = 0)
            {
                Tag = tag;
                DefaultVal = defaultVal;
                var f = AccessTools.DeclaredField(type, fieldName);
                Get = FastField.MakeGetter<int>(f);
                Set = FastField.MakeSetter<int>(f);
            }
        }
        private sealed class OpsBox
        {
            public bool hasSaved;
            public int[] values;
        }
        private static readonly ConditionalWeakTable<object, OpsBox> OpsBoxes = new ConditionalWeakTable<object, OpsBox>();
        private static IntFieldSpec[] opsIntSpecs;

        // P0-34: DiplomacyLedger
        private sealed class DipBox
        {
            public bool hasSaved;
            public int aiScan, nextAI, refreshAI, termsIndex, nextTerms;
            public List<Faction> aiFactions;
        }
        private static readonly ConditionalWeakTable<object, DipBox> DipBoxes = new ConditionalWeakTable<object, DipBox>();
        private static Func<object, int> getDipAiScan, getDipNextAi, getDipRefreshAi, getDipTermsIdx, getDipNextTerms;
        private static Action<object, int> setDipAiScan, setDipNextAi, setDipRefreshAi, setDipTermsIdx, setDipNextTerms;
        private static Func<object, List<Faction>> getDipAiFactions;
        private static Action<object, List<Faction>> setDipAiFactions;

        // P0-35: GrandWorks
        private static Func<object, int> getGwCursor, getGwNext, getGwDiscCursor;
        private static Action<object, int> setGwCursor, setGwNext, setGwDiscCursor;

        // P0-36: LandmarkHoldings
        private static Func<object, int> getLhIndex, getLhNext, getLhNextRebuild, getLhDiscLayer, getLhDiscTile, getLhDiscNext;
        private static Action<object, int> setLhIndex, setLhNext, setLhNextRebuild, setLhDiscLayer, setLhDiscTile, setLhDiscNext;

        // P0-37: SlaveRebellions
        private static Func<object, int> getSrNext, getSrIndex;
        private static Action<object, int> setSrNext, setSrIndex;

        // P0-38: SupplyNetwork
        private sealed class SupplyBox
        {
            public bool hasSaved;
            public int next, cursor, populationCursor, aiPopulationCursor, aiPopulationTarget, nextPopulationAI;
            public List<int> cdKeys;
            public List<int> cdVals;
        }
        private static readonly ConditionalWeakTable<object, SupplyBox> SupplyBoxes = new ConditionalWeakTable<object, SupplyBox>();
        private static Func<object, int> getSnNext, getSnCursor, getSnPopCursor, getSnAiPopCursor, getSnAiPopTarget, getSnNextPopAi;
        private static Action<object, int> setSnNext, setSnCursor, setSnPopCursor, setSnAiPopCursor, setSnAiPopTarget, setSnNextPopAi;
        private static Func<object, Dictionary<int, int>> getSnCooldowns;

        public FieldV2C2Hegemony(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2Hegemony);
                int count = 0;

                // P0-33: FactionTerritories2.Operations
                var tOps = AccessTools.TypeByName("FactionTerritories2.Operations");
                if (tOps != null)
                {
                    opsIntSpecs = new[]
                    {
                        new IntFieldSpec(tOps, "nextScan", "mp_c2_heg_ops_nextScan"),
                        new IntFieldSpec(tOps, "wd2FoodNext", "mp_c2_heg_ops_wd2FoodNext"),
                        new IntFieldSpec(tOps, "wd2FoodCursor", "mp_c2_heg_ops_wd2FoodCur"),
                        new IntFieldSpec(tOps, "wd2FoundNext", "mp_c2_heg_ops_wd2FoundNext"),
                        new IntFieldSpec(tOps, "wd2FoundCursor", "mp_c2_heg_ops_wd2FoundCur"),
                        new IntFieldSpec(tOps, "wd2GarrisonNext", "mp_c2_heg_ops_wd2GarNext"),
                        new IntFieldSpec(tOps, "wd2GarrisonCursor", "mp_c2_heg_ops_wd2GarCur"),
                        new IntFieldSpec(tOps, "wd2LegacyCursor", "mp_c2_heg_ops_wd2LegCur"),
                        new IntFieldSpec(tOps, "wd2LegacyActorCursor", "mp_c2_heg_ops_wd2LegActCur"),
                        new IntFieldSpec(tOps, "wd2MarketCursor", "mp_c2_heg_ops_wd2MktCur"),
                        new IntFieldSpec(tOps, "wd2MarketTown", "mp_c2_heg_ops_wd2MktTown"),
                        new IntFieldSpec(tOps, "wd2MarketNext", "mp_c2_heg_ops_wd2MktNext"),
                        new IntFieldSpec(tOps, "wd2ConversionCursor", "mp_c2_heg_ops_wd2ConvCur"),
                        new IntFieldSpec(tOps, "wd2ConversionCampaignCursor", "mp_c2_heg_ops_wd2ConvCampCur"),
                        new IntFieldSpec(tOps, "wd2PopulationNext", "mp_c2_heg_ops_wd2PopNext"),
                        new IntFieldSpec(tOps, "wd2PopulationCursor", "mp_c2_heg_ops_wd2PopCur"),
                        new IntFieldSpec(tOps, "wd2SupplyCursor", "mp_c2_heg_ops_wd2SupCur"),
                        new IntFieldSpec(tOps, "wd2NextSupply", "mp_c2_heg_ops_wd2NextSup"),
                        new IntFieldSpec(tOps, "wd2CaptureTick", "mp_c2_heg_ops_wd2CapTick", -1),
                        new IntFieldSpec(tOps, "wd2TraderScan", "mp_c2_heg_ops_wd2TrdScan"),
                        new IntFieldSpec(tOps, "wd2TraderNext", "mp_c2_heg_ops_wd2TrdNext"),
                        new IntFieldSpec(tOps, "frontierNext", "mp_c2_heg_ops_frontNext"),
                        new IntFieldSpec(tOps, "frontierCursor", "mp_c2_heg_ops_frontCur"),
                        new IntFieldSpec(tOps, "facilityNext", "mp_c2_heg_ops_facNext"),
                        new IntFieldSpec(tOps, "facilityCursor", "mp_c2_heg_ops_facCur"),
                        new IntFieldSpec(tOps, "frontierGarrisonNext", "mp_c2_heg_ops_frontGarNext"),
                        new IntFieldSpec(tOps, "frontierGarrisonCursor", "mp_c2_heg_ops_frontGarCur"),
                        new IntFieldSpec(tOps, "nextReliefDecision", "mp_c2_heg_ops_nextRelief"),
                        new IntFieldSpec(tOps, "reliefCandidate", "mp_c2_heg_ops_reliefCand"),
                        new IntFieldSpec(tOps, "nextStrategic", "mp_c2_heg_ops_nextStrat"),
                        new IntFieldSpec(tOps, "intelIndex", "mp_c2_heg_ops_intelIdx"),
                        new IntFieldSpec(tOps, "escortIndex", "mp_c2_heg_ops_escortIdx"),
                        new IntFieldSpec(tOps, "observerIndex", "mp_c2_heg_ops_obsIdx"),
                        new IntFieldSpec(tOps, "tradeIndex", "mp_c2_heg_ops_tradeIdx"),
                        new IntFieldSpec(tOps, "nextTrade", "mp_c2_heg_ops_nextTrade"),
                        new IntFieldSpec(tOps, "nextTradeSources", "mp_c2_heg_ops_nextTradeSrc"),
                        new IntFieldSpec(tOps, "tradeStateCount", "mp_c2_heg_ops_tradeStCnt"),
                        new IntFieldSpec(tOps, "civilianIndex", "mp_c2_heg_ops_civIdx")
                    };
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tOps, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostOperationsExpose),
                        label: "WaveC2 Hegemony Operations.ExposeData"))
                        count++;
                }

                // P0-34: FactionTerritories2.DiplomacyLedger
                var tDip = AccessTools.TypeByName("FactionTerritories2.DiplomacyLedger");
                if (tDip != null)
                {
                    getDipAiScan = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDip, "aiScan"));
                    setDipAiScan = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDip, "aiScan"));
                    getDipNextAi = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDip, "nextAI"));
                    setDipNextAi = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDip, "nextAI"));
                    getDipRefreshAi = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDip, "refreshAI"));
                    setDipRefreshAi = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDip, "refreshAI"));
                    getDipTermsIdx = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDip, "termsIndex"));
                    setDipTermsIdx = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDip, "termsIndex"));
                    getDipNextTerms = FastField.MakeGetter<int>(AccessTools.DeclaredField(tDip, "nextTerms"));
                    setDipNextTerms = FastField.MakeSetter<int>(AccessTools.DeclaredField(tDip, "nextTerms"));
                    getDipAiFactions = FastField.MakeGetter<List<Faction>>(AccessTools.DeclaredField(tDip, "aiFactions"));
                    setDipAiFactions = FastField.MakeSetter<List<Faction>>(AccessTools.DeclaredField(tDip, "aiFactions"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tDip, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostDiplomacyLedgerExpose),
                        label: "WaveC2 Hegemony DiplomacyLedger.ExposeData"))
                        count++;
                }

                // P0-35: FactionTerritories2.GrandWorks
                var tGw = AccessTools.TypeByName("FactionTerritories2.GrandWorks");
                if (tGw != null)
                {
                    getGwCursor = FastField.MakeGetter<int>(AccessTools.DeclaredField(tGw, "cursor"));
                    setGwCursor = FastField.MakeSetter<int>(AccessTools.DeclaredField(tGw, "cursor"));
                    getGwNext = FastField.MakeGetter<int>(AccessTools.DeclaredField(tGw, "next"));
                    setGwNext = FastField.MakeSetter<int>(AccessTools.DeclaredField(tGw, "next"));
                    getGwDiscCursor = FastField.MakeGetter<int>(AccessTools.DeclaredField(tGw, "discoveryCursor"));
                    setGwDiscCursor = FastField.MakeSetter<int>(AccessTools.DeclaredField(tGw, "discoveryCursor"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tGw, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostGrandWorksExpose),
                        label: "WaveC2 Hegemony GrandWorks.ExposeData"))
                        count++;
                }

                // P0-36: FactionTerritories2.LandmarkHoldings
                var tLh = AccessTools.TypeByName("FactionTerritories2.LandmarkHoldings");
                if (tLh != null)
                {
                    getLhIndex = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLh, "index"));
                    setLhIndex = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLh, "index"));
                    getLhNext = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLh, "next"));
                    setLhNext = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLh, "next"));
                    getLhNextRebuild = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLh, "nextRebuild"));
                    setLhNextRebuild = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLh, "nextRebuild"));
                    getLhDiscLayer = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLh, "discoveryLayer"));
                    setLhDiscLayer = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLh, "discoveryLayer"));
                    getLhDiscTile = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLh, "discoveryTile"));
                    setLhDiscTile = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLh, "discoveryTile"));
                    getLhDiscNext = FastField.MakeGetter<int>(AccessTools.DeclaredField(tLh, "discoveryNext"));
                    setLhDiscNext = FastField.MakeSetter<int>(AccessTools.DeclaredField(tLh, "discoveryNext"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tLh, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostLandmarkHoldingsExpose),
                        label: "WaveC2 Hegemony LandmarkHoldings.ExposeData"))
                        count++;
                }

                // P0-37: FactionTerritories2.SlaveRebellions
                var tSr = AccessTools.TypeByName("FactionTerritories2.SlaveRebellions");
                if (tSr != null)
                {
                    getSrNext = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSr, "next"));
                    setSrNext = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSr, "next"));
                    getSrIndex = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSr, "index"));
                    setSrIndex = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSr, "index"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tSr, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostSlaveRebellionsExpose),
                        label: "WaveC2 Hegemony SlaveRebellions.ExposeData"))
                        count++;
                }

                // P0-38: FactionTerritories2.SupplyNetwork
                var tSn = AccessTools.TypeByName("FactionTerritories2.SupplyNetwork");
                if (tSn != null)
                {
                    getSnNext = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSn, "next"));
                    setSnNext = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSn, "next"));
                    getSnCursor = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSn, "cursor"));
                    setSnCursor = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSn, "cursor"));
                    getSnPopCursor = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSn, "populationCursor"));
                    setSnPopCursor = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSn, "populationCursor"));
                    getSnAiPopCursor = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSn, "aiPopulationCursor"));
                    setSnAiPopCursor = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSn, "aiPopulationCursor"));
                    getSnAiPopTarget = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSn, "aiPopulationTarget"));
                    setSnAiPopTarget = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSn, "aiPopulationTarget"));
                    getSnNextPopAi = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSn, "nextPopulationAI"));
                    setSnNextPopAi = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSn, "nextPopulationAI"));
                    getSnCooldowns = FastField.MakeGetter<Dictionary<int, int>>(AccessTools.DeclaredField(tSn, "aiPopulationCooldowns"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tSn, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostSupplyNetworkExpose),
                        label: "WaveC2 Hegemony SupplyNetwork.ExposeData"))
                        count++;
                }

                Log.Message(FieldV2C2Dispatcher.Tag + "jaeger972.factionterritories2: active (" + count + " targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2Dispatcher.Tag + "jaeger972.factionterritories2 init failed: " + e);
            }
        }

        private static void PostOperationsExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || opsIntSpecs == null) return;
            var box = OpsBoxes.GetOrCreateValue(__instance);
            if (box.values == null || box.values.Length != opsIntSpecs.Length)
                box.values = new int[opsIntSpecs.Length];

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                for (int i = 0; i < opsIntSpecs.Length; i++)
                {
                    var spec = opsIntSpecs[i];
                    box.values[i] = spec.Get != null ? spec.Get(__instance) : spec.DefaultVal;
                }
            }

            Scribe_Values.Look(ref box.hasSaved, "mp_c2_heg_opsSaved", false);
            for (int i = 0; i < opsIntSpecs.Length; i++)
                Scribe_Values.Look(ref box.values[i], opsIntSpecs[i].Tag, opsIntSpecs[i].DefaultVal);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    for (int i = 0; i < opsIntSpecs.Length; i++)
                        opsIntSpecs[i].Set?.Invoke(__instance, box.values[i]);
                }
                box.hasSaved = false;
            }
        }

        private static void PostDiplomacyLedgerExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var box = DipBoxes.GetOrCreateValue(__instance);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.aiScan = getDipAiScan != null ? getDipAiScan(__instance) : 0;
                box.nextAI = getDipNextAi != null ? getDipNextAi(__instance) : 0;
                box.refreshAI = getDipRefreshAi != null ? getDipRefreshAi(__instance) : 0;
                box.termsIndex = getDipTermsIdx != null ? getDipTermsIdx(__instance) : 0;
                box.nextTerms = getDipNextTerms != null ? getDipNextTerms(__instance) : 0;
                box.aiFactions = new List<Faction>();
                var live = getDipAiFactions?.Invoke(__instance);
                if (live != null)
                {
                    for (int i = 0; i < live.Count; i++)
                    {
                        if (live[i] != null)
                            box.aiFactions.Add(live[i]);
                    }
                }
            }

            Scribe_Values.Look(ref box.hasSaved, "mp_c2_heg_dipSaved", false);
            Scribe_Values.Look(ref box.aiScan, "mp_c2_heg_dipAiScan", 0);
            Scribe_Values.Look(ref box.nextAI, "mp_c2_heg_dipNextAi", 0);
            Scribe_Values.Look(ref box.refreshAI, "mp_c2_heg_dipRefreshAi", 0);
            Scribe_Values.Look(ref box.termsIndex, "mp_c2_heg_dipTermsIdx", 0);
            Scribe_Values.Look(ref box.nextTerms, "mp_c2_heg_dipNextTerms", 0);
            Scribe_Collections.Look(ref box.aiFactions, "mp_c2_heg_dipAiFactions", LookMode.Reference);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.aiFactions = null;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    setDipAiScan?.Invoke(__instance, box.aiScan);
                    setDipNextAi?.Invoke(__instance, box.nextAI);
                    setDipRefreshAi?.Invoke(__instance, box.refreshAI);
                    setDipTermsIdx?.Invoke(__instance, box.termsIndex);
                    setDipNextTerms?.Invoke(__instance, box.nextTerms);
                    var restored = box.aiFactions ?? new List<Faction>();
                    restored.RemoveAll(f => f == null);
                    setDipAiFactions?.Invoke(__instance, restored);
                }
                box.aiFactions = null;
                box.hasSaved = false;
            }
        }

        private static void PostGrandWorksExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getGwCursor, setGwCursor, "mp_c2_heg_gwCursor", 0);
            FieldV2C2Scribe.LookInt(__instance, getGwNext, setGwNext, "mp_c2_heg_gwNext", 0);
            FieldV2C2Scribe.LookInt(__instance, getGwDiscCursor, setGwDiscCursor, "mp_c2_heg_gwDiscCursor", 0);
        }

        private static void PostLandmarkHoldingsExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getLhIndex, setLhIndex, "mp_c2_heg_lhIndex", 0);
            FieldV2C2Scribe.LookInt(__instance, getLhNext, setLhNext, "mp_c2_heg_lhNext", 0);
            FieldV2C2Scribe.LookInt(__instance, getLhNextRebuild, setLhNextRebuild, "mp_c2_heg_lhNextRebuild", 0);
            FieldV2C2Scribe.LookInt(__instance, getLhDiscLayer, setLhDiscLayer, "mp_c2_heg_lhDiscLayer", 0);
            FieldV2C2Scribe.LookInt(__instance, getLhDiscTile, setLhDiscTile, "mp_c2_heg_lhDiscTile", 0);
            FieldV2C2Scribe.LookInt(__instance, getLhDiscNext, setLhDiscNext, "mp_c2_heg_lhDiscNext", 0);
        }

        private static void PostSlaveRebellionsExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getSrNext, setSrNext, "mp_c2_heg_srNext", 0);
            FieldV2C2Scribe.LookInt(__instance, getSrIndex, setSrIndex, "mp_c2_heg_srIndex", 0);
        }

        private static void PostSupplyNetworkExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var box = SupplyBoxes.GetOrCreateValue(__instance);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.hasSaved = true;
                box.next = getSnNext != null ? getSnNext(__instance) : 0;
                box.cursor = getSnCursor != null ? getSnCursor(__instance) : 0;
                box.populationCursor = getSnPopCursor != null ? getSnPopCursor(__instance) : 0;
                box.aiPopulationCursor = getSnAiPopCursor != null ? getSnAiPopCursor(__instance) : 0;
                box.aiPopulationTarget = getSnAiPopTarget != null ? getSnAiPopTarget(__instance) : 0;
                box.nextPopulationAI = getSnNextPopAi != null ? getSnNextPopAi(__instance) : 0;
                box.cdKeys = new List<int>();
                box.cdVals = new List<int>();

                var dict = getSnCooldowns?.Invoke(__instance);
                if (dict != null && dict.Count > 0)
                {
                    var pairs = new List<(int k, int v)>(dict.Count);
                    foreach (var kv in dict)
                        pairs.Add((kv.Key, kv.Value));
                    pairs.Sort((a, b) => a.k.CompareTo(b.k));
                    for (int i = 0; i < pairs.Count; i++)
                    {
                        box.cdKeys.Add(pairs[i].k);
                        box.cdVals.Add(pairs[i].v);
                    }
                }
            }

            Scribe_Values.Look(ref box.hasSaved, "mp_c2_heg_snSaved", false);
            Scribe_Values.Look(ref box.next, "mp_c2_heg_snNext", 0);
            Scribe_Values.Look(ref box.cursor, "mp_c2_heg_snCursor", 0);
            Scribe_Values.Look(ref box.populationCursor, "mp_c2_heg_snPopCur", 0);
            Scribe_Values.Look(ref box.aiPopulationCursor, "mp_c2_heg_snAiPopCur", 0);
            Scribe_Values.Look(ref box.aiPopulationTarget, "mp_c2_heg_snAiPopTgt", 0);
            Scribe_Values.Look(ref box.nextPopulationAI, "mp_c2_heg_snNextPopAi", 0);
            Scribe_Collections.Look(ref box.cdKeys, "mp_c2_heg_snCdKeys", LookMode.Value);
            Scribe_Collections.Look(ref box.cdVals, "mp_c2_heg_snCdVals", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                box.cdKeys = null;
                box.cdVals = null;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (box.hasSaved)
                {
                    setSnNext?.Invoke(__instance, box.next);
                    setSnCursor?.Invoke(__instance, box.cursor);
                    setSnPopCursor?.Invoke(__instance, box.populationCursor);
                    setSnAiPopCursor?.Invoke(__instance, box.aiPopulationCursor);
                    setSnAiPopTarget?.Invoke(__instance, box.aiPopulationTarget);
                    setSnNextPopAi?.Invoke(__instance, box.nextPopulationAI);

                    var dict = getSnCooldowns?.Invoke(__instance);
                    if (dict != null)
                    {
                        dict.Clear();
                        if (box.cdKeys != null && box.cdVals != null)
                        {
                            int n = Math.Min(box.cdKeys.Count, box.cdVals.Count);
                            for (int i = 0; i < n; i++)
                                dict[box.cdKeys[i]] = box.cdVals[i];
                        }
                    }
                }
                box.cdKeys = null;
                box.cdVals = null;
                box.hasSaved = false;
            }
        }
    }
}
