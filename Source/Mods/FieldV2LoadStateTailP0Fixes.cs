using System;
using System.Collections;
using System.Collections.Generic;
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

namespace Multiplayer.Compat
{
    // =========================================================================
    // Wave C2-Tail — Class 2 Unsaved Load / Joinpoint State Fixes (Tail Mods)
    // Covers ALL 22 Group A Universal / Static-Leak / Catastrophic P0s
    // (T-P0-01..T-P0-22) plus 23 clean Group B P0s (T-P0-23, T-P0-26..29,
    // T-P0-31..43, T-P0-46..50).
    //
    // Skipped (deferred):
    // - T-P0-24/25 (k.glitternet: GlitterNetNetworkManager / TickScheduler)
    // - T-P0-30    (mlie.centralizedclimatecontrol: AirFlowNetManager)
    // - T-P0-44    (astryl.flourish: FlourishGame — deeply nested anim structs)
    // - T-P0-45    (toxicbuckle565.imperialknightsoftherim: MapComponent_KnightSeek)
    //
    // Strictly MP-gated (no-op in single-player), unique "mp_c2t_*" XML tags,
    // zero live-collection mutation during LoadSaveMode.Saving.
    // =========================================================================

    internal static class FieldV2C2TailScribe
    {
        public const string Tag = "[MPCompat - WaveC2-Tail LoadState] ";

        internal static readonly MethodInfo MRandomNextDouble =
            AccessTools.Method(typeof(System.Random), nameof(System.Random.NextDouble), Type.EmptyTypes);
        internal static readonly MethodInfo MMpSafeNextDouble =
            AccessTools.Method(typeof(FieldV2C2TailScribe), nameof(MpSafeNextDouble), new[] { typeof(System.Random) });

        public static void LookDef<T>(object inst, Func<object, T> get, Action<object, T> set, string label) where T : Def, new()
        {
            if (!MP.IsInMultiplayer || inst == null || get == null || set == null) return;
            string tag = FieldV2C2Scribe.ResolveTag(inst, label);
            T val = get(inst);
            Scribe_Defs.Look(ref val, tag);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                set(inst, val);
        }

        public static void LookReference<T>(object inst, Func<object, T> get, Action<object, T> set, string label) where T : ILoadReferenceable
        {
            if (!MP.IsInMultiplayer || inst == null || get == null || set == null) return;
            string tag = FieldV2C2Scribe.ResolveTag(inst, label);
            T val = get(inst);
            Scribe_References.Look(ref val, tag);
            if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs)
                set(inst, val);
        }

        public static void LookLocalTargetInfo(object inst, Func<object, LocalTargetInfo> get, Action<object, LocalTargetInfo> set, string label)
        {
            if (!MP.IsInMultiplayer || inst == null || get == null || set == null) return;
            string tag = FieldV2C2Scribe.ResolveTag(inst, label);
            LocalTargetInfo val = get(inst);
            Scribe_TargetInfo.Look(ref val, tag);
            if (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.ResolvingCrossRefs)
                set(inst, val);
        }

        public static double MpSafeNextDouble(System.Random rng)
        {
            if (MP.IsInMultiplayer)
                return (double)Rand.Value;
            return rng != null ? rng.NextDouble() : 0.0;
        }

        public static IEnumerable<CodeInstruction> TranspileSystemRandomNextDouble(
            IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;

            if (MRandomNextDouble != null && MMpSafeNextDouble != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var ins = list[i];
                    if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call)
                        && ins.operand is MethodInfo mi
                        && mi == MRandomNextDouble)
                    {
                        ins.opcode = OpCodes.Call;
                        ins.operand = MMpSafeNextDouble;
                        replaced++;
                    }
                }
            }

            if (replaced == 0)
            {
                Log.Warning(Tag + "TranspileSystemRandomNextDouble matched 0 calls in "
                    + (original != null ? original.DeclaringType?.FullName + "." + original.Name : "unknown"));
            }

            return list;
        }
    }

    // =========================================================================
    // 1. T-P0-01: onofre150.me.vaccines — FridgeCoolingUtility.TotalFridgeCount
    // =========================================================================
    [MpCompatFor("onofre150.me.vaccines")]
    internal class FieldV2C2TailVaccines
    {
        private static Action<int> setTotalFridgeCount;

        public FieldV2C2TailVaccines(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MedicalExpansionVaccines.FridgeCoolingUtility");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "onofre150.me.vaccines: FridgeCoolingUtility not found");
                    return;
                }

                setTotalFridgeCount = FastField.MakeStaticSetter<int>(AccessTools.DeclaredField(t, "TotalFridgeCount"));
                if (setTotalFridgeCount == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "onofre150.me.vaccines: TotalFridgeCount field not found");
                    return;
                }

                Track2SMF.RegisterReset(ResetStatics);
                Log.Message(FieldV2C2TailScribe.Tag + "onofre150.me.vaccines: FridgeCoolingUtility.TotalFridgeCount static reset active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "onofre150.me.vaccines init failed: " + e);
            }
        }

        private static void ResetStatics()
        {
            setTotalFridgeCount?.Invoke(0);
        }
    }

    // =========================================================================
    // 2. T-P0-02: rizryn.familytree — CompReincarnation static caches
    // =========================================================================
    [MpCompatFor("rizryn.familytree")]
    internal class FieldV2C2TailFamilyTree
    {
        private static Action<int> setAliveTick, setCohortTick;
        private static Func<List<Pawn>> getAliveCache;
        private static Func<Dictionary<int, List<Pawn>>> getCohortCache;

        public FieldV2C2TailFamilyTree(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("FamilyTreeMod.CompReincarnation");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "rizryn.familytree: CompReincarnation not found");
                    return;
                }

                setAliveTick = FastField.MakeStaticSetter<int>(AccessTools.DeclaredField(t, "alivePawnsCacheTick"));
                getAliveCache = FastField.MakeStaticGetter<List<Pawn>>(AccessTools.DeclaredField(t, "alivePawnsCache"));
                setCohortTick = FastField.MakeStaticSetter<int>(AccessTools.DeclaredField(t, "birthCohortCacheTick"));
                getCohortCache = FastField.MakeStaticGetter<Dictionary<int, List<Pawn>>>(AccessTools.DeclaredField(t, "birthCohortCache"));

                Track2SMF.RegisterReset(ResetStatics);
                Log.Message(FieldV2C2TailScribe.Tag + "rizryn.familytree: CompReincarnation static caches reset active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "rizryn.familytree init failed: " + e);
            }
        }

        private static void ResetStatics()
        {
            setAliveTick?.Invoke(-1);
            getAliveCache?.Invoke()?.Clear();
            setCohortTick?.Invoke(-1);
            getCohortCache?.Invoke()?.Clear();
        }
    }

    // =========================================================================
    // 3. T-P0-03/04/05: neronix17.toolbox — TabulaRasa spawner / traits / conversion
    // =========================================================================
    [MpCompatFor("neronix17.toolbox")]
    internal class FieldV2C2TailTabulaRasa
    {
        // T-P0-03: Comp_PawnSpawner
        private static Func<object, int> getTickToSpawn, getSpawnMax, getSpawnTotal;
        private static Action<object, int> setTickToSpawn, setSpawnMax, setSpawnTotal;

        // T-P0-04: Comp_TraitsOverTime
        private static Func<object, int> getNextAttemptTimer;
        private static Action<object, int> setNextAttemptTimer;

        // T-P0-05: HediffComp_GeneticConversion
        private static Func<object, int> getFinishingTick;
        private static Action<object, int> setFinishingTick;
        private static Func<object, Faction> getConvFaction;
        private static Action<object, Faction> setConvFaction;

        public FieldV2C2TailTabulaRasa(ModContentPack mod)
        {
            try
            {
                int count = 0;

                // T-P0-03: TabulaRasa.Comp_PawnSpawner
                var tSpawner = AccessTools.TypeByName("TabulaRasa.Comp_PawnSpawner");
                if (tSpawner != null)
                {
                    getTickToSpawn = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSpawner, "tickToSpawn"));
                    setTickToSpawn = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSpawner, "tickToSpawn"));
                    getSpawnMax = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSpawner, "spawnMax"));
                    setSpawnMax = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSpawner, "spawnMax"));
                    getSpawnTotal = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSpawner, "spawnTotal"));
                    setSpawnTotal = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSpawner, "spawnTotal"));
                    FieldV2C2Dispatcher.RegisterThingComp(tSpawner, ExposePawnSpawner, includeSubclasses: true);
                    count++;
                }

                // T-P0-04: TabulaRasa.Comp_TraitsOverTime
                var tTraits = AccessTools.TypeByName("TabulaRasa.Comp_TraitsOverTime");
                if (tTraits != null)
                {
                    getNextAttemptTimer = FastField.MakeGetter<int>(AccessTools.DeclaredField(tTraits, "nextAttemptTimer"));
                    setNextAttemptTimer = FastField.MakeSetter<int>(AccessTools.DeclaredField(tTraits, "nextAttemptTimer"));
                    FieldV2C2Dispatcher.RegisterThingComp(tTraits, ExposeTraitsOverTime, includeSubclasses: true);
                    count++;
                }

                // T-P0-05: TabulaRasa.Hediffs.HediffComp_GeneticConversion
                var tConv = AccessTools.TypeByName("TabulaRasa.Hediffs.HediffComp_GeneticConversion");
                if (tConv != null)
                {
                    getFinishingTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tConv, "finishingTick"));
                    setFinishingTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tConv, "finishingTick"));
                    getConvFaction = FastField.MakeGetter<Faction>(AccessTools.DeclaredField(tConv, "faction"));
                    setConvFaction = FastField.MakeSetter<Faction>(AccessTools.DeclaredField(tConv, "faction"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tConv, ExposeGeneticConversion, includeSubclasses: true);
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "neronix17.toolbox: active (" + count + "/3 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "neronix17.toolbox init failed: " + e);
            }
        }

        private static void ExposePawnSpawner(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTickToSpawn, setTickToSpawn, "mp_c2t_tr_tickToSpawn", -1);
            FieldV2C2Scribe.LookInt(inst, getSpawnMax, setSpawnMax, "mp_c2t_tr_spawnMax", -1);
            FieldV2C2Scribe.LookInt(inst, getSpawnTotal, setSpawnTotal, "mp_c2t_tr_spawnTotal", 0);
        }

        private static void ExposeTraitsOverTime(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getNextAttemptTimer, setNextAttemptTimer, "mp_c2t_tr_nextAttemptTimer", -1);
        }

        private static void ExposeGeneticConversion(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getFinishingTick, setFinishingTick, "mp_c2t_tr_gcFinishingTick", -1);
            FieldV2C2TailScribe.LookReference(inst, getConvFaction, setConvFaction, "mp_c2t_tr_gcFaction");
        }
    }

    // =========================================================================
    // 4. T-P0-06 & T-P0-48/49/50: ancot.ancotlibrary — PhysicalShield + 3 Turrets
    // =========================================================================
    [MpCompatFor("ancot.ancotlibrary")]
    internal class FieldV2C2TailAncotLibrary
    {
        // T-P0-06: CompPhysicalShield
        private static Type tShieldStateEnum;
        private static Func<object, bool> getFullStamina;
        private static Action<object, bool> setFullStamina;
        private static Func<object, float> getStamina, getMaxStamina;
        private static Func<object, int> getTicksToReset;
        private static Func<object, object> getShieldStateNote;
        private static Action<object, object> setShieldStateNote;

        // T-P0-48: CompTurretGun_Building
        private static Func<object, LocalTargetInfo> getTbForced;
        private static Action<object, LocalTargetInfo> setTbForced;
        private static Func<object, int> getTbLastAtk;
        private static Action<object, int> setTbLastAtk;
        private static Func<object, string> getTbSavePrefix;

        // T-P0-49: CompTurretGun_Custom
        private static Func<object, LocalTargetInfo> getTcForced;
        private static Action<object, LocalTargetInfo> setTcForced;
        private static Func<object, int> getTcLastAtk;
        private static Action<object, int> setTcLastAtk;
        private static Func<object, string> getTcSavePrefix;

        // T-P0-50: HediffComp_TurretGun
        private static Func<object, LocalTargetInfo> getHtForced;
        private static Action<object, LocalTargetInfo> setHtForced;
        private static Func<object, int> getHtLastAtk;
        private static Action<object, int> setHtLastAtk;
        private static Func<object, string> getHtSavePrefix;

        public FieldV2C2TailAncotLibrary(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2TailAncotLibrary);
                int count = 0;

                // T-P0-06: AncotLibrary.CompPhysicalShield
                var tShield = AccessTools.TypeByName("AncotLibrary.CompPhysicalShield");
                tShieldStateEnum = AccessTools.TypeByName("AncotLibrary.An_ShieldState");
                if (tShield != null)
                {
                    getFullStamina = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tShield, "FullStamina"));
                    setFullStamina = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tShield, "FullStamina"));
                    getStamina = FastField.MakeGetter<float>(AccessTools.DeclaredField(tShield, "stamina"));
                    getTicksToReset = FastField.MakeGetter<int>(AccessTools.DeclaredField(tShield, "ticksToReset"));
                    getMaxStamina = FastField.MakeInstanceFunc0<float>(AccessTools.DeclaredPropertyGetter(tShield, "MaxStamina"));
                    getShieldStateNote = FastField.MakeGetter<object>(AccessTools.DeclaredField(tShield, "ShieldStateNote"));
                    setShieldStateNote = FastField.MakeSetter<object>(AccessTools.DeclaredField(tShield, "ShieldStateNote"));

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tShield, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostPhysicalShieldExpose),
                        label: "WaveC2-Tail AncotLibrary CompPhysicalShield.PostExposeData"))
                        count++;
                }

                // T-P0-48: AncotLibrary.CompTurretGun_Building
                var tTb = AccessTools.TypeByName("AncotLibrary.CompTurretGun_Building");
                var tTbProps = AccessTools.TypeByName("AncotLibrary.CompProperties_TurretGun_Building");
                if (tTb != null)
                {
                    getTbForced = FastField.MakeGetter<LocalTargetInfo>(AccessTools.DeclaredField(tTb, "forcedTarget"));
                    setTbForced = FastField.MakeSetter<LocalTargetInfo>(AccessTools.DeclaredField(tTb, "forcedTarget"));
                    getTbLastAtk = FastField.MakeGetter<int>(AccessTools.DeclaredField(tTb, "lastAttackTargetTick"));
                    setTbLastAtk = FastField.MakeSetter<int>(AccessTools.DeclaredField(tTb, "lastAttackTargetTick"));
                    if (tTbProps != null)
                        getTbSavePrefix = FastField.MakeGetter<string>(AccessTools.DeclaredField(tTbProps, "saveKeysPrefix"));

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tTb, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostTurretBuildingExpose),
                        label: "WaveC2-Tail AncotLibrary CompTurretGun_Building.PostExposeData"))
                        count++;
                }

                // T-P0-49: AncotLibrary.CompTurretGun_Custom
                var tTc = AccessTools.TypeByName("AncotLibrary.CompTurretGun_Custom");
                var tTcProps = AccessTools.TypeByName("AncotLibrary.CompProperties_TurretGun_Custom");
                if (tTc != null)
                {
                    getTcForced = FastField.MakeGetter<LocalTargetInfo>(AccessTools.DeclaredField(tTc, "forcedTarget"));
                    setTcForced = FastField.MakeSetter<LocalTargetInfo>(AccessTools.DeclaredField(tTc, "forcedTarget"));
                    getTcLastAtk = FastField.MakeGetter<int>(AccessTools.DeclaredField(tTc, "lastAttackTargetTick"));
                    setTcLastAtk = FastField.MakeSetter<int>(AccessTools.DeclaredField(tTc, "lastAttackTargetTick"));
                    if (tTcProps != null)
                        getTcSavePrefix = FastField.MakeGetter<string>(AccessTools.DeclaredField(tTcProps, "saveKeysPrefix"));

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tTc, "PostExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostTurretCustomExpose),
                        label: "WaveC2-Tail AncotLibrary CompTurretGun_Custom.PostExposeData"))
                        count++;
                }

                // T-P0-50: AncotLibrary.HediffComp_TurretGun
                var tHt = AccessTools.TypeByName("AncotLibrary.HediffComp_TurretGun");
                var tHtProps = AccessTools.TypeByName("AncotLibrary.HediffCompProperties_TurretGun");
                if (tHt != null)
                {
                    getHtForced = FastField.MakeGetter<LocalTargetInfo>(AccessTools.DeclaredField(tHt, "forcedTarget"));
                    setHtForced = FastField.MakeSetter<LocalTargetInfo>(AccessTools.DeclaredField(tHt, "forcedTarget"));
                    getHtLastAtk = FastField.MakeGetter<int>(AccessTools.DeclaredField(tHt, "lastAttackTargetTick"));
                    setHtLastAtk = FastField.MakeSetter<int>(AccessTools.DeclaredField(tHt, "lastAttackTargetTick"));
                    if (tHtProps != null)
                        getHtSavePrefix = FastField.MakeGetter<string>(AccessTools.DeclaredField(tHtProps, "saveKeysPrefix"));

                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tHt, "CompExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostHediffTurretExpose),
                        label: "WaveC2-Tail AncotLibrary HediffComp_TurretGun.CompExposeData"))
                        count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "ancot.ancotlibrary: active (" + count + "/4 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "ancot.ancotlibrary init failed: " + e);
            }
        }

        private static void PostPhysicalShieldExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;

            if (getFullStamina != null && setFullStamina != null)
            {
                int fullInt = getFullStamina(__instance) ? 1 : 0;
                Scribe_Values.Look(ref fullInt, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2t_ancot_ps_fullStamina"), -1);
                if (Scribe.mode == LoadSaveMode.LoadingVars && fullInt >= 0)
                    setFullStamina(__instance, fullInt != 0);
            }

            if (tShieldStateEnum != null && getShieldStateNote != null && setShieldStateNote != null)
            {
                int stateInt = Convert.ToInt32(getShieldStateNote(__instance));
                Scribe_Values.Look(ref stateInt, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2t_ancot_ps_shieldStateNote"), -1);
                if (Scribe.mode == LoadSaveMode.LoadingVars && stateInt >= 0 && stateInt <= 255)
                    setShieldStateNote(__instance, Enum.ToObject(tShieldStateEnum, (byte)stateInt));
            }

            // Repair pre-patch saves where Initialize() left FullStamina=true on a damaged/resetting shield
            if (Scribe.mode == LoadSaveMode.PostLoadInit && getFullStamina != null && setFullStamina != null && getFullStamina(__instance))
            {
                bool resetting = getTicksToReset != null && getTicksToReset(__instance) > 0;
                bool damaged = false;
                if (!resetting && getStamina != null && getMaxStamina != null && __instance is ThingComp tc && tc.parent != null)
                {
                    try
                    {
                        damaged = getStamina(__instance) < getMaxStamina(__instance) - 0.0001f;
                    }
                    catch { }
                }
                if (resetting || damaged)
                    setFullStamina(__instance, false);
            }
        }

        private static string BuildTurretPrefix(object propsObj, Func<object, string> getPrefix, string basePrefix)
        {
            string pfx = (propsObj != null && getPrefix != null) ? getPrefix(propsObj) : null;
            return string.IsNullOrEmpty(pfx) ? basePrefix : basePrefix + pfx + "_";
        }

        private static void PostTurretBuildingExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            object propsObj = (__instance as ThingComp)?.props;
            string tagBase = BuildTurretPrefix(propsObj, getTbSavePrefix, "mp_c2t_ancot_tb_");
            FieldV2C2TailScribe.LookLocalTargetInfo(__instance, getTbForced, setTbForced, tagBase + "forcedTarget");
            FieldV2C2Scribe.LookInt(__instance, getTbLastAtk, setTbLastAtk, tagBase + "lastAtkTick", 0);
        }

        private static void PostTurretCustomExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            object propsObj = (__instance as ThingComp)?.props;
            string tagBase = BuildTurretPrefix(propsObj, getTcSavePrefix, "mp_c2t_ancot_tc_");
            FieldV2C2TailScribe.LookLocalTargetInfo(__instance, getTcForced, setTcForced, tagBase + "forcedTarget");
            FieldV2C2Scribe.LookInt(__instance, getTcLastAtk, setTcLastAtk, tagBase + "lastAtkTick", 0);
        }

        private static void PostHediffTurretExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            object propsObj = (__instance as HediffComp)?.props;
            string tagBase = BuildTurretPrefix(propsObj, getHtSavePrefix, "mp_c2t_ancot_ht_");
            FieldV2C2TailScribe.LookLocalTargetInfo(__instance, getHtForced, setHtForced, tagBase + "forcedTarget");
            FieldV2C2Scribe.LookInt(__instance, getHtLastAtk, setHtLastAtk, tagBase + "lastAtkTick", 0);
        }
    }

    // =========================================================================
    // 5. T-P0-07: ushanka.glittertechexpansion — WorldComponent_GlittershipChunk
    // =========================================================================
    [MpCompatFor("ushanka.glittertechexpansion")]
    public class FieldV2C2TailGlittertechExpansion
    {
        private static readonly MethodInfo MFindAnyPlayerHomeMap =
            AccessTools.PropertyGetter(typeof(Find), nameof(Find.AnyPlayerHomeMap));
        private static readonly MethodInfo MGetDeterministicRealPlayerHomeMap =
            AccessTools.Method(typeof(FieldV2C2TailGlittertechExpansion), nameof(GetDeterministicRealPlayerHomeMap), Type.EmptyTypes);

        private static Func<object, int> getTicksToFire, getTicksPassed;
        private static Action<object, int> setTicksToFire, setTicksPassed;

        public FieldV2C2TailGlittertechExpansion(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2TailGlittertechExpansion);
                var t = AccessTools.TypeByName("USH_GE.WorldComponent_GlittershipChunk");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "ushanka.glittertechexpansion: WorldComponent_GlittershipChunk not found");
                    return;
                }

                getTicksToFire = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "_ticksToFire"));
                setTicksToFire = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "_ticksToFire"));
                getTicksPassed = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "_ticksPassed"));
                setTicksPassed = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "_ticksPassed"));

                bool okExpose = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "ExposeData", Type.EmptyTypes),
                    me,
                    postfix: nameof(PostGlittershipExpose),
                    label: "WaveC2-Tail USH_GE WorldComponent_GlittershipChunk.ExposeData");

                bool okCtor = Track2SMF.Patch(
                    AccessTools.DeclaredConstructor(t, new[] { typeof(World) }),
                    me,
                    prefix: nameof(PreGlittershipCtor),
                    finalizer: nameof(FinGlittershipCtor),
                    prefixPriority: Priority.First,
                    label: "WaveC2-Tail USH_GE WorldComponent_GlittershipChunk..ctor Rand isolate");

                bool okFire = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "FireEvent", Type.EmptyTypes),
                    me,
                    transpiler: nameof(TranspileFireEvent),
                    label: "WaveC2-Tail USH_GE WorldComponent_GlittershipChunk.FireEvent deterministic home map");

                Log.Message(FieldV2C2TailScribe.Tag + "ushanka.glittertechexpansion: active (expose=" + okExpose + ", ctor=" + okCtor + ", fire=" + okFire + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "ushanka.glittertechexpansion init failed: " + e);
            }
        }

        private static void PreGlittershipCtor(out bool __state)
        {
            if (MP.IsInMultiplayer && Scribe.mode != LoadSaveMode.Inactive)
            {
                Rand.PushState(0x4745434B);
                __state = true;
                return;
            }
            __state = false;
        }

        private static Exception FinGlittershipCtor(bool __state, Exception __exception)
        {
            if (__state)
                Rand.PopState();
            return __exception;
        }

        public static Map GetDeterministicRealPlayerHomeMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.AnyPlayerHomeMap;

            var maps = Find.Maps;
            if (maps == null)
                return null;

            Map best = null;
            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m == null) continue;
                if (!FieldV2C4Util.IsRealPlayerHome(m)) continue;
                if (best == null || m.uniqueID < best.uniqueID)
                    best = m;
            }
            return best;
        }

        private static IEnumerable<CodeInstruction> TranspileFireEvent(
            IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;

            if (MFindAnyPlayerHomeMap != null && MGetDeterministicRealPlayerHomeMap != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Calls(MFindAnyPlayerHomeMap))
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = MGetDeterministicRealPlayerHomeMap;
                        replaced++;
                    }
                }
            }

            if (replaced == 0)
            {
                Log.Warning(FieldV2C2TailScribe.Tag + "TranspileFireEvent matched 0 calls in "
                    + (original != null ? original.DeclaringType?.FullName + "." + original.Name : "unknown"));
            }

            return list;
        }

        private static void PostGlittershipExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (getTicksToFire != null && setTicksToFire != null)
            {
                int ttf = getTicksToFire(__instance);
                Scribe_Values.Look(ref ttf, "mp_c2t_ge_ticksToFire", int.MinValue);
                if (Scribe.mode == LoadSaveMode.LoadingVars && ttf != int.MinValue)
                    setTicksToFire(__instance, ttf);
            }
            FieldV2C2Scribe.LookInt(__instance, getTicksPassed, setTicksPassed, "mp_c2t_ge_ticksPassed", 0);
        }
    }

    // =========================================================================
    // 6. T-P0-08: dubwise.rimatomics — CompRimatomicsShield
    // =========================================================================
    [MpCompatFor("dubwise.rimatomics")]
    internal class FieldV2C2TailRimatomics
    {
        private static Func<object, int> getTicksToReset;
        private static Action<object, int> setTicksToReset;
        private static Func<object, float> getRadius;
        private static Action<object, float> setRadius;

        public FieldV2C2TailRimatomics(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Rimatomics.CompRimatomicsShield");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "dubwise.rimatomics: CompRimatomicsShield not found");
                    return;
                }

                getTicksToReset = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "ticksToReset"));
                setTicksToReset = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "ticksToReset"));
                getRadius = FastField.MakeGetter<float>(AccessTools.DeclaredField(t, "Radius"));
                setRadius = FastField.MakeSetter<float>(AccessTools.DeclaredField(t, "Radius"));

                bool ok = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "PostExposeData", Type.EmptyTypes),
                    typeof(FieldV2C2TailRimatomics),
                    postfix: nameof(PostShieldExpose),
                    label: "WaveC2-Tail Rimatomics CompRimatomicsShield.PostExposeData");

                Log.Message(FieldV2C2TailScribe.Tag + "dubwise.rimatomics: active (ok=" + ok + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "dubwise.rimatomics init failed: " + e);
            }
        }

        private static void PostShieldExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getTicksToReset, setTicksToReset, "mp_c2t_rimat_ticksToReset", -1);
            if (getRadius != null && setRadius != null)
            {
                float r = getRadius(__instance);
                Scribe_Values.Look(ref r, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2t_rimat_radius"), -1f);
                if (Scribe.mode == LoadSaveMode.LoadingVars && r >= 0f)
                    setRadius(__instance, r);
            }
        }
    }

    // =========================================================================
    // 7. T-P0-09 & T-P0-32/33: vanillaexpanded.vgeneticse — CompExploder,
    //    HediffComp_PeriodicWounds, HediffComp_Vomiting
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vgeneticse")]
    internal class FieldV2C2TailVanillaGenetics
    {
        // T-P0-09: CompExploder
        private static Func<object, float> getWickCounter, getWickTimeAdjusted;
        private static Action<object, float> setWickCounter, setWickTimeAdjusted;
        private static Func<object, bool> getHasInitialized;
        private static Action<object, bool> setHasInitialized;

        // T-P0-32: HediffComp_PeriodicWounds
        private static Func<object, int> getPeriodicWoundsCounter;
        private static Action<object, int> setPeriodicWoundsCounter;

        // T-P0-33: HediffComp_Vomiting
        private static Func<object, int> getVomitingCounter;
        private static Action<object, int> setVomitingCounter;

        public FieldV2C2TailVanillaGenetics(ModContentPack mod)
        {
            try
            {
                int count = 0;

                // T-P0-09: GeneticRim.CompExploder
                var tExploder = AccessTools.TypeByName("GeneticRim.CompExploder");
                if (tExploder != null)
                {
                    getWickCounter = FastField.MakeGetter<float>(AccessTools.DeclaredField(tExploder, "wickCounter"));
                    setWickCounter = FastField.MakeSetter<float>(AccessTools.DeclaredField(tExploder, "wickCounter"));
                    getWickTimeAdjusted = FastField.MakeGetter<float>(AccessTools.DeclaredField(tExploder, "wickTimeSecondsAdjusted"));
                    setWickTimeAdjusted = FastField.MakeSetter<float>(AccessTools.DeclaredField(tExploder, "wickTimeSecondsAdjusted"));
                    getHasInitialized = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tExploder, "hasInitialized"));
                    setHasInitialized = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tExploder, "hasInitialized"));
                    FieldV2C2Dispatcher.RegisterThingComp(tExploder, ExposeExploder);
                    count++;
                }

                // T-P0-32: GeneticRim.HediffComp_PeriodicWounds
                var tPeriodic = AccessTools.TypeByName("GeneticRim.HediffComp_PeriodicWounds");
                if (tPeriodic != null)
                {
                    getPeriodicWoundsCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(tPeriodic, "checkDownCounter"));
                    setPeriodicWoundsCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(tPeriodic, "checkDownCounter"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tPeriodic, ExposePeriodicWounds);

                    var mTick = AccessTools.DeclaredMethod(tPeriodic, "CompPostTick", new[] { typeof(float).MakeByRefType() });
                    Track2SMF.Patch(
                        mTick,
                        typeof(FieldV2C2TailScribe),
                        transpiler: nameof(FieldV2C2TailScribe.TranspileSystemRandomNextDouble),
                        label: "WaveC2-Tail GeneticRim HediffComp_PeriodicWounds.CompPostTick NextDouble");
                    count++;
                }

                // T-P0-33: GeneticRim.HediffComp_Vomiting
                var tVomit = AccessTools.TypeByName("GeneticRim.HediffComp_Vomiting");
                if (tVomit != null)
                {
                    getVomitingCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(tVomit, "checkDownCounter"));
                    setVomitingCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(tVomit, "checkDownCounter"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tVomit, ExposeVomiting);
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "vanillaexpanded.vgeneticse: active (" + count + "/3 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "vanillaexpanded.vgeneticse init failed: " + e);
            }
        }

        private static void ExposeExploder(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookFloat(inst, getWickCounter, setWickCounter, "mp_c2t_vge_wickCounter", 0f);
            FieldV2C2Scribe.LookFloat(inst, getWickTimeAdjusted, setWickTimeAdjusted, "mp_c2t_vge_wickTimeAdj", 0f);
            FieldV2C2Scribe.LookBool(inst, getHasInitialized, setHasInitialized, "mp_c2t_vge_hasInit", false);
        }

        private static void ExposePeriodicWounds(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getPeriodicWoundsCounter, setPeriodicWoundsCounter, "mp_c2t_vge_pwCheckDown", 0);
        }

        private static void ExposeVomiting(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getVomitingCounter, setVomitingCounter, "mp_c2t_vge_vomitCheckDown", 0);
        }
    }

    // =========================================================================
    // 8. T-P0-10: biomesteam.coreframework — CompPassiveSelfHeal
    // =========================================================================
    [MpCompatFor("biomesteam.coreframework")]
    internal class FieldV2C2TailBiomesCore
    {
        private static Func<object, int> getCooldownTicks;
        private static Action<object, int> setCooldownTicks;

        public FieldV2C2TailBiomesCore(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("BiomesCore.CompPassiveSelfHeal");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "biomesteam.coreframework: CompPassiveSelfHeal not found");
                    return;
                }

                getCooldownTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "_cooldownTicks"));
                setCooldownTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "_cooldownTicks"));
                FieldV2C2Dispatcher.RegisterThingComp(t, ExposePassiveSelfHeal);
                Log.Message(FieldV2C2TailScribe.Tag + "biomesteam.coreframework: CompPassiveSelfHeal active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "biomesteam.coreframework init failed: " + e);
            }
        }

        private static void ExposePassiveSelfHeal(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getCooldownTicks, setCooldownTicks, "mp_c2t_bc_selfHealCd", 0);
        }
    }

    // =========================================================================
    // 9. T-P0-11: vanillaexpanded.vfefarming — CompScaresAnimals + Building_Scarecrow
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vfefarming")]
    internal class FieldV2C2TailVfeFarming
    {
        private struct OwnerPushState
        {
            public bool Pushed;
            public Map Map;
        }

        private static Func<object, bool> getAffectCA;
        private static Action<object, bool> setAffectCA;
        private static Type tBuildingScarecrow;
        private static Func<object, bool> getShouldScare;

        public FieldV2C2TailVfeFarming(ModContentPack mod)
        {
            try
            {
                var tComp = AccessTools.TypeByName("VFEF.CompScaresAnimals");
                if (tComp == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "vanillaexpanded.vfefarming: CompScaresAnimals not found");
                    return;
                }

                getAffectCA = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tComp, "affectCA"));
                setAffectCA = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tComp, "affectCA"));

                tBuildingScarecrow = AccessTools.TypeByName("VFEF.Building_Scarecrow");
                if (tBuildingScarecrow != null)
                    getShouldScare = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tBuildingScarecrow, "shouldScare"));

                bool okScare = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tComp, "ScareAnimals", Type.EmptyTypes),
                    typeof(FieldV2C2TailVfeFarming),
                    prefix: nameof(PreScareAnimals),
                    finalizer: nameof(FinScareAnimals),
                    prefixPriority: Priority.First,
                    label: "WaveC2-Tail VFEF CompScaresAnimals.ScareAnimals owner push");

                FieldV2C2Dispatcher.RegisterThingComp(tComp, ExposeScaresAnimals);
                Log.Message(FieldV2C2TailScribe.Tag + "vanillaexpanded.vfefarming: CompScaresAnimals active (scareOwnerPush=" + okScare + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "vanillaexpanded.vfefarming init failed: " + e);
            }
        }

        private static void PreScareAnimals(ThingComp __instance, out OwnerPushState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.parent == null)
                return;

            var parent = __instance.parent;
            var map = parent.Map;
            var owner = FieldV2NewModsUtil.IsRealPlayer(parent.Faction)
                ? parent.Faction
                : (FieldV2NewModsUtil.IsRealPlayer(map?.ParentFaction)
                    ? map.ParentFaction
                    : FullCust3.LowestRealPlayer());
            __state.Pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out __state.Map);
        }

        private static Exception FinScareAnimals(OwnerPushState __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.Pushed, __state.Map);
            return __exception;
        }

        private static void ExposeScaresAnimals(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null || getAffectCA == null || setAffectCA == null) return;

            int saved = getAffectCA(inst) ? 1 : 0;
            Scribe_Values.Look(ref saved, FieldV2C2Scribe.ResolveTag(inst, "mp_c2t_vfef_affectCA"), -1);
            if (Scribe.mode == LoadSaveMode.LoadingVars && saved >= 0)
                setAffectCA(inst, saved != 0);

            if (Scribe.mode == LoadSaveMode.PostLoadInit
                && inst is ThingComp tc
                && tc.parent != null
                && tBuildingScarecrow != null
                && tBuildingScarecrow.IsInstanceOfType(tc.parent)
                && getShouldScare != null)
            {
                setAffectCA(inst, getShouldScare(tc.parent));
            }
        }
    }

    // =========================================================================
    // 10. T-P0-12/13: grimworld.framework — HediffComp_GW_Parry & StageAttackProgress
    // =========================================================================
    [MpCompatFor("grimworld.framework")]
    internal class FieldV2C2TailGrimworld
    {
        // T-P0-12: GWParryShield.HediffComp_GW_Parry
        private static Func<object, bool> getIsTriggered;
        private static Action<object, bool> setIsTriggered;
        private static Func<object, int> getParryCooldown;
        private static Action<object, int> setParryCooldown;

        // T-P0-13: HediffStageAttackProgress.HediffComp_StageAttackProgress
        private static Func<object, int> getTimesAttacked, getLastTick;
        private static Action<object, int> setTimesAttacked, setLastTick;

        public FieldV2C2TailGrimworld(ModContentPack mod)
        {
            try
            {
                int count = 0;

                var tParry = AccessTools.TypeByName("GWParryShield.HediffComp_GW_Parry");
                if (tParry != null)
                {
                    getIsTriggered = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tParry, "isTriggered"));
                    setIsTriggered = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tParry, "isTriggered"));
                    getParryCooldown = FastField.MakeGetter<int>(AccessTools.DeclaredField(tParry, "parryCooldown"));
                    setParryCooldown = FastField.MakeSetter<int>(AccessTools.DeclaredField(tParry, "parryCooldown"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tParry, ExposeParry);
                    count++;
                }

                var tStage = AccessTools.TypeByName("HediffStageAttackProgress.HediffComp_StageAttackProgress");
                if (tStage != null)
                {
                    getTimesAttacked = FastField.MakeGetter<int>(AccessTools.DeclaredField(tStage, "timesAttacked"));
                    setTimesAttacked = FastField.MakeSetter<int>(AccessTools.DeclaredField(tStage, "timesAttacked"));
                    getLastTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tStage, "lastTick"));
                    setLastTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tStage, "lastTick"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tStage, ExposeStageAttack);
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "grimworld.framework: active (" + count + "/2 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "grimworld.framework init failed: " + e);
            }
        }

        private static void ExposeParry(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookBool(inst, getIsTriggered, setIsTriggered, "mp_c2t_gw_parryTriggered", false);
            FieldV2C2Scribe.LookInt(inst, getParryCooldown, setParryCooldown, "mp_c2t_gw_parryCooldown", 0);
        }

        private static void ExposeStageAttack(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTimesAttacked, setTimesAttacked, "mp_c2t_gw_stageTimesAtk", 0);
            FieldV2C2Scribe.LookInt(inst, getLastTick, setLastTick, "mp_c2t_gw_stageLastTick", 0);
        }
    }

    // =========================================================================
    // 11. T-P0-14 & T-P0-43: mortis.apexmechanoids — GasSpreadManager+SpreadJob, CompUnity
    // =========================================================================
    [MpCompatFor("mortis.apexmechanoids")]
    internal class FieldV2C2TailApexMechanoids
    {
        private sealed class UnityOffsetBox
        {
            public bool HasValue;
            public int Value;
        }

        // T-P0-14: GasSpreadManager+SpreadJob
        private static Func<object, ThingDef> getGasDef;
        private static Action<object, ThingDef> setGasDef;
        private static Func<object, IntVec3> getCenter;
        private static Action<object, IntVec3> setCenter;
        private static Func<object, float> getMaxRadius, getCurrentRadius;
        private static Action<object, float> setMaxRadius, setCurrentRadius;
        private static Func<object, int> getSpreadInterval, getTicksUntilNext;
        private static Action<object, int> setSpreadInterval, setTicksUntilNext;

        // T-P0-43: CompUnity
        private static Func<object, int> getUnityTickOffset;
        private static Action<object, int> setUnityTickOffset;
        private static readonly ConditionalWeakTable<object, UnityOffsetBox> RestoredUnityOffsets =
            new ConditionalWeakTable<object, UnityOffsetBox>();

        public FieldV2C2TailApexMechanoids(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2TailApexMechanoids);
                int count = 0;

                // T-P0-14: ApexMechanoids.GasSpreadManager+SpreadJob
                var tSpread = AccessTools.TypeByName("ApexMechanoids.GasSpreadManager+SpreadJob")
                    ?? AccessTools.TypeByName("ApexMechanoids.GasSpreadManager")
                        ?.GetNestedType("SpreadJob", BindingFlags.NonPublic | BindingFlags.Public);
                if (tSpread != null)
                {
                    getGasDef = FastField.MakeGetter<ThingDef>(AccessTools.DeclaredField(tSpread, "gasDef"));
                    setGasDef = FastField.MakeSetter<ThingDef>(AccessTools.DeclaredField(tSpread, "gasDef"));
                    getCenter = FastField.MakeGetter<IntVec3>(AccessTools.DeclaredField(tSpread, "center"));
                    setCenter = FastField.MakeSetter<IntVec3>(AccessTools.DeclaredField(tSpread, "center"));
                    getMaxRadius = FastField.MakeGetter<float>(AccessTools.DeclaredField(tSpread, "maxRadius"));
                    setMaxRadius = FastField.MakeSetter<float>(AccessTools.DeclaredField(tSpread, "maxRadius"));
                    getSpreadInterval = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSpread, "spreadIntervalTicks"));
                    setSpreadInterval = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSpread, "spreadIntervalTicks"));
                    getCurrentRadius = FastField.MakeGetter<float>(AccessTools.DeclaredField(tSpread, "currentRadius"));
                    setCurrentRadius = FastField.MakeSetter<float>(AccessTools.DeclaredField(tSpread, "currentRadius"));
                    getTicksUntilNext = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSpread, "ticksUntilNextSpread"));
                    setTicksUntilNext = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSpread, "ticksUntilNextSpread"));
                    FieldV2C2Dispatcher.RegisterMapComponent(tSpread, ExposeSpreadJob);
                    count++;
                }

                // T-P0-43: ApexMechanoids.CompUnity
                var tUnity = AccessTools.TypeByName("ApexMechanoids.CompUnity");
                if (tUnity != null)
                {
                    getUnityTickOffset = FastField.MakeGetter<int>(AccessTools.DeclaredField(tUnity, "tickOffset"));
                    setUnityTickOffset = FastField.MakeSetter<int>(AccessTools.DeclaredField(tUnity, "tickOffset"));
                    FieldV2C2Dispatcher.RegisterThingComp(tUnity, ExposeCompUnity);

                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tUnity, "PostSpawnSetup", new[] { typeof(bool) }),
                        me,
                        prefix: nameof(PreUnityPostSpawnSetup),
                        prefixPriority: Priority.First,
                        label: "WaveC2-Tail ApexMechanoids CompUnity.PostSpawnSetup preserve tickOffset");
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "mortis.apexmechanoids: active (" + count + "/2 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "mortis.apexmechanoids init failed: " + e);
            }
        }

        private static void ExposeSpreadJob(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2TailScribe.LookDef(inst, getGasDef, setGasDef, "mp_c2t_apex_spreadGasDef");
            FieldV2C2Scribe.LookIntVec3(inst, getCenter, setCenter, "mp_c2t_apex_spreadCenter", IntVec3.Invalid);
            FieldV2C2Scribe.LookFloat(inst, getMaxRadius, setMaxRadius, "mp_c2t_apex_spreadMaxRad", 0f);
            FieldV2C2Scribe.LookInt(inst, getSpreadInterval, setSpreadInterval, "mp_c2t_apex_spreadIntv", 0);
            FieldV2C2Scribe.LookFloat(inst, getCurrentRadius, setCurrentRadius, "mp_c2t_apex_spreadCurRad", 0f);
            FieldV2C2Scribe.LookInt(inst, getTicksUntilNext, setTicksUntilNext, "mp_c2t_apex_spreadNext", 0);
        }

        private static void ExposeCompUnity(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null || getUnityTickOffset == null || setUnityTickOffset == null) return;
            int offset = getUnityTickOffset(inst);
            Scribe_Values.Look(ref offset, FieldV2C2Scribe.ResolveTag(inst, "mp_c2t_apex_unityTickOffset"), -1);
            if (Scribe.mode == LoadSaveMode.LoadingVars && offset >= 0)
            {
                setUnityTickOffset(inst, offset);
                var box = RestoredUnityOffsets.GetOrCreateValue(inst);
                box.HasValue = true;
                box.Value = offset;
            }
        }

        private static bool PreUnityPostSpawnSetup(object __instance, bool respawningAfterLoad)
        {
            if (MP.IsInMultiplayer && respawningAfterLoad && __instance != null
                && RestoredUnityOffsets.TryGetValue(__instance, out var box) && box.HasValue)
            {
                box.HasValue = false;
                setUnityTickOffset?.Invoke(__instance, box.Value);
                return false;
            }
            return true;
        }
    }

    // =========================================================================
    // 12. T-P0-15: toxicbuckle565.imperialknightsoftherim — CompKnightHead
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    internal class FieldV2C2TailImperialKnights
    {
        private static Func<object, int> getLastShieldHit, getLastIonHit, getLastMovedTick;
        private static Action<object, int> setLastShieldHit, setLastIonHit, setLastMovedTick;
        private static Func<object, float> getIonAutoAngle;
        private static Action<object, float> setIonAutoAngle;

        public FieldV2C2TailImperialKnights(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("LIK.CompKnightHead");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "toxicbuckle565.imperialknightsoftherim: CompKnightHead not found");
                    return;
                }

                getLastShieldHit = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "lastShieldHit"));
                setLastShieldHit = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "lastShieldHit"));
                getLastIonHit = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "lastIonHit"));
                setLastIonHit = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "lastIonHit"));
                getIonAutoAngle = FastField.MakeGetter<float>(AccessTools.DeclaredField(t, "ionAutoAngle"));
                setIonAutoAngle = FastField.MakeSetter<float>(AccessTools.DeclaredField(t, "ionAutoAngle"));
                getLastMovedTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "lastMovedTick"));
                setLastMovedTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "lastMovedTick"));

                bool ok = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "PostExposeData", Type.EmptyTypes),
                    typeof(FieldV2C2TailImperialKnights),
                    postfix: nameof(PostKnightHeadExpose),
                    label: "WaveC2-Tail LIK CompKnightHead.PostExposeData");

                Log.Message(FieldV2C2TailScribe.Tag + "toxicbuckle565.imperialknightsoftherim: CompKnightHead active (ok=" + ok + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "toxicbuckle565.imperialknightsoftherim init failed: " + e);
            }
        }

        private static void PostKnightHeadExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getLastShieldHit, setLastShieldHit, "mp_c2t_lik_lastShieldHit", -99999);
            FieldV2C2Scribe.LookInt(__instance, getLastIonHit, setLastIonHit, "mp_c2t_lik_lastIonHit", 0);
            FieldV2C2Scribe.LookFloat(__instance, getIonAutoAngle, setIonAutoAngle, "mp_c2t_lik_ionAutoAngle", -1f);
            FieldV2C2Scribe.LookInt(__instance, getLastMovedTick, setLastMovedTick, "mp_c2t_lik_lastMovedTick", 0);
        }
    }

    // =========================================================================
    // 13. T-P0-16: scurvyez.firefliestwo — JobDriver_ChaseFireflies & NightlySpawning
    // =========================================================================
    [MpCompatFor("scurvyez.firefliestwo")]
    internal class FieldV2C2TailFirefliesTwo
    {
        private sealed class NightlySpawningLoadBox
        {
            public bool AllColumnsValidated;
            public List<IntVec3> ValidEmissionCells;
            public bool HasMeshCurrentColumn;
            public int MeshCurrentColumn;
            public List<IntVec3> MeshValidCells;
        }

        private static Func<object, int> getTickCounter, getRandomTickInterval, getWaitCounter;
        private static Action<object, int> setTickCounter, setRandomTickInterval, setWaitCounter;
        private static Func<object, bool> getWaitingAtCell;
        private static Action<object, bool> setWaitingAtCell;

        private static Func<object, List<IntVec3>> getValidChaseCells;
        private static Action<object, List<IntVec3>> setValidChaseCells;
        private static Func<object, bool> getAllColumnsValidated;
        private static Action<object, bool> setAllColumnsValidated;
        private static Func<object, List<IntVec3>> getValidEmissionCells;
        private static Action<object, List<IntVec3>> setValidEmissionCells;
        private static Func<object, object> getMeshManager;
        private static Func<object, Mesh> getSpawnAreaMesh;
        private static Func<object, ParticleSystem> getParticleSystem;
        private static Action<object> callUpdateParticleSystemParameters;

        private static Func<object, int> getMeshCurrentColumn;
        private static Action<object, int> setMeshCurrentColumn;
        private static Func<object, List<IntVec3>> getMeshValidCells;
        private static Action<object, Mesh> callConstructMesh;

        private static readonly ConditionalWeakTable<object, NightlySpawningLoadBox> PendingLoadState =
            new ConditionalWeakTable<object, NightlySpawningLoadBox>();

        public FieldV2C2TailFirefliesTwo(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2C2TailFirefliesTwo);
                int count = 0;

                var tJob = AccessTools.TypeByName("FirefliesTwoO.JobDriver_ChaseFireflies");
                if (tJob != null)
                {
                    getTickCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(tJob, "_tickCounter"));
                    setTickCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(tJob, "_tickCounter"));
                    getRandomTickInterval = FastField.MakeGetter<int>(AccessTools.DeclaredField(tJob, "_randomTickInterval"));
                    setRandomTickInterval = FastField.MakeSetter<int>(AccessTools.DeclaredField(tJob, "_randomTickInterval"));
                    getWaitCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(tJob, "_waitCounter"));
                    setWaitCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(tJob, "_waitCounter"));
                    getWaitingAtCell = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tJob, "_waitingAtCell"));
                    setWaitingAtCell = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tJob, "_waitingAtCell"));
                    FieldV2C2Dispatcher.RegisterJobDriver(tJob, ExposeChaseFireflies);
                    count++;
                }

                var tMap = AccessTools.TypeByName("FirefliesTwoO.MapComponent_NightlySpawning");
                var tMesh = AccessTools.TypeByName("FirefliesTwoO.MeshManager");
                if (tMap != null)
                {
                    getValidChaseCells = FastField.MakeInstanceFunc0<List<IntVec3>>(AccessTools.DeclaredPropertyGetter(tMap, "ValidChaseCells"));
                    setValidChaseCells = FastField.MakeInstanceAction1<List<IntVec3>>(AccessTools.DeclaredPropertySetter(tMap, "ValidChaseCells"));
                    getAllColumnsValidated = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tMap, "_allColumnsValidated"));
                    setAllColumnsValidated = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tMap, "_allColumnsValidated"));
                    getValidEmissionCells = FastField.MakeGetter<List<IntVec3>>(AccessTools.DeclaredField(tMap, "_validEmissionCells"));
                    setValidEmissionCells = FastField.MakeSetter<List<IntVec3>>(AccessTools.DeclaredField(tMap, "_validEmissionCells"));
                    getMeshManager = FastField.MakeGetter<object>(AccessTools.DeclaredField(tMap, "_meshManager"));
                    getSpawnAreaMesh = FastField.MakeGetter<Mesh>(AccessTools.DeclaredField(tMap, "_spawnAreaMesh"));
                    getParticleSystem = FastField.MakeGetter<ParticleSystem>(AccessTools.DeclaredField(tMap, "_particleSystem"));
                    callUpdateParticleSystemParameters = FastField.MakeInstanceVoid0(AccessTools.DeclaredMethod(tMap, "UpdateParticleSystemParameters", Type.EmptyTypes));

                    if (tMesh != null)
                    {
                        getMeshCurrentColumn = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMesh, "_currentColumn"));
                        setMeshCurrentColumn = FastField.MakeSetter<int>(AccessTools.DeclaredField(tMesh, "_currentColumn"));
                        // _validCells is readonly on MeshManager; mutate in place via getter.
                        getMeshValidCells = FastField.MakeGetter<List<IntVec3>>(AccessTools.DeclaredField(tMesh, "_validCells"));
                        callConstructMesh = FastField.MakeInstanceAction1<Mesh>(AccessTools.DeclaredMethod(tMesh, "ConstructMesh", new[] { typeof(Mesh) }));
                    }

                    bool okExpose = Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tMap, "ExposeData", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostNightlySpawningExpose),
                        label: "WaveC2-Tail FirefliesTwoO MapComponent_NightlySpawning.ExposeData");

                    bool okInit = Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tMap, "InitializeMapSystems", Type.EmptyTypes),
                        me,
                        postfix: nameof(PostInitializeMapSystems),
                        label: "WaveC2-Tail FirefliesTwoO MapComponent_NightlySpawning.InitializeMapSystems");

                    if (okExpose && okInit)
                        count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "scurvyez.firefliestwo: active (" + count + "/2 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "scurvyez.firefliestwo init failed: " + e);
            }
        }

        private static void ExposeChaseFireflies(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTickCounter, setTickCounter, "mp_c2t_ff_tickCounter", 0);
            FieldV2C2Scribe.LookInt(inst, getRandomTickInterval, setRandomTickInterval, "mp_c2t_ff_randInterval", 0);
            FieldV2C2Scribe.LookInt(inst, getWaitCounter, setWaitCounter, "mp_c2t_ff_waitCounter", 0);
            FieldV2C2Scribe.LookBool(inst, getWaitingAtCell, setWaitingAtCell, "mp_c2t_ff_waitingAtCell", false);
        }

        private static void PostNightlySpawningExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;

            if (getValidChaseCells != null && setValidChaseCells != null)
            {
                List<IntVec3> chaseCopy = null;
                if (Scribe.mode == LoadSaveMode.Saving)
                {
                    var live = getValidChaseCells(__instance);
                    if (live != null)
                        chaseCopy = new List<IntVec3>(live);
                }
                Scribe_Collections.Look(ref chaseCopy, "mp_c2t_ff_validChaseCells", LookMode.Value);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                    setValidChaseCells(__instance, chaseCopy);
            }

            bool allColsValidated = getAllColumnsValidated != null && getAllColumnsValidated(__instance);
            Scribe_Values.Look(ref allColsValidated, "mp_c2t_ff_allColsValidated", false);

            List<IntVec3> emissionCopy = null;
            if (Scribe.mode == LoadSaveMode.Saving && getValidEmissionCells != null)
            {
                var liveEmission = getValidEmissionCells(__instance);
                if (liveEmission != null)
                    emissionCopy = new List<IntVec3>(liveEmission);
            }
            Scribe_Collections.Look(ref emissionCopy, "mp_c2t_ff_validEmissionCells", LookMode.Value);

            int meshCurCol = -1;
            List<IntVec3> meshValidCopy = null;
            if (Scribe.mode == LoadSaveMode.Saving && getMeshManager != null)
            {
                var meshMgr = getMeshManager(__instance);
                if (meshMgr != null)
                {
                    if (getMeshCurrentColumn != null)
                        meshCurCol = getMeshCurrentColumn(meshMgr);
                    var liveMeshCells = getMeshValidCells?.Invoke(meshMgr);
                    if (liveMeshCells != null)
                        meshValidCopy = new List<IntVec3>(liveMeshCells);
                }
            }
            Scribe_Values.Look(ref meshCurCol, "mp_c2t_ff_meshCurCol", -1);
            Scribe_Collections.Look(ref meshValidCopy, "mp_c2t_ff_meshValidCells", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                setAllColumnsValidated?.Invoke(__instance, allColsValidated);
                setValidEmissionCells?.Invoke(__instance, emissionCopy);

                PendingLoadState.Remove(__instance);
                if (allColsValidated || emissionCopy != null || meshCurCol >= 0 || meshValidCopy != null)
                {
                    var box = PendingLoadState.GetOrCreateValue(__instance);
                    box.AllColumnsValidated = allColsValidated;
                    box.ValidEmissionCells = emissionCopy;
                    box.HasMeshCurrentColumn = meshCurCol >= 0;
                    box.MeshCurrentColumn = meshCurCol;
                    box.MeshValidCells = meshValidCopy;
                }
            }
        }

        private static void PostInitializeMapSystems(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (!PendingLoadState.TryGetValue(__instance, out var box)) return;
            PendingLoadState.Remove(__instance);

            setAllColumnsValidated?.Invoke(__instance, box.AllColumnsValidated);

            var meshMgr = getMeshManager?.Invoke(__instance);
            List<IntVec3> meshValidList = null;
            if (meshMgr != null)
            {
                if (box.HasMeshCurrentColumn && setMeshCurrentColumn != null)
                    setMeshCurrentColumn(meshMgr, box.MeshCurrentColumn);

                meshValidList = getMeshValidCells?.Invoke(meshMgr);
                if (meshValidList != null)
                {
                    meshValidList.Clear();
                    if (box.MeshValidCells != null)
                        meshValidList.AddRange(box.MeshValidCells);
                    else if (box.AllColumnsValidated && box.ValidEmissionCells != null)
                        meshValidList.AddRange(box.ValidEmissionCells);
                }
            }

            List<IntVec3> restoredEmission = box.ValidEmissionCells != null
                ? new List<IntVec3>(box.ValidEmissionCells)
                : (box.AllColumnsValidated ? meshValidList : null);
            setValidEmissionCells?.Invoke(__instance, restoredEmission);

            if (box.AllColumnsValidated)
            {
                var ps = getParticleSystem?.Invoke(__instance);
                var mesh = getSpawnAreaMesh?.Invoke(__instance);
                if (ps != null && mesh != null)
                {
                    try
                    {
                        if (meshMgr != null && callConstructMesh != null)
                            callConstructMesh(meshMgr, mesh);
                        var shape = ps.shape;
                        shape.mesh = mesh;
                        if (restoredEmission != null && callUpdateParticleSystemParameters != null)
                            callUpdateParticleSystemParameters(__instance);
                    }
                    catch (Exception e)
                    {
                        Log.Warning(FieldV2C2TailScribe.Tag + "scurvyez.firefliestwo PostInitializeMapSystems visual rebuild failed: " + e.Message);
                    }
                }
            }
        }
    }

    // =========================================================================
    // 14. T-P0-17: dprtf.darkpsychicrituals.sentinel — Comp_SmallPsychicRitualSpot
    // =========================================================================
    [MpCompatFor("dprtf.darkpsychicrituals.sentinel")]
    internal class FieldV2C2TailDarkPsychicRituals
    {
        private delegate bool ObstructedCellFoundDelegate(IntVec3 pos, Map map, out Thing thing);

        private static Func<object, bool> getObstructed;
        private static Action<object, bool> setObstructed;
        private static Func<object, int> getCheckedTick;
        private static Action<object, int> setCheckedTick;
        private static ObstructedCellFoundDelegate callObstructedCellFound;

        public FieldV2C2TailDarkPsychicRituals(ModContentPack mod)
        {
            try
            {
                var tSpot = AccessTools.TypeByName("MorePsyRitualsSTNL.Comp_SmallPsychicRitualSpot");
                var tPlaceWorker = AccessTools.TypeByName("MorePsyRitualsSTNL.PlaceWorker_SmallPsychicRitualSpot");
                if (tSpot == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "dprtf.darkpsychicrituals.sentinel: Comp_SmallPsychicRitualSpot not found");
                    return;
                }

                getObstructed = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tSpot, "obstructed"));
                setObstructed = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tSpot, "obstructed"));
                getCheckedTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSpot, "checkedTick"));
                setCheckedTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSpot, "checkedTick"));

                if (tPlaceWorker != null)
                {
                    var mObs = AccessTools.DeclaredMethod(
                        tPlaceWorker,
                        "ObstructedCellFound",
                        new[] { typeof(IntVec3), typeof(Map), typeof(Thing).MakeByRefType() });
                    if (mObs != null)
                        callObstructedCellFound = (ObstructedCellFoundDelegate)Delegate.CreateDelegate(typeof(ObstructedCellFoundDelegate), mObs);
                }

                bool okUi = Track2SMF.Patch(
                    AccessTools.DeclaredPropertyGetter(tSpot, "Obstructed"),
                    typeof(FieldV2C2TailDarkPsychicRituals),
                    prefix: nameof(PreGetObstructed),
                    prefixPriority: Priority.First,
                    label: "WaveC2-Tail DarkPsychicRituals Comp_SmallPsychicRitualSpot.get_Obstructed read-only UI");

                FieldV2C2Dispatcher.RegisterThingComp(tSpot, ExposeRitualSpot);
                Log.Message(FieldV2C2TailScribe.Tag + "dprtf.darkpsychicrituals.sentinel: Comp_SmallPsychicRitualSpot active (ui=" + okUi + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "dprtf.darkpsychicrituals.sentinel init failed: " + e);
            }
        }

        private static bool PreGetObstructed(ThingComp __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            int ticksGame = Find.TickManager?.TicksGame ?? 0;
            int checkedT = getCheckedTick != null ? getCheckedTick(__instance) : 0;
            if (checkedT + 600 >= ticksGame)
            {
                __result = getObstructed != null && getObstructed(__instance);
                return false;
            }

            if (__instance.parent?.Map != null && callObstructedCellFound != null)
            {
                __result = callObstructedCellFound(__instance.parent.Position, __instance.parent.Map, out _);
                return false;
            }

            __result = getObstructed != null && getObstructed(__instance);
            return false;
        }

        private static void ExposeRitualSpot(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookBool(inst, getObstructed, setObstructed, "mp_c2t_dprtf_obstructed", false);
            FieldV2C2Scribe.LookInt(inst, getCheckedTick, setCheckedTick, "mp_c2t_dprtf_checkedTick", 0);
        }
    }

    // =========================================================================
    // 15. T-P0-18: lby.fishpond — JobDriver_FishAtPond closure ticksFishing
    // =========================================================================
    [MpCompatFor("lby.fishpond")]
    internal class FieldV2C2TailFishPond
    {
        private sealed class TicksBox
        {
            public bool HasValue;
            public int Value;
        }

        private static Type tClosure;
        private static Func<object, int> getTicksFishing;
        private static Action<object, int> setTicksFishing;
        private static Func<object, List<Toil>> getDriverToils;
        private static readonly ConditionalWeakTable<object, TicksBox> PendingTicks =
            new ConditionalWeakTable<object, TicksBox>();

        public FieldV2C2TailFishPond(ModContentPack mod)
        {
            try
            {
                var tDriver = AccessTools.TypeByName("LBY.JobDriver_FishAtPond");
                if (tDriver == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "lby.fishpond: JobDriver_FishAtPond not found");
                    return;
                }

                getDriverToils = FastField.MakeGetter<List<Toil>>(AccessTools.DeclaredField(typeof(JobDriver), "toils"));

                foreach (var nested in tDriver.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                {
                    var f = AccessTools.DeclaredField(nested, "ticksFishing");
                    if (f != null && f.FieldType == typeof(int))
                    {
                        tClosure = nested;
                        getTicksFishing = FastField.MakeGetter<int>(f);
                        setTicksFishing = FastField.MakeSetter<int>(f);
                        break;
                    }
                }

                if (tClosure == null || getTicksFishing == null || setTicksFishing == null || getDriverToils == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "lby.fishpond: ticksFishing closure field or JobDriver.toils not found");
                    return;
                }

                FieldV2C2Dispatcher.RegisterJobDriver(tDriver, ExposeFishAtPond);
                Log.Message(FieldV2C2TailScribe.Tag + "lby.fishpond: JobDriver_FishAtPond active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "lby.fishpond init failed: " + e);
            }
        }

        private static object FindClosureTarget(object driver)
        {
            var toils = getDriverToils?.Invoke(driver);
            if (toils == null) return null;
            for (int i = 0; i < toils.Count; i++)
            {
                var target = toils[i]?.tickAction?.Target;
                if (target != null && tClosure.IsInstanceOfType(target))
                    return target;
            }
            return null;
        }

        private static void ExposeFishAtPond(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null || tClosure == null) return;

            int ticks = 0;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var target = FindClosureTarget(inst);
                if (target != null)
                    ticks = getTicksFishing(target);
            }

            Scribe_Values.Look(ref ticks, "mp_c2t_lby_ticksFishing", 0);

            if (Scribe.mode == LoadSaveMode.LoadingVars && ticks > 0)
            {
                var box = PendingTicks.GetOrCreateValue(inst);
                box.HasValue = true;
                box.Value = ticks;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                // JobDriver.ExposeData() already called SetupToils() before this postfix ran
                if (PendingTicks.TryGetValue(inst, out var box) && box.HasValue)
                {
                    box.HasValue = false;
                    var target = FindClosureTarget(inst);
                    if (target != null)
                        setTicksFishing(target, box.Value);
                }
            }
        }
    }

    // =========================================================================
    // 16. T-P0-19: phonicmas.rimdark.mankindsfinest — HediffComp_Unyielding
    // =========================================================================
    [MpCompatFor("phonicmas.rimdark.mankindsfinest")]
    internal class FieldV2C2TailMankindsFinest
    {
        private static Func<object, int> getLastMovedTick;
        private static Action<object, int> setLastMovedTick;

        public FieldV2C2TailMankindsFinest(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Genes40k.HediffComp_Unyielding");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "phonicmas.rimdark.mankindsfinest: HediffComp_Unyielding not found");
                    return;
                }

                getLastMovedTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "lastMovedTick"));
                setLastMovedTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "lastMovedTick"));
                FieldV2C2Dispatcher.RegisterHediffComp(t, ExposeUnyielding);
                Log.Message(FieldV2C2TailScribe.Tag + "phonicmas.rimdark.mankindsfinest: HediffComp_Unyielding active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "phonicmas.rimdark.mankindsfinest init failed: " + e);
            }
        }

        private static void ExposeUnyielding(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getLastMovedTick, setLastMovedTick, "mp_c2t_mf40k_unyieldLastMoved", -99999);
        }
    }

    // =========================================================================
    // 17. T-P0-20: aelanna.eccentrictech.defensegrid — HediffComp_SeverityRealtime
    // =========================================================================
    [MpCompatFor("aelanna.eccentrictech.defensegrid")]
    internal class FieldV2C2TailEccentricDefenseGrid
    {
        private static Func<object, int> getTicksUntilNextUpdate;
        private static Action<object, int> setTicksUntilNextUpdate;

        public FieldV2C2TailEccentricDefenseGrid(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("EccentricProjectiles.HediffComp_SeverityRealtime");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "aelanna.eccentrictech.defensegrid: HediffComp_SeverityRealtime not found");
                    return;
                }

                getTicksUntilNextUpdate = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "ticksUntilNextUpdate"));
                setTicksUntilNextUpdate = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "ticksUntilNextUpdate"));
                FieldV2C2Dispatcher.RegisterHediffComp(t, ExposeSeverityRealtime, includeSubclasses: true);
                Log.Message(FieldV2C2TailScribe.Tag + "aelanna.eccentrictech.defensegrid: HediffComp_SeverityRealtime active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "aelanna.eccentrictech.defensegrid init failed: " + e);
            }
        }

        private static void ExposeSeverityRealtime(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTicksUntilNextUpdate, setTicksUntilNextUpdate, "mp_c2t_edg_sevNextUpdate", 0);
        }
    }

    // =========================================================================
    // 18. T-P0-21/22: haplo.miscellaneous.training — MartialArtsTarget & ShootingRange
    // =========================================================================
    [MpCompatFor("haplo.miscellaneous.training")]
    internal class FieldV2C2TailMiscTraining
    {
        // T-P0-21: JobDriver_MartialArtsTarget (+ _NonJoy)
        private static Func<object, int> getMaLastExp, getMaSearchCd;
        private static Action<object, int> setMaLastExp, setMaSearchCd;
        private static Func<object, bool> getMaNearbyFound;
        private static Action<object, bool> setMaNearbyFound;

        // T-P0-22: JobDriver_ShootingRange (+ _NonJoy)
        private static Func<object, int> getSrLastExp, getSrSearchCd;
        private static Action<object, int> setSrLastExp, setSrSearchCd;
        private static Func<object, bool> getSrNearbyFound;
        private static Action<object, bool> setSrNearbyFound;

        public FieldV2C2TailMiscTraining(ModContentPack mod)
        {
            try
            {
                int count = 0;

                var tMa = AccessTools.TypeByName("TrainingFacility.JobDriver_MartialArtsTarget");
                if (tMa != null)
                {
                    getMaLastExp = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMa, "lastExpTick"));
                    setMaLastExp = FastField.MakeSetter<int>(AccessTools.DeclaredField(tMa, "lastExpTick"));
                    getMaNearbyFound = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tMa, "nearbyPawnFound"));
                    setMaNearbyFound = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tMa, "nearbyPawnFound"));
                    getMaSearchCd = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMa, "nearbyPawnSearchCountdown"));
                    setMaSearchCd = FastField.MakeSetter<int>(AccessTools.DeclaredField(tMa, "nearbyPawnSearchCountdown"));
                    FieldV2C2Dispatcher.RegisterJobDriver(tMa, ExposeMartialArts, includeSubclasses: true);
                    count++;
                }

                var tSr = AccessTools.TypeByName("TrainingFacility.JobDriver_ShootingRange");
                if (tSr != null)
                {
                    getSrLastExp = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSr, "lastExpTick"));
                    setSrLastExp = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSr, "lastExpTick"));
                    getSrNearbyFound = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tSr, "nearbyPawnFound"));
                    setSrNearbyFound = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tSr, "nearbyPawnFound"));
                    getSrSearchCd = FastField.MakeGetter<int>(AccessTools.DeclaredField(tSr, "nearbyPawnSearchCountdown"));
                    setSrSearchCd = FastField.MakeSetter<int>(AccessTools.DeclaredField(tSr, "nearbyPawnSearchCountdown"));
                    FieldV2C2Dispatcher.RegisterJobDriver(tSr, ExposeShootingRange, includeSubclasses: true);
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "haplo.miscellaneous.training: active (" + count + "/2 targets + subclasses)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "haplo.miscellaneous.training init failed: " + e);
            }
        }

        private static void ExposeMartialArts(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getMaLastExp, setMaLastExp, "mp_c2t_tf_maLastExpTick", 0);
            FieldV2C2Scribe.LookBool(inst, getMaNearbyFound, setMaNearbyFound, "mp_c2t_tf_maNearbyFound", false);
            FieldV2C2Scribe.LookInt(inst, getMaSearchCd, setMaSearchCd, "mp_c2t_tf_maSearchCd", 0);
        }

        private static void ExposeShootingRange(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getSrLastExp, setSrLastExp, "mp_c2t_tf_srLastExpTick", 0);
            FieldV2C2Scribe.LookBool(inst, getSrNearbyFound, setSrNearbyFound, "mp_c2t_tf_srNearbyFound", false);
            FieldV2C2Scribe.LookInt(inst, getSrSearchCd, setSrSearchCd, "mp_c2t_tf_srSearchCd", 0);
        }
    }

    // =========================================================================
    // 19. T-P0-29: vanillaexpanded.vfesecurity — CompPointDefense
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vfesecurity")]
    internal class FieldV2C2TailVfeSecurity
    {
        private static Func<object, int> getTicksUntilNextShot;
        private static Action<object, int> setTicksUntilNextShot;

        public FieldV2C2TailVfeSecurity(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VFESecurity.CompPointDefense");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "vanillaexpanded.vfesecurity: CompPointDefense not found");
                    return;
                }

                getTicksUntilNextShot = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "ticksUntilNextShot"));
                setTicksUntilNextShot = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "ticksUntilNextShot"));
                FieldV2C2Dispatcher.RegisterThingComp(t, ExposePointDefense);
                Log.Message(FieldV2C2TailScribe.Tag + "vanillaexpanded.vfesecurity: CompPointDefense active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "vanillaexpanded.vfesecurity init failed: " + e);
            }
        }

        private static void ExposePointDefense(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTicksUntilNextShot, setTicksUntilNextShot, "mp_c2t_vfes_pdTicks", 0);
        }
    }

    // =========================================================================
    // 20. T-P0-35/36: oskarpotocki.vfe.empire — GameComponent_Empire & RandomDamage
    // =========================================================================
    [MpCompatFor("oskarpotocki.vfe.empire")]
    internal class FieldV2C2TailVfeEmpire
    {
        private static Func<object, int> getCheckTick;
        private static Action<object, int> setCheckTick;

        private static Func<object, int> getRandDmgTicks;
        private static Action<object, int> setRandDmgTicks;

        public FieldV2C2TailVfeEmpire(ModContentPack mod)
        {
            try
            {
                int count = 0;

                // T-P0-35: VFEEmpire.GameComponent_Empire
                var tGc = AccessTools.TypeByName("VFEEmpire.GameComponent_Empire");
                if (tGc != null)
                {
                    getCheckTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(tGc, "checkTick"));
                    setCheckTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(tGc, "checkTick"));
                    if (Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tGc, "ExposeData", Type.EmptyTypes),
                        typeof(FieldV2C2TailVfeEmpire),
                        postfix: nameof(PostEmpireGcExpose),
                        label: "WaveC2-Tail VFEEmpire GameComponent_Empire.ExposeData"))
                        count++;
                }

                // T-P0-36: VFEEmpire.HediffComp_RandomDamage
                var tRd = AccessTools.TypeByName("VFEEmpire.HediffComp_RandomDamage");
                if (tRd != null)
                {
                    getRandDmgTicks = FastField.MakeGetter<int>(AccessTools.DeclaredField(tRd, "ticks"));
                    setRandDmgTicks = FastField.MakeSetter<int>(AccessTools.DeclaredField(tRd, "ticks"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tRd, ExposeRandomDamage);
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "oskarpotocki.vfe.empire: active (" + count + "/2 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "oskarpotocki.vfe.empire init failed: " + e);
            }
        }

        private static void PostEmpireGcExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            FieldV2C2Scribe.LookInt(__instance, getCheckTick, setCheckTick, "mp_c2t_vfee_checkTick", 0);
        }

        private static void ExposeRandomDamage(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getRandDmgTicks, setRandDmgTicks, "mp_c2t_vfee_randDmgTicks", 0);
        }
    }

    // =========================================================================
    // 21. T-P0-38: syrchalis.processor.framework — CompProcessor
    // =========================================================================
    [MpCompatFor("syrchalis.processor.framework")]
    internal class FieldV2C2TailProcessorFramework
    {
        private static Type tProcessDef;
        private static FieldInfo fCachedTargetQualities;
        private static Func<object, bool> getEmptyNow;
        private static Action<object, bool> setEmptyNow;
        private static Func<object, IDictionary> getCachedTargetQualities;

        public FieldV2C2TailProcessorFramework(ModContentPack mod)
        {
            try
            {
                var tProc = AccessTools.TypeByName("ProcessorFramework.CompProcessor");
                tProcessDef = AccessTools.TypeByName("ProcessorFramework.ProcessDef");
                if (tProc == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "syrchalis.processor.framework: CompProcessor not found");
                    return;
                }

                getEmptyNow = FastField.MakeGetter<bool>(AccessTools.DeclaredField(tProc, "emptyNow"));
                setEmptyNow = FastField.MakeSetter<bool>(AccessTools.DeclaredField(tProc, "emptyNow"));
                fCachedTargetQualities = AccessTools.DeclaredField(tProc, "cachedTargetQualities");
                getCachedTargetQualities = FastField.MakeGetter<IDictionary>(fCachedTargetQualities);

                // CompProcessor.PostExposeData does NOT call base.PostExposeData(), so patch directly
                bool ok = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tProc, "PostExposeData", Type.EmptyTypes),
                    typeof(FieldV2C2TailProcessorFramework),
                    postfix: nameof(PostCompProcessorExpose),
                    label: "WaveC2-Tail ProcessorFramework CompProcessor.PostExposeData");

                Log.Message(FieldV2C2TailScribe.Tag + "syrchalis.processor.framework: CompProcessor active (ok=" + ok + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "syrchalis.processor.framework init failed: " + e);
            }
        }

        private static void PostCompProcessorExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;

            FieldV2C2Scribe.LookBool(__instance, getEmptyNow, setEmptyNow, "mp_c2t_pf_emptyNow", false);

            if (getCachedTargetQualities == null || tProcessDef == null) return;

            Dictionary<string, int> copy = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var live = getCachedTargetQualities(__instance);
                if (live != null && live.Count > 0)
                {
                    copy = new Dictionary<string, int>(live.Count);
                    foreach (DictionaryEntry entry in live)
                    {
                        if (entry.Key is Def def && !string.IsNullOrEmpty(def.defName) && entry.Value != null)
                            copy[def.defName] = Convert.ToInt32(entry.Value);
                    }
                }
            }

            Scribe_Collections.Look(ref copy, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2t_pf_targetQualities"), LookMode.Value, LookMode.Value);

            if (Scribe.mode == LoadSaveMode.LoadingVars && copy != null)
            {
                var live = getCachedTargetQualities(__instance);
                if (live == null && fCachedTargetQualities != null)
                {
                    var dictType = typeof(Dictionary<,>).MakeGenericType(tProcessDef, typeof(QualityCategory));
                    live = (IDictionary)Activator.CreateInstance(dictType);
                    fCachedTargetQualities.SetValue(__instance, live);
                }
                if (live != null)
                {
                    live.Clear();
                    foreach (var kvp in copy)
                    {
                        if (string.IsNullOrEmpty(kvp.Key)) continue;
                        var def = GenDefDatabase.GetDefSilentFail(tProcessDef, kvp.Key, false);
                        var qc = (QualityCategory)kvp.Value;
                        if (def != null && Enum.IsDefined(typeof(QualityCategory), qc))
                            live[def] = qc;
                    }
                }
            }
        }
    }

    // =========================================================================
    // 22. T-P0-40: vanillaexpanded.gravship — CompPointDefence
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship")]
    internal class FieldV2C2TailVanillaGravship
    {
        private static Func<object, int> getTicksUntilNextShot;
        private static Action<object, int> setTicksUntilNextShot;

        public FieldV2C2TailVanillaGravship(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VanillaGravshipExpanded.CompPointDefence");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "vanillaexpanded.gravship: CompPointDefence not found");
                    return;
                }

                getTicksUntilNextShot = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "ticksUntilNextShot"));
                setTicksUntilNextShot = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "ticksUntilNextShot"));
                FieldV2C2Dispatcher.RegisterThingComp(t, ExposePointDefence);
                Log.Message(FieldV2C2TailScribe.Tag + "vanillaexpanded.gravship: CompPointDefence active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "vanillaexpanded.gravship init failed: " + e);
            }
        }

        private static void ExposePointDefence(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTicksUntilNextShot, setTicksUntilNextShot, "mp_c2t_vge_gravPdTicks", 0);
        }
    }

    // =========================================================================
    // 23. T-P0-42: astryl.psycasts — HediffComp_AscensionFx saveable glowers + state
    // =========================================================================
    [MpCompatFor("astryl.psycasts")]
    internal class FieldV2C2TailPsycastSynergies
    {
        private static readonly string[] AscensionGlowDefNames =
        {
            "PS_AscensionGlow_Tranquil",
            "PS_AscensionGlow_Transcendence",
            "PS_AscensionGlow_Umbral",
            "PS_AscensionGlow_Empyrean",
            "PS_AscensionGlow_Pandemonium",
            "PS_AscensionGlow_Chronos",
            "PS_AscensionGlow_Consonance"
        };

        private static Func<object, Thing> getGlower;
        private static Action<object, Thing> setGlower;
        private static Func<object, IntVec3> getGlowCell;
        private static Action<object, IntVec3> setGlowCell;
        private static Func<object, int> getLastTick;
        private static Action<object, int> setLastTick;
        private static Func<object, bool> getAurasOff;
        private static Action<object, bool> setAurasOff;
        private static Func<object, int> getAurasCheckAt;
        private static Action<object, int> setAurasCheckAt;

        public FieldV2C2TailPsycastSynergies(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("PsycastSynergies.HediffComp_AscensionFx");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "astryl.psycasts: HediffComp_AscensionFx not found");
                    return;
                }

                getGlower = FastField.MakeGetter<Thing>(AccessTools.DeclaredField(t, "glower"));
                setGlower = FastField.MakeSetter<Thing>(AccessTools.DeclaredField(t, "glower"));
                getGlowCell = FastField.MakeGetter<IntVec3>(AccessTools.DeclaredField(t, "glowCell"));
                setGlowCell = FastField.MakeSetter<IntVec3>(AccessTools.DeclaredField(t, "glowCell"));
                getLastTick = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "lastTick"));
                setLastTick = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "lastTick"));
                getAurasOff = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "aurasOff"));
                setAurasOff = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "aurasOff"));
                getAurasCheckAt = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "aurasCheckAt"));
                setAurasCheckAt = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "aurasCheckAt"));

                // Council MPC-H2: only set PS_AscensionGlow_* ThingDefs saveable while in MP so SP saves
                // never write orphan glow things (whose HediffComp_AscensionFx reference is only scribed in MP).
                var mMapExpose = AccessTools.DeclaredMethod(typeof(Map), nameof(Map.ExposeData), Type.EmptyTypes);
                Track2SMF.Patch(mMapExpose, typeof(FieldV2C2TailPsycastSynergies),
                    prefix: nameof(PreMapExposeSetAscensionGlowSaveable),
                    prefixPriority: Priority.First,
                    label: "WaveC2-Tail PsycastSynergies Map.ExposeData MP-only saveable glowers");
                Track2SMF.RegisterReset(() => SetAscensionGlowSaveable(false));

                FieldV2C2Dispatcher.RegisterHediffComp(t, ExposeAscensionFx);
                Log.Message(FieldV2C2TailScribe.Tag + "astryl.psycasts: HediffComp_AscensionFx active (MP-only saveable glowers + full state scribe)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "astryl.psycasts init failed: " + e);
            }
        }

        private static bool lastGlowSaveableSynced;
        private static bool lastGlowSaveableValue;

        private static void PreMapExposeSetAscensionGlowSaveable()
        {
            SetAscensionGlowSaveable(MP.IsInMultiplayer);
        }

        private static void SetAscensionGlowSaveable(bool saveable)
        {
            if (lastGlowSaveableSynced && lastGlowSaveableValue == saveable)
                return;
            int updated = 0;
            for (int i = 0; i < AscensionGlowDefNames.Length; i++)
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(AscensionGlowDefNames[i]);
                if (def != null)
                {
                    def.isSaveable = saveable;
                    updated++;
                }
            }
            if (updated > 0)
            {
                lastGlowSaveableSynced = true;
                lastGlowSaveableValue = saveable;
            }
        }

        private static Thing GetSaveableGlower(object inst)
        {
            var g = getGlower?.Invoke(inst);
            if (Scribe.mode == LoadSaveMode.Saving && g != null && (!g.Spawned || g.Destroyed))
                return null;
            return g;
        }

        private static void ExposeAscensionFx(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            if (getGlower != null && setGlower != null)
                FieldV2C2TailScribe.LookReference(inst, GetSaveableGlower, setGlower, "mp_c2t_ps_glower");
            if (getGlowCell != null && setGlowCell != null)
                FieldV2C2Scribe.LookIntVec3(inst, getGlowCell, setGlowCell, "mp_c2t_ps_glowCell", IntVec3.Invalid);
            FieldV2C2Scribe.LookInt(inst, getLastTick, setLastTick, "mp_c2t_ps_lastTick", -1);
            FieldV2C2Scribe.LookBool(inst, getAurasOff, setAurasOff, "mp_c2t_ps_aurasOff", false);
            FieldV2C2Scribe.LookInt(inst, getAurasCheckAt, setAurasCheckAt, "mp_c2t_ps_aurasCheckAt", -1);
        }
    }

    // =========================================================================
    // 24. T-P0-46/47: xmb.ancientthreat.mo — CompMeleeSkip & HediffComp_ProximitySkip
    // =========================================================================
    [MpCompatFor("xmb.ancientthreat.mo")]
    internal class FieldV2C2TailAncientThreat
    {
        private static Func<object, int> getMeleeNextSkip;
        private static Action<object, int> setMeleeNextSkip;

        private static Func<object, int> getProxNextSkip;
        private static Action<object, int> setProxNextSkip;

        public FieldV2C2TailAncientThreat(ModContentPack mod)
        {
            try
            {
                int count = 0;

                var tMelee = AccessTools.TypeByName("AncientAmorphousThreat.CompMeleeSkip");
                if (tMelee != null)
                {
                    getMeleeNextSkip = FastField.MakeGetter<int>(AccessTools.DeclaredField(tMelee, "nextSkipTick"));
                    setMeleeNextSkip = FastField.MakeSetter<int>(AccessTools.DeclaredField(tMelee, "nextSkipTick"));
                    FieldV2C2Dispatcher.RegisterThingComp(tMelee, ExposeMeleeSkip);
                    count++;
                }

                var tProx = AccessTools.TypeByName("AncientAmorphousThreat.HediffComp_ProximitySkip");
                if (tProx != null)
                {
                    getProxNextSkip = FastField.MakeGetter<int>(AccessTools.DeclaredField(tProx, "nextSkipTick"));
                    setProxNextSkip = FastField.MakeSetter<int>(AccessTools.DeclaredField(tProx, "nextSkipTick"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tProx, ExposeProximitySkip);
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "xmb.ancientthreat.mo: active (" + count + "/2 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "xmb.ancientthreat.mo init failed: " + e);
            }
        }

        private static void ExposeMeleeSkip(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getMeleeNextSkip, setMeleeNextSkip, "mp_c2t_aat_meleeNextSkip", 0);
        }

        private static void ExposeProximitySkip(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getProxNextSkip, setProxNextSkip, "mp_c2t_aat_proxNextSkip", 0);
        }
    }

    // =========================================================================
    // 25. T-P0-23: sarg.alphaanimals — HediffComp_ExplodeOnDowned
    // =========================================================================
    [MpCompatFor("sarg.alphaanimals")]
    internal class FieldV2C2TailAlphaAnimals
    {
        private static Func<object, int> getCheckDownCounter;
        private static Action<object, int> setCheckDownCounter;

        public FieldV2C2TailAlphaAnimals(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("AlphaBehavioursAndEvents.HediffComp_ExplodeOnDowned");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "sarg.alphaanimals: HediffComp_ExplodeOnDowned not found");
                    return;
                }

                getCheckDownCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "checkDownCounter"));
                setCheckDownCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "checkDownCounter"));
                FieldV2C2Dispatcher.RegisterHediffComp(t, ExposeExplodeOnDowned);
                Log.Message(FieldV2C2TailScribe.Tag + "sarg.alphaanimals: HediffComp_ExplodeOnDowned active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "sarg.alphaanimals init failed: " + e);
            }
        }

        private static void ExposeExplodeOnDowned(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getCheckDownCounter, setCheckDownCounter, "mp_c2t_aa_explodeDownCounter", 0);
        }
    }

    // =========================================================================
    // 26. T-P0-26/27/28: sarg.alphabiomes — ThoughtIfFound, GasProducer, Gangrene
    // =========================================================================
    [MpCompatFor("sarg.alphabiomes")]
    internal class FieldV2C2TailAlphaBiomes
    {
        private static Func<object, int> getThoughtTickCounter;
        private static Action<object, int> setThoughtTickCounter;

        private static Func<object, int> getGasProgress;
        private static Action<object, int> setGasProgress;

        private static Func<object, int> getGangreneCounter;
        private static Action<object, int> setGangreneCounter;

        public FieldV2C2TailAlphaBiomes(ModContentPack mod)
        {
            try
            {
                int count = 0;

                var tThought = AccessTools.TypeByName("AlphaBiomes.CompCauseThoughtIfThoughtFound");
                if (tThought != null)
                {
                    getThoughtTickCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(tThought, "tickCounter"));
                    setThoughtTickCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(tThought, "tickCounter"));
                    FieldV2C2Dispatcher.RegisterThingComp(tThought, ExposeThoughtFound);
                    count++;
                }

                var tGas = AccessTools.TypeByName("AlphaBiomes.CompGasProducer");
                if (tGas != null)
                {
                    getGasProgress = FastField.MakeGetter<int>(AccessTools.DeclaredField(tGas, "gasProgress"));
                    setGasProgress = FastField.MakeSetter<int>(AccessTools.DeclaredField(tGas, "gasProgress"));
                    FieldV2C2Dispatcher.RegisterThingComp(tGas, ExposeGasProducer);
                    count++;
                }

                var tGangrene = AccessTools.TypeByName("AlphaBiomes.HediffComp_GangreneWounds");
                if (tGangrene != null)
                {
                    getGangreneCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(tGangrene, "checkDownCounter"));
                    setGangreneCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(tGangrene, "checkDownCounter"));
                    FieldV2C2Dispatcher.RegisterHediffComp(tGangrene, ExposeGangrene);
                    count++;
                }

                Log.Message(FieldV2C2TailScribe.Tag + "sarg.alphabiomes: active (" + count + "/3 targets)");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "sarg.alphabiomes init failed: " + e);
            }
        }

        private static void ExposeThoughtFound(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getThoughtTickCounter, setThoughtTickCounter, "mp_c2t_ab_thoughtTick", 0);
        }

        private static void ExposeGasProducer(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getGasProgress, setGasProgress, "mp_c2t_ab_gasProgress", 0);
        }

        private static void ExposeGangrene(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getGangreneCounter, setGangreneCounter, "mp_c2t_ab_gangreneCounter", 0);
        }
    }

    // =========================================================================
    // 27. T-P0-31: vanillaexpanded.ideo.dryads — HediffComp_PeriodicWounds
    // =========================================================================
    [MpCompatFor("vanillaexpanded.ideo.dryads")]
    internal class FieldV2C2TailVanillaDryads
    {
        private static Func<object, int> getCheckDownCounter;
        private static Action<object, int> setCheckDownCounter;

        public FieldV2C2TailVanillaDryads(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VanillaIdeologyExpanded_Dryads.HediffComp_PeriodicWounds");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "vanillaexpanded.ideo.dryads: HediffComp_PeriodicWounds not found");
                    return;
                }

                getCheckDownCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "checkDownCounter"));
                setCheckDownCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "checkDownCounter"));
                FieldV2C2Dispatcher.RegisterHediffComp(t, ExposePeriodicWounds);

                var mTick = AccessTools.DeclaredMethod(t, "CompPostTick", new[] { typeof(float).MakeByRefType() });
                bool ok = Track2SMF.Patch(
                    mTick,
                    typeof(FieldV2C2TailScribe),
                    transpiler: nameof(FieldV2C2TailScribe.TranspileSystemRandomNextDouble),
                    label: "WaveC2-Tail VEDryads HediffComp_PeriodicWounds.CompPostTick NextDouble");

                Log.Message(FieldV2C2TailScribe.Tag + "vanillaexpanded.ideo.dryads: HediffComp_PeriodicWounds active (transpiler=" + ok + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "vanillaexpanded.ideo.dryads init failed: " + e);
            }
        }

        private static void ExposePeriodicWounds(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getCheckDownCounter, setCheckDownCounter, "mp_c2t_vied_pwCheckDown", 0);
        }
    }

    // =========================================================================
    // 28. T-P0-34: sarg.alphagenes — HediffComp_CorpseDecayer
    // =========================================================================
    [MpCompatFor("sarg.alphagenes")]
    internal class FieldV2C2TailAlphaGenes
    {
        private static Func<object, int> getTickCounter;
        private static Action<object, int> setTickCounter;

        public FieldV2C2TailAlphaGenes(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("AlphaGenes.HediffComp_CorpseDecayer");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "sarg.alphagenes: HediffComp_CorpseDecayer not found");
                    return;
                }

                getTickCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                setTickCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                FieldV2C2Dispatcher.RegisterHediffComp(t, ExposeCorpseDecayer);
                Log.Message(FieldV2C2TailScribe.Tag + "sarg.alphagenes: HediffComp_CorpseDecayer active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "sarg.alphagenes init failed: " + e);
            }
        }

        private static void ExposeCorpseDecayer(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTickCounter, setTickCounter, "mp_c2t_ag_corpseDecayTick", 0);
        }
    }

    // =========================================================================
    // 29. T-P0-37: sarg.alphamechs — CompChangeDef
    // =========================================================================
    [MpCompatFor("sarg.alphamechs")]
    internal class FieldV2C2TailAlphaMechs
    {
        private static Func<object, int> getTickCounter;
        private static Action<object, int> setTickCounter;

        public FieldV2C2TailAlphaMechs(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("AlphaMechs.CompChangeDef");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "sarg.alphamechs: CompChangeDef not found");
                    return;
                }

                getTickCounter = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                setTickCounter = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "tickCounter"));
                FieldV2C2Dispatcher.RegisterThingComp(t, ExposeChangeDef);
                Log.Message(FieldV2C2TailScribe.Tag + "sarg.alphamechs: CompChangeDef active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "sarg.alphamechs init failed: " + e);
            }
        }

        private static void ExposeChangeDef(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;
            FieldV2C2Scribe.LookInt(inst, getTickCounter, setTickCounter, "mp_c2t_am_changeDefTick", 0);
        }
    }

    // =========================================================================
    // 30. T-P0-39: vpe.luminis.sentinel — HediffComp_WoundRegenerator
    // =========================================================================
    [MpCompatFor("vpe.luminis.sentinel")]
    internal class FieldV2C2TailVpeLuminis
    {
        private sealed class RecheckBox
        {
            public bool HasValue;
            public bool Value;
        }

        private static Func<object, float> getLightLevel;
        private static Action<object, float> setLightLevel;
        private static Func<object, bool> getRecheck;
        private static Action<object, bool> setRecheck;
        private static readonly ConditionalWeakTable<object, RecheckBox> LoadedRecheck =
            new ConditionalWeakTable<object, RecheckBox>();

        public FieldV2C2TailVpeLuminis(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VPE_Luminis.HediffComp_WoundRegenerator");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "vpe.luminis.sentinel: HediffComp_WoundRegenerator not found");
                    return;
                }

                getLightLevel = FastField.MakeGetter<float>(AccessTools.DeclaredField(t, "lightLevel"));
                setLightLevel = FastField.MakeSetter<float>(AccessTools.DeclaredField(t, "lightLevel"));
                getRecheck = FastField.MakeGetter<bool>(AccessTools.DeclaredField(t, "recheck"));
                setRecheck = FastField.MakeSetter<bool>(AccessTools.DeclaredField(t, "recheck"));

                // Patch CompExposeData directly so PostLoadInit runs AFTER the mod's forced `recheck = true`
                bool ok = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "CompExposeData", Type.EmptyTypes),
                    typeof(FieldV2C2TailVpeLuminis),
                    postfix: nameof(PostWoundRegenExpose),
                    label: "WaveC2-Tail VPE_Luminis HediffComp_WoundRegenerator.CompExposeData");

                Log.Message(FieldV2C2TailScribe.Tag + "vpe.luminis.sentinel: HediffComp_WoundRegenerator active (ok=" + ok + ")");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "vpe.luminis.sentinel init failed: " + e);
            }
        }

        private static void PostWoundRegenExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;

            FieldV2C2Scribe.LookFloat(__instance, getLightLevel, setLightLevel, "mp_c2t_lum_lightLevel", 0f);

            if (getRecheck == null || setRecheck == null) return;
            int recheckInt = getRecheck(__instance) ? 1 : 0;
            Scribe_Values.Look(ref recheckInt, FieldV2C2Scribe.ResolveTag(__instance, "mp_c2t_lum_recheck"), -1);
            if (Scribe.mode == LoadSaveMode.LoadingVars && recheckInt >= 0)
            {
                bool val = recheckInt != 0;
                setRecheck(__instance, val);
                var box = LoadedRecheck.GetOrCreateValue(__instance);
                box.HasValue = true;
                box.Value = val;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (LoadedRecheck.TryGetValue(__instance, out var box) && box.HasValue)
                {
                    box.HasValue = false;
                    setRecheck(__instance, box.Value);
                }
            }
        }
    }

    // =========================================================================
    // 31. T-P0-41: chezhou.creature.sandworm — SandWormPressureMapComponent
    // =========================================================================
    [MpCompatFor("chezhou.creature.sandworm")]
    internal class FieldV2C2TailSandWorm
    {
        private static Func<object, int> getSandSegmentCursor;
        private static Action<object, int> setSandSegmentCursor;
        private static Func<object, Dictionary<int, int>> getPawnLastPushTick;

        public FieldV2C2TailSandWorm(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("SandWormLib.SandWormPressureMapComponent");
                if (t == null)
                {
                    Log.Warning(FieldV2C2TailScribe.Tag + "chezhou.creature.sandworm: SandWormPressureMapComponent not found");
                    return;
                }

                getSandSegmentCursor = FastField.MakeGetter<int>(AccessTools.DeclaredField(t, "sandSegmentCursor"));
                setSandSegmentCursor = FastField.MakeSetter<int>(AccessTools.DeclaredField(t, "sandSegmentCursor"));
                getPawnLastPushTick = FastField.MakeGetter<Dictionary<int, int>>(AccessTools.DeclaredField(t, "pawnLastPushTick"));
                FieldV2C2Dispatcher.RegisterMapComponent(t, ExposeSandWormPressure);
                Log.Message(FieldV2C2TailScribe.Tag + "chezhou.creature.sandworm: SandWormPressureMapComponent active");
            }
            catch (Exception e)
            {
                Log.Error(FieldV2C2TailScribe.Tag + "chezhou.creature.sandworm init failed: " + e);
            }
        }

        private static void ExposeSandWormPressure(object inst)
        {
            if (!MP.IsInMultiplayer || inst == null) return;

            FieldV2C2Scribe.LookInt(inst, getSandSegmentCursor, setSandSegmentCursor, "mp_c2t_sw_sandCursor", 0);

            if (getPawnLastPushTick == null) return;
            Dictionary<int, int> copy = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var live = getPawnLastPushTick(inst);
                if (live != null && live.Count > 0)
                    copy = new Dictionary<int, int>(live);
            }
            Scribe_Collections.Look(ref copy, "mp_c2t_sw_pawnLastPush", LookMode.Value, LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars && copy != null)
            {
                var live = getPawnLastPushTick(inst);
                if (live != null)
                {
                    live.Clear();
                    foreach (var kvp in copy)
                        live[kvp.Key] = kvp.Value;
                }
            }
        }
    }
}
