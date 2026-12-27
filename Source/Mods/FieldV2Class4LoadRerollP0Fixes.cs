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
using Verse;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Field v2 Wave C4 — Class 4 LoadGame / Hospitality-Pattern Reroll P0 Fixes
    // Covers 21 verified non-engine, non-pure-settings Class 4 P0s:
    //   P0-1  dubwise.dubsbadhygiene (+ lite, farxmai2.dbh.expanded)
    //   P0-3  biomesteam.coreframework
    //   P0-4  ushanka.hackingexpansion
    //   P0-5  vanillaexpanded.vwenl
    //   P0-6  sarg.alphagenes + vanillaexpanded.vgeneticse
    //   P0-7  sarg.rimbees
    //   P0-8  zal.deathlessdaji
    //   P0-11 chezhou.chezhoulib.lib
    //   P0-12 aoba.framework
    //   P0-18 toxicbuckle565.imperialknightsoftherim
    //   P0-22 lee4733.tyranid
    //   P0-23 vanillaracesexpanded.phytokin
    //   P0-24 forti.rimtoll
    //   P0-26 emitbreaker.mim.wh40k.anomaly
    //   P0-27 asunib.dynamicspacefarerpolicy
    //   P0-31 falconne.bwm + matheus.mostskilledbill
    //   P0-32 sarg.alphamemes
    //   P0-33 vanillaexpanded.vanillasocialinteractionsexpanded
    //   P0-34 7f.alienworlds
    //   P0-35 vanillaracesexpanded.lycanthrope
    //   P0-36 redacted.segmentum.childrenoftheomnissiah
    // =========================================================================

    public static class FieldV2C4Util
    {
        internal const string Tag = "[MPCompat - FieldV2C4] ";

        internal static readonly MethodInfo MIsPlayerHomeGetter =
            AccessTools.PropertyGetter(typeof(Map), nameof(Map.IsPlayerHome));
        internal static readonly MethodInfo MOfPlayerGetter =
            AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        internal static readonly MethodInfo MOfPlayerSilentFailGetter =
            AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayerSilentFail));
        internal static readonly MethodInfo MPawnIsColonistGetter =
            AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsColonist));
        internal static readonly MethodInfo MPawnIsPrisonerOfColonyGetter =
            AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsPrisonerOfColony));

        internal static readonly MethodInfo MIsRealPlayerHome =
            AccessTools.Method(typeof(FieldV2C4Util), nameof(IsRealPlayerHome), new[] { typeof(Map) });
        internal static readonly MethodInfo MIsRealPlayerOrOfPlayer =
            AccessTools.Method(typeof(FieldV2C4Util), nameof(IsRealPlayerOrOfPlayer), new[] { typeof(Faction) });
        internal static readonly MethodInfo MIsRealPlayerOrOfPlayerSilentFail =
            AccessTools.Method(typeof(FieldV2C4Util), nameof(IsRealPlayerOrOfPlayerSilentFail), new[] { typeof(Faction) });
        internal static readonly MethodInfo MIsRealPlayerColonist =
            AccessTools.Method(typeof(FieldV2C4Util), nameof(IsRealPlayerColonist), new[] { typeof(Pawn) });
        internal static readonly MethodInfo MIsRealPlayerPrisonerOfColony =
            AccessTools.Method(typeof(FieldV2C4Util), nameof(IsRealPlayerPrisonerOfColony), new[] { typeof(Pawn) });

        public static bool IsRealPlayerHome(Map map)
        {
            if (map == null)
                return false;
            if (!MP.IsInMultiplayer)
                return map.IsPlayerHome;
            if (map.wasSpawnedViaGravShipLanding)
                return true;
            var parent = map.Parent;
            if (parent != null && FieldV2NewModsUtil.IsRealPlayer(parent.Faction)
                && parent.def != null && parent.def.canBePlayerHome)
                return true;
            return GravshipUtility.PlayerHasGravEngine(map);
        }

        public static bool IsRealPlayerOrOfPlayer(Faction f)
        {
            if (!MP.IsInMultiplayer)
                return f == Faction.OfPlayer;
            return FieldV2NewModsUtil.IsRealPlayer(f);
        }

        public static bool IsRealPlayerOrOfPlayerSilentFail(Faction f)
        {
            if (!MP.IsInMultiplayer)
                return f == Faction.OfPlayerSilentFail;
            return FieldV2NewModsUtil.IsRealPlayer(f);
        }

        public static bool IsRealPlayerColonist(Pawn p)
        {
            if (p == null)
                return false;
            if (!MP.IsInMultiplayer)
                return p.IsColonist;
            return FieldV2NewModsUtil.IsRealPlayer(p.Faction)
                && p.RaceProps != null && p.RaceProps.Humanlike
                && (!p.IsSlave || (p.guest != null && p.guest.SlaveIsSecure))
                && !p.IsSubhuman;
        }

        public static bool IsRealPlayerPrisonerOfColony(Pawn p)
        {
            if (p == null)
                return false;
            if (!MP.IsInMultiplayer)
                return p.IsPrisonerOfColony;
            return p.guest != null && p.guest.IsPrisoner
                && FieldV2NewModsUtil.IsRealPlayer(p.guest.HostFaction);
        }

        internal static IEnumerable<CodeInstruction> TranspileReplaceIsPlayerHome(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (MIsPlayerHomeGetter != null && list[i].Calls(MIsPlayerHomeGetter))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MIsRealPlayerHome;
                    replaced++;
                }
            }
            if (replaced == 0)
                Log.Warning(Tag + "TranspileReplaceIsPlayerHome matched 0 sites in " + (original != null ? original.FullDescription() : "unknown"));
            return list;
        }

        internal static int RewriteOfPlayerComparisons(
            List<CodeInstruction> list, MethodInfo targetGetter, MethodInfo replacementPredicate)
        {
            if (targetGetter == null || replacementPredicate == null)
                return 0;
            int replaced = 0;
            for (int i = 0; i < list.Count - 1; i++)
            {
                if (!list[i].Calls(targetGetter))
                    continue;
                var next = list[i + 1];
                if (next.opcode == OpCodes.Ceq)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = replacementPredicate;
                    next.opcode = OpCodes.Nop;
                    next.operand = null;
                    replaced++;
                }
                else if (next.opcode == OpCodes.Beq || next.opcode == OpCodes.Beq_S)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = replacementPredicate;
                    next.opcode = next.opcode == OpCodes.Beq ? OpCodes.Brtrue : OpCodes.Brtrue_S;
                    replaced++;
                }
                else if (next.opcode == OpCodes.Bne_Un || next.opcode == OpCodes.Bne_Un_S)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = replacementPredicate;
                    next.opcode = next.opcode == OpCodes.Bne_Un ? OpCodes.Brfalse : OpCodes.Brfalse_S;
                    replaced++;
                }
            }
            return replaced;
        }
    }

    // =========================================================================
    // 1. P0-1: dubwise.dubsbadhygiene (+ lite, farxmai2.dbh.expanded)
    //    NeedsUtil.ShouldHaveNeed multifaction Faction.OfPlayerSilentFail /
    //    IsColonist / IsPrisonerOfColony bug deletes other players' needs on load.
    // =========================================================================
    [MpCompatFor("dubwise.dubsbadhygiene")]
    [MpCompatFor("dubwise.dubsbadhygiene.lite")]
    [MpCompatFor("farxmai2.dbh.expanded")]
    public class FieldV2C4DubsBadHygiene
    {
        private static bool initialized;

        public FieldV2C4DubsBadHygiene(ModContentPack mod)
        {
            if (initialized)
                return;
            initialized = true;

            try
            {
                var tNeedsUtil = AccessTools.TypeByName("DubsBadHygiene.NeedsUtil");
                var mShouldHave = tNeedsUtil == null
                    ? null
                    : AccessTools.DeclaredMethod(tNeedsUtil, "ShouldHaveNeed", new[] { typeof(Pawn), typeof(NeedDef) });
                if (Track2SMF.Patch(mShouldHave, typeof(FieldV2C4DubsBadHygiene),
                    transpiler: nameof(TranspileShouldHaveNeed),
                    label: "C4 DBH NeedsUtil.ShouldHaveNeed"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-1 DBH/DBH-E: patched NeedsUtil.ShouldHaveNeed for multifaction MP.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-1 DBH init failed: " + ex);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileShouldHaveNeed(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;

            replaced += FieldV2C4Util.RewriteOfPlayerComparisons(
                list, FieldV2C4Util.MOfPlayerSilentFailGetter, FieldV2C4Util.MIsRealPlayerOrOfPlayerSilentFail);

            for (int i = 0; i < list.Count; i++)
            {
                if (FieldV2C4Util.MPawnIsColonistGetter != null && list[i].Calls(FieldV2C4Util.MPawnIsColonistGetter))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = FieldV2C4Util.MIsRealPlayerColonist;
                    replaced++;
                }
                else if (FieldV2C4Util.MPawnIsPrisonerOfColonyGetter != null && list[i].Calls(FieldV2C4Util.MPawnIsPrisonerOfColonyGetter))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = FieldV2C4Util.MIsRealPlayerPrisonerOfColony;
                    replaced++;
                }
            }

            if (replaced == 0)
                Log.Warning(FieldV2C4Util.Tag + "P0-1 DBH NeedsUtil.ShouldHaveNeed matched 0 multifaction sites in " + (original != null ? original.FullDescription() : "unknown"));
            return list;
        }
    }

    // =========================================================================
    // 2. P0-3: biomesteam.coreframework
    //    CompDynamicAnimalGraphic.PostSpawnSetup leaks Rand.PushState without PopState.
    // =========================================================================
    [MpCompatFor("biomesteam.coreframework")]
    public class FieldV2C4BiomesCore
    {
        private static FieldInfo fRandStateStack;

        public FieldV2C4BiomesCore(ModContentPack mod)
        {
            try
            {
                fRandStateStack = AccessTools.Field(typeof(Rand), "stateStack");
                var tComp = AccessTools.TypeByName("BiomesCore.ThingComponents.CompDynamicAnimalGraphic");
                var mPostSpawn = tComp == null
                    ? null
                    : AccessTools.DeclaredMethod(tComp, "PostSpawnSetup", new[] { typeof(bool) });
                if (fRandStateStack != null && Track2SMF.Patch(mPostSpawn, typeof(FieldV2C4BiomesCore),
                    prefix: nameof(PrePostSpawn),
                    finalizer: nameof(FinPostSpawn),
                    prefixPriority: Priority.First,
                    label: "C4 BiomesCore CompDynamicAnimalGraphic.PostSpawnSetup"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-3 BiomesCore: patched CompDynamicAnimalGraphic.PostSpawnSetup Rand leak.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-3 BiomesCore init failed: " + ex);
            }
        }

        private static void PrePostSpawn(out int __state)
        {
            var stack = fRandStateStack != null ? fRandStateStack.GetValue(null) as Stack<ulong> : null;
            __state = stack != null ? stack.Count : -1;
        }

        private static void FinPostSpawn(int __state)
        {
            if (__state < 0 || fRandStateStack == null)
                return;
            var stack = fRandStateStack.GetValue(null) as Stack<ulong>;
            if (stack == null)
                return;
            while (stack.Count > __state)
                Rand.PopState();
        }
    }

    // =========================================================================
    // 3. P0-4: ushanka.hackingexpansion
    //    CompBlackBox.PostSpawnSetup(respawningAfterLoad: true) overwrites saved _goodwillGain.
    // =========================================================================
    [MpCompatFor("ushanka.hackingexpansion")]
    public class FieldV2C4HackingExpansion
    {
        private static FieldInfo fGoodwillGain;

        public FieldV2C4HackingExpansion(ModContentPack mod)
        {
            try
            {
                var tComp = AccessTools.TypeByName("USH_HE.CompBlackBox");
                if (tComp == null)
                    return;
                fGoodwillGain = AccessTools.DeclaredField(tComp, "_goodwillGain");
                var mPostSpawn = AccessTools.DeclaredMethod(tComp, "PostSpawnSetup", new[] { typeof(bool) });
                if (fGoodwillGain != null && Track2SMF.Patch(mPostSpawn, typeof(FieldV2C4HackingExpansion),
                    prefix: nameof(PrePostSpawn),
                    finalizer: nameof(FinPostSpawn),
                    label: "C4 HackingExpansion CompBlackBox.PostSpawnSetup"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-4 HackingExpansion: patched CompBlackBox.PostSpawnSetup load preserve.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-4 HackingExpansion init failed: " + ex);
            }
        }

        private static void PrePostSpawn(object __instance, bool respawningAfterLoad, out (bool active, int savedGain) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null || fGoodwillGain == null)
                return;
            int saved = (int)fGoodwillGain.GetValue(__instance);
            if (saved == 0)
                return;
            Rand.PushState();
            __state = (true, saved);
        }

        private static void FinPostSpawn(object __instance, (bool active, int savedGain) __state)
        {
            if (!__state.active)
                return;
            try
            {
                if (__instance != null && fGoodwillGain != null)
                    fGoodwillGain.SetValue(__instance, __state.savedGain);
            }
            finally
            {
                Rand.PopState();
            }
        }
    }

    // =========================================================================
    // 4. P0-5: vanillaexpanded.vwenl
    //    Gas_TearGas.SpawnSetup overwrites saved destroyTick when respawningAfterLoad.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vwenl")]
    public class FieldV2C4VweNonLethal
    {
        public FieldV2C4VweNonLethal(ModContentPack mod)
        {
            try
            {
                var tGas = AccessTools.TypeByName("VanillaWeaponsExpandedNonLethal.Gas_TearGas");
                var mSpawn = tGas == null
                    ? null
                    : AccessTools.DeclaredMethod(tGas, "SpawnSetup", new[] { typeof(Map), typeof(bool) });
                if (Track2SMF.Patch(mSpawn, typeof(FieldV2C4VweNonLethal),
                    prefix: nameof(PreSpawnSetup),
                    finalizer: nameof(FinSpawnSetup),
                    label: "C4 VWENL Gas_TearGas.SpawnSetup"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-5 VWENL: patched Gas_TearGas.SpawnSetup load preserve.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-5 VWENL init failed: " + ex);
            }
        }

        private static void PreSpawnSetup(Gas __instance, bool respawningAfterLoad, out (bool active, int savedDestroyTick) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null || __instance.destroyTick <= 0)
                return;
            int saved = __instance.destroyTick;
            Rand.PushState();
            __state = (true, saved);
        }

        private static void FinSpawnSetup(Gas __instance, (bool active, int savedDestroyTick) __state)
        {
            if (!__state.active)
                return;
            try
            {
                if (__instance != null)
                    __instance.destroyTick = __state.savedDestroyTick;
            }
            finally
            {
                Rand.PopState();
            }
        }
    }

    // =========================================================================
    // 5. P0-6: sarg.alphagenes + vanillaexpanded.vgeneticse
    //    AlphaGenes.Persistant_Fuel & GeneticRim.Persistant_Fuel overwrite
    //    saved spawnTick / dissapearsIn on SpawnSetup(respawningAfterLoad: true).
    // =========================================================================
    internal static class FieldV2C4PersistantFuelHelper
    {
        private static readonly Dictionary<Type, (FieldInfo spawnTick, FieldInfo dissapearsIn)> FieldsByType =
            new Dictionary<Type, (FieldInfo, FieldInfo)>();

        internal static bool PatchType(string typeName, string modLabel)
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null)
                return false;
            var fSpawn = AccessTools.DeclaredField(type, "spawnTick");
            var fDis = AccessTools.DeclaredField(type, "dissapearsIn");
            var mSpawn = AccessTools.DeclaredMethod(type, "SpawnSetup", new[] { typeof(Map), typeof(bool) });
            if (fSpawn == null || fDis == null || mSpawn == null)
            {
                Log.Warning(FieldV2C4Util.Tag + modLabel + ": missing Persistant_Fuel fields or SpawnSetup.");
                return false;
            }
            FieldsByType[type] = (fSpawn, fDis);
            return Track2SMF.Patch(mSpawn, typeof(FieldV2C4PersistantFuelHelper),
                prefix: nameof(PreSpawnSetup),
                finalizer: nameof(FinSpawnSetup),
                label: "C4 " + modLabel + " Persistant_Fuel.SpawnSetup");
        }

        private static void PreSpawnSetup(
            object __instance,
            bool respawningAfterLoad,
            out (bool active, int spawnTick, int dissapearsIn, FieldInfo fSpawn, FieldInfo fDis) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null)
                return;
            if (!FieldsByType.TryGetValue(__instance.GetType(), out var fields))
                return;
            int st = (int)fields.spawnTick.GetValue(__instance);
            int di = (int)fields.dissapearsIn.GetValue(__instance);
            if (di <= 0 && st <= 0)
                return;
            Rand.PushState();
            __state = (true, st, di, fields.spawnTick, fields.dissapearsIn);
        }

        private static void FinSpawnSetup(
            object __instance,
            (bool active, int spawnTick, int dissapearsIn, FieldInfo fSpawn, FieldInfo fDis) __state)
        {
            if (!__state.active)
                return;
            try
            {
                if (__instance != null)
                {
                    __state.fSpawn.SetValue(__instance, __state.spawnTick);
                    __state.fDis.SetValue(__instance, __state.dissapearsIn);
                }
            }
            finally
            {
                Rand.PopState();
            }
        }
    }

    [MpCompatFor("sarg.alphagenes")]
    public class FieldV2C4AlphaGenesFuel
    {
        public FieldV2C4AlphaGenesFuel(ModContentPack mod)
        {
            try
            {
                if (FieldV2C4PersistantFuelHelper.PatchType("AlphaGenes.Persistant_Fuel", "AlphaGenes"))
                    Log.Message(FieldV2C4Util.Tag + "P0-6a AlphaGenes: patched Persistant_Fuel.SpawnSetup load preserve.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-6a AlphaGenes init failed: " + ex);
            }
        }
    }

    [MpCompatFor("vanillaexpanded.vgeneticse")]
    public class FieldV2C4GeneticsFuel
    {
        public FieldV2C4GeneticsFuel(ModContentPack mod)
        {
            try
            {
                if (FieldV2C4PersistantFuelHelper.PatchType("GeneticRim.Persistant_Fuel", "GeneticRim"))
                    Log.Message(FieldV2C4Util.Tag + "P0-6b VanillaGeneticsExpanded: patched Persistant_Fuel.SpawnSetup load preserve.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-6b VanillaGeneticsExpanded init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 6. P0-7: sarg.rimbees
    //    Building_HybridizationChamber never scribes daysTotal and rerolls it on load.
    // =========================================================================
    [MpCompatFor("sarg.rimbees")]
    public class FieldV2C4RimBees
    {
        private static FieldInfo fDaysTotal;
        private static readonly ConditionalWeakTable<object, StrongBox<float>> LoadedDaysTotal =
            new ConditionalWeakTable<object, StrongBox<float>>();

        public FieldV2C4RimBees(ModContentPack mod)
        {
            try
            {
                var tHybrid = AccessTools.TypeByName("RimBees.Building_HybridizationChamber");
                if (tHybrid == null)
                    return;
                fDaysTotal = AccessTools.DeclaredField(tHybrid, "daysTotal");
                var mExpose = AccessTools.DeclaredMethod(tHybrid, "ExposeData", Type.EmptyTypes);
                var mSpawn = AccessTools.DeclaredMethod(tHybrid, "SpawnSetup", new[] { typeof(Map), typeof(bool) });
                if (fDaysTotal != null)
                {
                    int ok = 0;
                    if (Track2SMF.Patch(mExpose, typeof(FieldV2C4RimBees),
                        postfix: nameof(PostExposeData),
                        label: "C4 RimBees Building_HybridizationChamber.ExposeData"))
                        ok++;
                    if (Track2SMF.Patch(mSpawn, typeof(FieldV2C4RimBees),
                        prefix: nameof(PreSpawnSetup),
                        finalizer: nameof(FinSpawnSetup),
                        label: "C4 RimBees Building_HybridizationChamber.SpawnSetup"))
                        ok++;
                    if (ok == 2)
                        Log.Message(FieldV2C4Util.Tag + "P0-7 RimBees: scribed & preserved Building_HybridizationChamber.daysTotal.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-7 RimBees init failed: " + ex);
            }
        }

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fDaysTotal == null)
                return;
            float d = Scribe.mode == LoadSaveMode.Saving ? (float)fDaysTotal.GetValue(__instance) : -1f;
            Scribe_Values.Look(ref d, "mp_c4_daysTotal", -1f);
            if (Scribe.mode == LoadSaveMode.LoadingVars && d > 0f)
            {
                fDaysTotal.SetValue(__instance, d);
                LoadedDaysTotal.Remove(__instance);
                LoadedDaysTotal.Add(__instance, new StrongBox<float>(d));
            }
        }

        private static void PreSpawnSetup(object __instance, bool respawningAfterLoad, out (bool active, float savedDays) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null || fDaysTotal == null)
                return;
            if (!LoadedDaysTotal.TryGetValue(__instance, out var box) || box == null || box.Value <= 0f)
                return;
            Rand.PushState();
            __state = (true, box.Value);
        }

        private static void FinSpawnSetup(object __instance, (bool active, float savedDays) __state)
        {
            if (!__state.active)
                return;
            try
            {
                if (__instance != null && fDaysTotal != null)
                {
                    fDaysTotal.SetValue(__instance, __state.savedDays);
                    LoadedDaysTotal.Remove(__instance);
                }
            }
            finally
            {
                Rand.PopState();
            }
        }
    }

    // =========================================================================
    // 7. P0-8: zal.deathlessdaji
    //    YaomaDajiGameComponent has no ExposeData and refills 5000-float
    //    severityCache from scratch on every FinalizeInit.
    // =========================================================================
    [MpCompatFor("zal.deathlessdaji")]
    public class FieldV2C4DeathlessDaji
    {
        private static Type tYaomaComp;
        private static FieldInfo fSeverityCache;

        public FieldV2C4DeathlessDaji(ModContentPack mod)
        {
            try
            {
                tYaomaComp = AccessTools.TypeByName("YaomaDaji.YaomaDajiGameComponent");
                if (tYaomaComp == null)
                    return;
                fSeverityCache = AccessTools.DeclaredField(tYaomaComp, "severityCache");
                var mBaseExpose = AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.ExposeData), Type.EmptyTypes);
                var mFinalize = AccessTools.DeclaredMethod(tYaomaComp, "FinalizeInit", Type.EmptyTypes);
                if (fSeverityCache != null)
                {
                    int ok = 0;
                    if (Track2SMF.Patch(mBaseExpose, typeof(FieldV2C4DeathlessDaji),
                        postfix: nameof(PostGameCompExposeData),
                        label: "C4 DeathlessDaji GameComponent.ExposeData"))
                        ok++;
                    if (Track2SMF.Patch(mFinalize, typeof(FieldV2C4DeathlessDaji),
                        prefix: nameof(PreFinalizeInit),
                        label: "C4 DeathlessDaji YaomaDajiGameComponent.FinalizeInit"))
                        ok++;
                    if (ok == 2)
                        Log.Message(FieldV2C4Util.Tag + "P0-8 DeathlessDaji: scribed & preserved YaomaDajiGameComponent.severityCache.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-8 DeathlessDaji init failed: " + ex);
            }
        }

        private static void PostGameCompExposeData(GameComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __instance.GetType() != tYaomaComp || fSeverityCache == null)
                return;
            var queue = fSeverityCache.GetValue(__instance) as Queue<float>;
            if (queue == null)
                return;
            List<float> list = null;
            if (Scribe.mode == LoadSaveMode.Saving)
                list = queue.Count > 0 ? new List<float>(queue) : null;
            Scribe_Collections.Look(ref list, "mp_c4_dajiSeverityCache", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars && list != null && list.Count > 0)
            {
                queue.Clear();
                for (int i = 0; i < list.Count; i++)
                    queue.Enqueue(list[i]);
            }
        }

        private static bool PreFinalizeInit(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fSeverityCache == null)
                return true;
            var queue = fSeverityCache.GetValue(__instance) as Queue<float>;
            return queue == null || queue.Count == 0;
        }
    }

    // =========================================================================
    // 8. P0-11: chezhou.chezhoulib.lib
    //    (a) ThingComp_DualWeapon.PostSpawnSetup allocates & destroys default
    //        weapons even when respawningAfterLoad == true.
    //    (b) Patch_PawnSpawnSetup_KindForceRelation & KindRelationEnforcer gate
    //        on map.IsPlayerHome instead of any real player home.
    // =========================================================================
    [MpCompatFor("chezhou.chezhoulib.lib")]
    public class FieldV2C4ChezhouLib
    {
        private static MethodInfo mEnsureContainer;
        private static MethodInfo mRepairRefs;

        public FieldV2C4ChezhouLib(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var me = typeof(FieldV2C4ChezhouLib);

                var tDual = AccessTools.TypeByName("ChezhouLib.ClThingComp.ThingComp_DualWeapon");
                if (tDual != null)
                {
                    mEnsureContainer = AccessTools.DeclaredMethod(tDual, "EnsureStoredWeaponsContainer", Type.EmptyTypes);
                    mRepairRefs = AccessTools.DeclaredMethod(tDual, "RepairStoredWeaponReferences", Type.EmptyTypes);
                    var mPostSpawn = AccessTools.DeclaredMethod(tDual, "PostSpawnSetup", new[] { typeof(bool) });
                    if (mEnsureContainer != null && mRepairRefs != null && Track2SMF.Patch(mPostSpawn, me,
                        prefix: nameof(PreDualWeaponPostSpawn),
                        label: "C4 ChezhouLib ThingComp_DualWeapon.PostSpawnSetup"))
                        patched++;
                }

                var tKindPatch = AccessTools.TypeByName("ChezhouLib.Patch.Patch_PawnSpawnSetup_KindForceRelation");
                var mKindPost = tKindPatch == null
                    ? null
                    : AccessTools.DeclaredMethod(tKindPatch, "Postfix", new[] { typeof(Pawn), typeof(Map), typeof(bool) });
                if (Track2SMF.Patch(mKindPost, me,
                    prefix: nameof(PreKindForceRelationPostfix),
                    transpiler: nameof(TranspileKindForceRelationPostfix),
                    prefixPriority: Priority.First,
                    label: "C4 ChezhouLib Patch_PawnSpawnSetup_KindForceRelation.Postfix"))
                    patched++;

                var tEnforcer = AccessTools.TypeByName("ChezhouLib.MapComp.KindRelationEnforcer");
                var mEnforce = tEnforcer == null
                    ? null
                    : AccessTools.DeclaredMethod(tEnforcer, "EnforceRuleForPawn");
                if (Track2SMF.Patch(mEnforce, typeof(FieldV2C4Util),
                    transpiler: nameof(FieldV2C4Util.TranspileReplaceIsPlayerHome),
                    label: "C4 ChezhouLib KindRelationEnforcer.EnforceRuleForPawn"))
                    patched++;

                Log.Message(FieldV2C4Util.Tag + "P0-11 ChezhouLib: patched " + patched + "/3 sites.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-11 ChezhouLib init failed: " + ex);
            }
        }

        private static bool PreDualWeaponPostSpawn(ThingComp __instance, bool respawningAfterLoad)
        {
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null)
                return true;
            mEnsureContainer.Invoke(__instance, null);
            mRepairRefs.Invoke(__instance, null);
            return false;
        }

        private static bool PreKindForceRelationPostfix(bool respawningAfterLoad)
        {
            return !(MP.IsInMultiplayer && respawningAfterLoad);
        }

        private static IEnumerable<CodeInstruction> TranspileKindForceRelationPostfix(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
            => FieldV2C4Util.TranspileReplaceIsPlayerHome(instructions, original);
    }

    // =========================================================================
    // 9. P0-12: aoba.framework
    //    Fortified.Patch_PawnColumnWorker_Energy.Prefix mutates sim needs
    //    (AddOrRemoveNeedsAsAppropriate) inside UI DoCell.
    // =========================================================================
    [MpCompatFor("aoba.framework")]
    public class FieldV2C4Fortified
    {
        public FieldV2C4Fortified(ModContentPack mod)
        {
            try
            {
                var tPatch = AccessTools.TypeByName("Fortified.Patch_PawnColumnWorker_Energy");
                var mPre = tPatch == null
                    ? null
                    : AccessTools.DeclaredMethod(tPatch, "Prefix", new[] { typeof(Pawn) });
                if (Track2SMF.Patch(mPre, typeof(FieldV2C4Fortified),
                    prefix: nameof(PreEnergyColumnPrefix),
                    prefixPriority: Priority.First,
                    label: "C4 Fortified Patch_PawnColumnWorker_Energy.Prefix"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-12 Fortified: guarded Patch_PawnColumnWorker_Energy UI needs mutation.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-12 Fortified init failed: " + ex);
            }
        }

        private static bool PreEnergyColumnPrefix(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            __result = pawn != null && pawn.needs != null && pawn.needs.energy != null;
            return false;
        }
    }

    // =========================================================================
    // 10. P0-18: toxicbuckle565.imperialknightsoftherim
    //     LIK.Building_LandingPad.PlaceCraft hardcodes thing.SetFaction(Faction.OfPlayer).
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    public class FieldV2C4ImperialKnights
    {
        private static readonly MethodInfo MResolvePadFaction =
            AccessTools.Method(typeof(FieldV2C4ImperialKnights), nameof(ResolvePadFaction), new[] { typeof(Building) });

        public FieldV2C4ImperialKnights(ModContentPack mod)
        {
            try
            {
                var tPad = AccessTools.TypeByName("LIK.Building_LandingPad");
                var mPlaceCraft = tPad == null ? null : AccessTools.DeclaredMethod(tPad, "PlaceCraft");
                if (Track2SMF.Patch(mPlaceCraft, typeof(FieldV2C4ImperialKnights),
                    transpiler: nameof(TranspilePlaceCraft),
                    label: "C4 ImperialKnights Building_LandingPad.PlaceCraft"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-18 ImperialKnights: patched Building_LandingPad.PlaceCraft owner faction.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-18 ImperialKnights init failed: " + ex);
            }
        }

        public static Faction ResolvePadFaction(Building pad)
        {
            if (!MP.IsInMultiplayer)
                return Faction.OfPlayer;
            if (pad != null && FieldV2NewModsUtil.IsRealPlayer(pad.Faction))
                return pad.Faction;
            if (pad != null && pad.Map != null && FieldV2NewModsUtil.IsRealPlayer(pad.Map.ParentFaction))
                return pad.Map.ParentFaction;
            return FieldV2MfUtil.ResolveMapOrVisitorPlayer(pad != null ? pad.Map : null) ?? Faction.OfPlayer;
        }

        private static IEnumerable<CodeInstruction> TranspilePlaceCraft(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var result = new List<CodeInstruction>();
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (FieldV2C4Util.MOfPlayerGetter != null && ci.Calls(FieldV2C4Util.MOfPlayerGetter))
                {
                    var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
                    loadThis.labels.AddRange(ci.labels);
                    loadThis.blocks.AddRange(ci.blocks);
                    result.Add(loadThis);
                    result.Add(new CodeInstruction(OpCodes.Call, MResolvePadFaction));
                    replaced++;
                }
                else
                {
                    result.Add(ci);
                }
            }
            if (replaced == 0)
                Log.Warning(FieldV2C4Util.Tag + "P0-18 ImperialKnights Building_LandingPad.PlaceCraft matched 0 Faction.OfPlayer calls in " + (original != null ? original.FullDescription() : "unknown"));
            return result;
        }
    }

    // =========================================================================
    // 11. P0-22: lee4733.tyranid
    //     (a) TyranidHighDifficultyWealthGate: reset static appliedHighProfile on
    //         load, fix map.IsPlayerHome in GameFinalizeInitPostfix & FindPlayerHomeMap.
    //     (b) TyranidChaosPatches.LoadPrefix/LoadPostfix: disable SavedGameLoaderNow-
    //         only external checkpoint store hook in MP.
    // =========================================================================
    [MpCompatFor("lee4733.tyranid")]
    public class FieldV2C4Tyranid
    {
        private static FieldInfo fAppliedHighProfile;

        public FieldV2C4Tyranid(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var me = typeof(FieldV2C4Tyranid);

                var tGate = AccessTools.TypeByName("TyranidBalanceProfiles.TyranidHighDifficultyWealthGate");
                if (tGate != null)
                {
                    fAppliedHighProfile = AccessTools.DeclaredField(tGate, "appliedHighProfile");
                    if (fAppliedHighProfile != null)
                    {
                        Track2SMF.RegisterReset(ResetAppliedHighProfile);
                        patched++;
                    }
                    var mFinalize = AccessTools.DeclaredMethod(tGate, "GameFinalizeInitPostfix", Type.EmptyTypes);
                    if (Track2SMF.Patch(mFinalize, typeof(FieldV2C4Util),
                        transpiler: nameof(FieldV2C4Util.TranspileReplaceIsPlayerHome),
                        label: "C4 Tyranid TyranidHighDifficultyWealthGate.GameFinalizeInitPostfix"))
                        patched++;
                    var mFindHome = AccessTools.DeclaredMethod(tGate, "FindPlayerHomeMap", new[] { typeof(WealthWatcher) });
                    if (Track2SMF.Patch(mFindHome, typeof(FieldV2C4Util),
                        transpiler: nameof(FieldV2C4Util.TranspileReplaceIsPlayerHome),
                        label: "C4 Tyranid TyranidHighDifficultyWealthGate.FindPlayerHomeMap"))
                        patched++;
                }

                var tChaosPatches = AccessTools.TypeByName("TyranidChaosBoss.TyranidChaosPatches");
                if (tChaosPatches != null)
                {
                    var mLoadPre = AccessTools.DeclaredMethod(tChaosPatches, "LoadPrefix", new[] { typeof(object[]) });
                    if (Track2SMF.Patch(mLoadPre, me,
                        prefix: nameof(PreSkipChaosLoadPrefix),
                        label: "C4 Tyranid TyranidChaosPatches.LoadPrefix"))
                        patched++;
                    var mLoadPost = AccessTools.DeclaredMethod(tChaosPatches, "LoadPostfix", new[] { typeof(object[]) });
                    if (Track2SMF.Patch(mLoadPost, me,
                        prefix: nameof(PreSkipChaosLoadPostfix),
                        label: "C4 Tyranid TyranidChaosPatches.LoadPostfix"))
                        patched++;
                }

                Log.Message(FieldV2C4Util.Tag + "P0-22 Tyranid: patched " + patched + "/5 sites.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-22 Tyranid init failed: " + ex);
            }
        }

        private static void ResetAppliedHighProfile()
        {
            if (fAppliedHighProfile != null)
                fAppliedHighProfile.SetValue(null, null);
        }

        private static bool PreSkipChaosLoadPrefix(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = true;
            return false;
        }

        private static bool PreSkipChaosLoadPostfix()
        {
            return !MP.IsInMultiplayer;
        }
    }

    // =========================================================================
    // 12. P0-23: vanillaracesexpanded.phytokin
    //     SaplingBirth_MapComponent & PoluxGeneColonists_MapComponent clobber
    //     global StaticCollectionsClass statics across maps & filter by Faction.OfPlayer.
    // =========================================================================
    [MpCompatFor("vanillaracesexpanded.phytokin")]
    public class FieldV2C4VrePhytokin
    {
        private static Type tPoluxMapComp;
        private static FieldInfo fStaticSaplingSet;
        private static FieldInfo fStaticPoluxCount;
        private static FieldInfo fSaplingBackup;
        private static FieldInfo fPoluxBackup;
        private static FieldInfo fPoluxTickCounter;
        private static FieldInfo fPoluxTickInterval;
        private static GeneDef poluxAffinityDef;

        private static readonly MethodInfo MGetPoluxCountForComp =
            AccessTools.Method(typeof(FieldV2C4VrePhytokin), nameof(GetPoluxCountForComp), new[] { typeof(ThingComp) });
        private static readonly MethodInfo MGetPoluxCountForCurrentMap =
            AccessTools.Method(typeof(FieldV2C4VrePhytokin), nameof(GetPoluxCountForCurrentMap), Type.EmptyTypes);

        public FieldV2C4VrePhytokin(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var me = typeof(FieldV2C4VrePhytokin);

                var tStatic = AccessTools.TypeByName("VanillaRacesExpandedPhytokin.StaticCollectionsClass");
                var tSapling = AccessTools.TypeByName("VanillaRacesExpandedPhytokin.SaplingBirth_MapComponent");
                tPoluxMapComp = AccessTools.TypeByName("VanillaRacesExpandedPhytokin.PoluxGeneColonists_MapComponent");
                var tPump = AccessTools.TypeByName("VanillaRacesExpandedPhytokin.CompVariablePollutionPump");
                var tPlaceWorker = AccessTools.TypeByName("VanillaRacesExpandedPhytokin.PlaceWorker_VariablePollutionPumpArtificialBuildings");

                if (tStatic != null)
                {
                    fStaticSaplingSet = AccessTools.DeclaredField(tStatic, "sapling_birth_needed");
                    fStaticPoluxCount = AccessTools.DeclaredField(tStatic, "polux_gene_colonists_inMap");
                    Track2SMF.RegisterReset(ResetStatics);
                    patched++;
                }

                if (tSapling != null)
                {
                    fSaplingBackup = AccessTools.DeclaredField(tSapling, "sapling_birth_needed_backup");
                    var mSapFin = AccessTools.DeclaredMethod(tSapling, "FinalizeInit", Type.EmptyTypes);
                    if (fSaplingBackup != null && fStaticSaplingSet != null && Track2SMF.Patch(mSapFin, me,
                        prefix: nameof(PreSaplingFinalizeInit),
                        label: "C4 VRE-Phytokin SaplingBirth_MapComponent.FinalizeInit"))
                        patched++;
                }

                if (tPoluxMapComp != null)
                {
                    fPoluxBackup = AccessTools.DeclaredField(tPoluxMapComp, "polux_gene_colonists_inMap_backup");
                    fPoluxTickCounter = AccessTools.DeclaredField(tPoluxMapComp, "tickCounter");
                    fPoluxTickInterval = AccessTools.DeclaredField(tPoluxMapComp, "tickInterval");
                    var mPolFin = AccessTools.DeclaredMethod(tPoluxMapComp, "FinalizeInit", Type.EmptyTypes);
                    var mPolTick = AccessTools.DeclaredMethod(tPoluxMapComp, "MapComponentTick", Type.EmptyTypes);
                    if (fPoluxBackup != null && Track2SMF.Patch(mPolFin, me,
                        prefix: nameof(PrePoluxFinalizeInit),
                        label: "C4 VRE-Phytokin PoluxGeneColonists_MapComponent.FinalizeInit"))
                        patched++;
                    if (fPoluxBackup != null && fPoluxTickCounter != null && fPoluxTickInterval != null && Track2SMF.Patch(mPolTick, me,
                        prefix: nameof(PrePoluxMapComponentTick),
                        label: "C4 VRE-Phytokin PoluxGeneColonists_MapComponent.MapComponentTick"))
                        patched++;
                }

                if (tPump != null && fStaticPoluxCount != null)
                {
                    var mGetCell = AccessTools.DeclaredMethod(tPump, "GetCellToUnpollute", Type.EmptyTypes);
                    var mCompTick = AccessTools.DeclaredMethod(tPump, "CompTick", Type.EmptyTypes);
                    if (Track2SMF.Patch(mGetCell, me, transpiler: nameof(TranspilePumpPoluxCount),
                        label: "C4 VRE-Phytokin CompVariablePollutionPump.GetCellToUnpollute"))
                        patched++;
                    if (Track2SMF.Patch(mCompTick, me, transpiler: nameof(TranspilePumpPoluxCount),
                        label: "C4 VRE-Phytokin CompVariablePollutionPump.CompTick"))
                        patched++;
                }

                if (tPlaceWorker != null && fStaticPoluxCount != null)
                {
                    var mDrawGhost = AccessTools.DeclaredMethod(tPlaceWorker, "DrawGhost");
                    if (Track2SMF.Patch(mDrawGhost, me, transpiler: nameof(TranspilePlaceWorkerPoluxCount),
                        label: "C4 VRE-Phytokin PlaceWorker_VariablePollutionPumpArtificialBuildings.DrawGhost"))
                        patched++;
                }

                Log.Message(FieldV2C4Util.Tag + "P0-23 VRE-Phytokin: patched " + patched + "/7 sites.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-23 VRE-Phytokin init failed: " + ex);
            }
        }

        private static void ResetStatics()
        {
            if (fStaticSaplingSet != null)
            {
                var set = fStaticSaplingSet.GetValue(null) as HashSet<Thing>;
                if (set != null)
                    set.Clear();
                else
                    fStaticSaplingSet.SetValue(null, new HashSet<Thing>());
            }
            if (fStaticPoluxCount != null)
                fStaticPoluxCount.SetValue(null, 0);
        }

        private static bool PreSaplingFinalizeInit(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fSaplingBackup == null || fStaticSaplingSet == null)
                return true;
            var globalSet = fStaticSaplingSet.GetValue(null) as HashSet<Thing>;
            if (globalSet == null)
            {
                globalSet = new HashSet<Thing>();
                fStaticSaplingSet.SetValue(null, globalSet);
            }
            var backup = fSaplingBackup.GetValue(__instance) as HashSet<Thing>;
            if (backup != null)
            {
                foreach (var t in backup)
                {
                    if (t != null)
                        globalSet.Add(t);
                }
            }
            return false;
        }

        private static bool PrePoluxFinalizeInit()
        {
            return !MP.IsInMultiplayer;
        }

        private static bool PrePoluxMapComponentTick(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fPoluxBackup == null || fPoluxTickCounter == null || fPoluxTickInterval == null)
                return true;
            int tc = (int)fPoluxTickCounter.GetValue(__instance) + 1;
            int ti = (int)fPoluxTickInterval.GetValue(__instance);
            if (tc <= ti)
            {
                fPoluxTickCounter.SetValue(__instance, tc);
                return false;
            }
            if (poluxAffinityDef == null)
                poluxAffinityDef = DefDatabase<GeneDef>.GetNamedSilentFail("VRE_PoluxAffinity");
            int count = 0;
            var map = __instance.map;
            if (map != null && map.mapPawns != null && poluxAffinityDef != null)
            {
                var spawned = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < spawned.Count; i++)
                {
                    var p = spawned[i];
                    if (p != null && FieldV2NewModsUtil.IsRealPlayer(p.Faction)
                        && p.genes != null && p.genes.HasActiveGene(poluxAffinityDef))
                        count++;
                }
            }
            fPoluxBackup.SetValue(__instance, count);
            fPoluxTickCounter.SetValue(__instance, 0);
            return false;
        }

        private static int GetPoluxCountForMap(Map map)
        {
            if (map != null && tPoluxMapComp != null && fPoluxBackup != null)
            {
                var comp = map.GetComponent(tPoluxMapComp);
                if (comp != null)
                    return (int)fPoluxBackup.GetValue(comp);
            }
            return 0;
        }

        public static int GetPoluxCountForComp(ThingComp comp)
        {
            if (!MP.IsInMultiplayer)
                return fStaticPoluxCount != null ? (int)fStaticPoluxCount.GetValue(null) : 0;
            return GetPoluxCountForMap(comp != null && comp.parent != null ? comp.parent.Map : null);
        }

        public static int GetPoluxCountForCurrentMap()
        {
            if (!MP.IsInMultiplayer)
                return fStaticPoluxCount != null ? (int)fStaticPoluxCount.GetValue(null) : 0;
            return GetPoluxCountForMap(Find.CurrentMap);
        }

        private static IEnumerable<CodeInstruction> TranspilePumpPoluxCount(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var result = new List<CodeInstruction>();
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (fStaticPoluxCount != null && ci.LoadsField(fStaticPoluxCount))
                {
                    var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
                    loadThis.labels.AddRange(ci.labels);
                    loadThis.blocks.AddRange(ci.blocks);
                    result.Add(loadThis);
                    result.Add(new CodeInstruction(OpCodes.Call, MGetPoluxCountForComp));
                    replaced++;
                }
                else
                {
                    result.Add(ci);
                }
            }
            if (replaced == 0)
                Log.Warning(FieldV2C4Util.Tag + "P0-23 VRE-Phytokin matched 0 polux_gene_colonists_inMap loads in " + (original != null ? original.FullDescription() : "unknown"));
            return result;
        }

        private static IEnumerable<CodeInstruction> TranspilePlaceWorkerPoluxCount(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (fStaticPoluxCount != null && list[i].LoadsField(fStaticPoluxCount))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MGetPoluxCountForCurrentMap;
                    replaced++;
                }
            }
            if (replaced == 0)
                Log.Warning(FieldV2C4Util.Tag + "P0-23 VRE-Phytokin PlaceWorker matched 0 polux_gene_colonists_inMap loads in " + (original != null ? original.FullDescription() : "unknown"));
            return list;
        }
    }

    // =========================================================================
    // 13. P0-24: forti.rimtoll
    //     GameComponent_TollState.LoadedGame uses map.IsPlayerHome and
    //     IsColonist(Pawn) checks p.Faction == Faction.OfPlayer.
    // =========================================================================
    [MpCompatFor("forti.rimtoll")]
    public class FieldV2C4RimToll
    {
        public FieldV2C4RimToll(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var tState = AccessTools.TypeByName("RimToll.GameComponent_TollState");
                if (tState != null)
                {
                    var mLoaded = AccessTools.DeclaredMethod(tState, "LoadedGame", Type.EmptyTypes);
                    if (Track2SMF.Patch(mLoaded, typeof(FieldV2C4Util),
                        transpiler: nameof(FieldV2C4Util.TranspileReplaceIsPlayerHome),
                        label: "C4 RimToll GameComponent_TollState.LoadedGame"))
                        patched++;

                    var mIsColonist = AccessTools.DeclaredMethod(tState, "IsColonist", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mIsColonist, typeof(FieldV2C4RimToll),
                        prefix: nameof(PreIsColonist),
                        label: "C4 RimToll GameComponent_TollState.IsColonist"))
                        patched++;
                }
                Log.Message(FieldV2C4Util.Tag + "P0-24 RimToll: patched " + patched + "/2 sites.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-24 RimToll init failed: " + ex);
            }
        }

        private static bool PreIsColonist(Pawn p, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = p != null && FieldV2NewModsUtil.IsRealPlayer(p.Faction);
            return false;
        }
    }

    // =========================================================================
    // 14. P0-26: emitbreaker.mim.wh40k.anomaly
    //     Utility_Necron.PlayerIsNecron checks local Faction.OfPlayerSilentFail;
    //     evaluate across Track2SMF.RealPlayerFactions() so all peers agree.
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.anomaly")]
    public class FieldV2C4MimWh40kAnomaly
    {
        public FieldV2C4MimWh40kAnomaly(ModContentPack mod)
        {
            try
            {
                var tUtil = AccessTools.TypeByName("MIM40kFactions.Anomaly.Utility_Necron");
                var mGetter = tUtil == null ? null : AccessTools.DeclaredPropertyGetter(tUtil, "PlayerIsNecron");
                if (Track2SMF.Patch(mGetter, typeof(FieldV2C4MimWh40kAnomaly),
                    prefix: nameof(PrePlayerIsNecron),
                    label: "C4 MIM40k.Anomaly Utility_Necron.get_PlayerIsNecron"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-26 MIM40k.Anomaly: patched Utility_Necron.PlayerIsNecron.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-26 MIM40k.Anomaly init failed: " + ex);
            }
        }

        private static bool PrePlayerIsNecron(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var factions = Track2SMF.RealPlayerFactions();
            for (int i = 0; i < factions.Count; i++)
            {
                string dn = factions[i] != null && factions[i].def != null ? factions[i].def.defName : null;
                if (dn == "EMNC_SA_PlayerColony" || dn == "EMNC_SZ_PlayerColony")
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }
    }

    // =========================================================================
    // 15. P0-27: asunib.dynamicspacefarerpolicy
    //     GameComponent_DynamicSpacefarerPolicy.FinalizeInit mutates only local
    //     Current.Game.outfitDatabase and matches locale-dependent .Translate().
    // =========================================================================
    [MpCompatFor("asunib.dynamicspacefarerpolicy")]
    public class FieldV2C4DynamicSpacefarerPolicy
    {
        private static FieldInfo fAdded;
        private static FieldInfo fDefs;

        private static bool mpReflLooked;
        private static MethodInfo mWorldCompGetter;
        private static FieldInfo fFactionData;
        private static FieldInfo fOutfitDb;

        private static readonly ConditionalWeakTable<object, HashSet<int>> AppliedFactionsByComp =
            new ConditionalWeakTable<object, HashSet<int>>();

        private struct FactionOutfitEntry
        {
            public int FactionId;
            public OutfitDatabase Db;
        }

        public FieldV2C4DynamicSpacefarerPolicy(ModContentPack mod)
        {
            try
            {
                var tComp = AccessTools.TypeByName("DynamicSpacefarerPolicy.GameComponent_DynamicSpacefarerPolicy");
                var tTags = AccessTools.TypeByName("DynamicSpacefarerPolicy.DynamicSpacefarerTags");
                if (tComp == null || tTags == null)
                    return;
                fAdded = AccessTools.DeclaredField(tComp, "added");
                fDefs = AccessTools.DeclaredField(tTags, "Defs");
                var mFinalize = AccessTools.DeclaredMethod(tComp, "FinalizeInit", Type.EmptyTypes);
                var mExpose = AccessTools.DeclaredMethod(tComp, "ExposeData", Type.EmptyTypes);
                int patched = 0;
                var me = typeof(FieldV2C4DynamicSpacefarerPolicy);
                if (fAdded != null && fDefs != null)
                {
                    if (Track2SMF.Patch(mFinalize, me,
                        prefix: nameof(PreFinalizeInit),
                        label: "C4 DynamicSpacefarerPolicy FinalizeInit"))
                        patched++;
                    if (Track2SMF.Patch(mExpose, me,
                        postfix: nameof(PostExposeData),
                        label: "C4 DynamicSpacefarerPolicy ExposeData"))
                        patched++;
                }
                if (patched > 0)
                    Log.Message(FieldV2C4Util.Tag + "P0-27 DynamicSpacefarerPolicy: patched " + patched + "/2 sites across real player factions.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-27 DynamicSpacefarerPolicy init failed: " + ex);
            }
        }

        private static HashSet<int> GetOrCreateAppliedFactions(object comp)
        {
            if (!AppliedFactionsByComp.TryGetValue(comp, out var set) || set == null)
            {
                set = new HashSet<int>();
                AppliedFactionsByComp.Remove(comp);
                AppliedFactionsByComp.Add(comp, set);
            }
            return set;
        }

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                List<int> list;
                if (AppliedFactionsByComp.TryGetValue(__instance, out var set) && set != null && set.Count > 0)
                {
                    list = new List<int>(set);
                    list.Sort();
                }
                else
                {
                    list = new List<int>();
                }
                Scribe_Collections.Look(ref list, "mp_c4_dsp_appliedFactions", LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                List<int> loaded = null;
                Scribe_Collections.Look(ref loaded, "mp_c4_dsp_appliedFactions", LookMode.Value);
                var set = loaded != null ? new HashSet<int>(loaded) : new HashSet<int>();
                AppliedFactionsByComp.Remove(__instance);
                AppliedFactionsByComp.Add(__instance, set);
            }
        }

        private static void EnsureMpRefl()
        {
            if (mpReflLooked)
                return;
            mpReflLooked = true;
            var tMp = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            var tWc = AccessTools.TypeByName("Multiplayer.Client.MultiplayerWorldComp");
            var tFwd = AccessTools.TypeByName("Multiplayer.Client.FactionWorldData");
            mWorldCompGetter = tMp == null ? null : AccessTools.DeclaredPropertyGetter(tMp, "WorldComp");
            fFactionData = tWc == null ? null : AccessTools.DeclaredField(tWc, "factionData");
            fOutfitDb = tFwd == null ? null : AccessTools.DeclaredField(tFwd, "outfitDatabase");
        }

        private static Faction FindFactionById(int fid)
        {
            var all = Find.FactionManager != null ? Find.FactionManager.AllFactionsListForReading : null;
            if (all == null)
                return null;
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f != null && f.loadID == fid)
                    return f;
            }
            return null;
        }

        private static List<FactionOutfitEntry> CollectRealPlayerOutfitDatabases()
        {
            var result = new List<FactionOutfitEntry>();
            EnsureMpRefl();
            if (mWorldCompGetter != null && fFactionData != null && fOutfitDb != null)
            {
                try
                {
                    var wc = mWorldCompGetter.Invoke(null, null);
                    var dict = wc != null ? fFactionData.GetValue(wc) as IDictionary : null;
                    if (dict != null && Find.FactionManager != null)
                    {
                        foreach (DictionaryEntry entry in dict)
                        {
                            if (!(entry.Key is int fid) || entry.Value == null)
                                continue;
                            var faction = FindFactionById(fid);
                            if (!FieldV2NewModsUtil.IsRealPlayer(faction))
                                continue;
                            var db = fOutfitDb.GetValue(entry.Value) as OutfitDatabase;
                            if (db == null)
                                continue;
                            bool dup = false;
                            for (int i = 0; i < result.Count; i++)
                            {
                                if (result[i].FactionId == fid || ReferenceEquals(result[i].Db, db))
                                {
                                    dup = true;
                                    break;
                                }
                            }
                            if (!dup)
                                result.Add(new FactionOutfitEntry { FactionId = fid, Db = db });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(FieldV2C4Util.Tag + "P0-27 factionData lookup failed: " + ex.Message);
                }
            }
            if (result.Count == 0 && Current.Game != null && Current.Game.outfitDatabase != null)
            {
                var lowest = FullCust3.LowestRealPlayer();
                result.Add(new FactionOutfitEntry
                {
                    FactionId = lowest != null ? lowest.loadID : -1,
                    Db = Current.Game.outfitDatabase
                });
            }
            if (result.Count > 1)
                result.Sort((a, b) => a.FactionId.CompareTo(b.FactionId));
            return result;
        }

        private static ApparelPolicy FindSpacefarerPolicyDeterministic(OutfitDatabase db)
        {
            if (db == null || db.AllOutfits == null)
                return null;
            var outfits = db.AllOutfits;

            // Pass 1: canonical English label (locale-independent literal).
            for (int i = 0; i < outfits.Count; i++)
            {
                var p = outfits[i];
                if (p != null && p.label == "Spacefarer")
                    return p;
            }

            // Pass 2: locale-independent filter signature for non-English saves
            // (allows Odyssey vacsuit/vacsuit helmet while disallowing general parka).
            ThingDef vacsuit = ThingDefOf.Apparel_Vacsuit;
            ThingDef vacHelmet = ThingDefOf.Apparel_VacsuitHelmet;
            ThingDef parka = ThingDefOf.Apparel_Parka;
            if (vacsuit != null || vacHelmet != null)
            {
                for (int i = 0; i < outfits.Count; i++)
                {
                    var p = outfits[i];
                    if (p == null || p.filter == null)
                        continue;
                    bool allowsVac = (vacsuit != null && p.filter.Allows(vacsuit))
                        || (vacHelmet != null && p.filter.Allows(vacHelmet));
                    if (allowsVac && (parka == null || !p.filter.Allows(parka)))
                        return p;
                }
            }

            return null;
        }

        private static bool PreFinalizeInit(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fAdded == null || fDefs == null)
                return true;
            var defs = fDefs.GetValue(null) as List<ThingDef>;
            if (defs == null || defs.Count == 0)
                return false;
            var added = fAdded.GetValue(__instance) as HashSet<ThingDef>;
            if (added == null)
            {
                added = new HashSet<ThingDef>();
                fAdded.SetValue(__instance, added);
            }

            var entries = CollectRealPlayerOutfitDatabases();
            if (entries.Count == 0)
                return false;

            var targetFactions = new List<int>(entries.Count);
            var targetPolicies = new List<ApparelPolicy>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var policy = FindSpacefarerPolicyDeterministic(entries[i].Db);
                if (policy != null && policy.filter != null)
                {
                    targetFactions.Add(entries[i].FactionId);
                    targetPolicies.Add(policy);
                }
            }
            if (targetPolicies.Count == 0)
                return false;

            var newDefs = new List<ThingDef>();
            for (int i = 0; i < defs.Count; i++)
            {
                var def = defs[i];
                if (def != null && added.Add(def))
                    newDefs.Add(def);
            }

            var appliedFactions = GetOrCreateAppliedFactions(__instance);
            for (int j = 0; j < targetPolicies.Count; j++)
            {
                int fid = targetFactions[j];
                var filter = targetPolicies[j].filter;
                if (appliedFactions.Add(fid))
                {
                    for (int i = 0; i < defs.Count; i++)
                    {
                        var def = defs[i];
                        if (def != null)
                            filter.SetAllow(def, allow: true);
                    }
                }
                else
                {
                    for (int i = 0; i < newDefs.Count; i++)
                        filter.SetAllow(newDefs[i], allow: true);
                }
            }
            return false;
        }
    }

    // =========================================================================
    // 16. P0-31: falconne.bwm + matheus.mostskilledbill
    //     Pawn_SpawnSetup_Detour & Patch_Pawn_SpawnSetup_OriginMap check map.IsPlayerHome.
    // =========================================================================
    [MpCompatFor("falconne.bwm")]
    public class FieldV2C4BetterWorkbenchManagement
    {
        public FieldV2C4BetterWorkbenchManagement(ModContentPack mod)
        {
            try
            {
                var tDetour = AccessTools.TypeByName("ImprovedWorkbenches.Detours.Pawn_SpawnSetup_Detour");
                var mPost = tDetour == null
                    ? null
                    : AccessTools.DeclaredMethod(tDetour, "Postfix", new[] { typeof(Pawn), typeof(Map), typeof(bool) });
                if (Track2SMF.Patch(mPost, typeof(FieldV2C4Util),
                    transpiler: nameof(FieldV2C4Util.TranspileReplaceIsPlayerHome),
                    label: "C4 BWM Pawn_SpawnSetup_Detour.Postfix"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-31a BWM: patched Pawn_SpawnSetup_Detour.Postfix.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-31a BWM init failed: " + ex);
            }
        }
    }

    [MpCompatFor("matheus.mostskilledbill")]
    public class FieldV2C4MostSkilledBill
    {
        public FieldV2C4MostSkilledBill(ModContentPack mod)
        {
            try
            {
                var tPatch = AccessTools.TypeByName("MostSkilledBill.Patch_Pawn_SpawnSetup_OriginMap");
                var mPost = tPatch == null
                    ? null
                    : AccessTools.DeclaredMethod(tPatch, "Postfix", new[] { typeof(Pawn), typeof(Map) });
                if (Track2SMF.Patch(mPost, typeof(FieldV2C4Util),
                    transpiler: nameof(FieldV2C4Util.TranspileReplaceIsPlayerHome),
                    label: "C4 MostSkilledBill Patch_Pawn_SpawnSetup_OriginMap.Postfix"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-31b MostSkilledBill: patched Patch_Pawn_SpawnSetup_OriginMap.Postfix.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-31b MostSkilledBill init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 17. P0-32: sarg.alphamemes
    //     CompGauranlenGraphicChanger & CompGauranlenGrassGraphicChanger read
    //     factionManager.OfPlayer.ideos.PrimaryIdeo (un-null-guarded + multifaction).
    // =========================================================================
    [MpCompatFor("sarg.alphamemes")]
    public class FieldV2C4AlphaMemes
    {
        private sealed class ChangerAccess
        {
            public FieldInfo ThingToGrab;
            public FieldInfo Reloading;
            public MethodInfo ChangeGraphic;
        }

        private static readonly Dictionary<Type, ChangerAccess> AccessByType =
            new Dictionary<Type, ChangerAccess>();
        private static MemeDef biologicalCorruptorsDef;

        public FieldV2C4AlphaMemes(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                if (PatchChanger("AlphaMemes.CompGauranlenGraphicChanger"))
                    patched++;
                if (PatchChanger("AlphaMemes.CompGauranlenGrassGraphicChanger"))
                    patched++;
                Log.Message(FieldV2C4Util.Tag + "P0-32 AlphaMemes: patched " + patched + "/2 Gauranlen graphic changers.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-32 AlphaMemes init failed: " + ex);
            }
        }

        private static bool PatchChanger(string typeName)
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null)
                return false;
            var acc = new ChangerAccess
            {
                ThingToGrab = AccessTools.DeclaredField(type, "thingToGrab"),
                Reloading = AccessTools.DeclaredField(type, "reloading"),
                ChangeGraphic = AccessTools.DeclaredMethod(type, "ChangeGraphic", Type.EmptyTypes)
            };
            var mPostSpawn = AccessTools.DeclaredMethod(type, "PostSpawnSetup", new[] { typeof(bool) });
            if (acc.ThingToGrab == null || acc.Reloading == null || acc.ChangeGraphic == null || mPostSpawn == null)
                return false;
            AccessByType[type] = acc;
            return Track2SMF.Patch(mPostSpawn, typeof(FieldV2C4AlphaMemes),
                prefix: nameof(PrePostSpawnSetup),
                label: "C4 AlphaMemes " + type.Name + ".PostSpawnSetup");
        }

        private static Faction ResolveGauranlenFaction(ThingWithComps parent)
        {
            if (parent != null && FieldV2NewModsUtil.IsRealPlayer(parent.Faction))
                return parent.Faction;
            if (parent != null && parent.Map != null && FieldV2NewModsUtil.IsRealPlayer(parent.Map.ParentFaction))
                return parent.Map.ParentFaction;
            return FullCust3.LowestRealPlayer();
        }

        private static bool PrePostSpawnSetup(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;
            if (!AccessByType.TryGetValue(__instance.GetType(), out var acc))
                return true;

            acc.ThingToGrab.SetValue(__instance, __instance.parent);
            acc.Reloading.SetValue(__instance, true);

            if (biologicalCorruptorsDef == null)
                biologicalCorruptorsDef = DefDatabase<MemeDef>.GetNamedSilentFail("AM_BiologicalCorruptors");
            if (biologicalCorruptorsDef != null)
            {
                var faction = ResolveGauranlenFaction(__instance.parent);
                var ideo = faction != null && faction.ideos != null ? faction.ideos.PrimaryIdeo : null;
                if (ideo != null && ideo.HasMeme(biologicalCorruptorsDef))
                {
                    var inst = __instance;
                    var changeM = acc.ChangeGraphic;
                    LongEventHandler.ExecuteWhenFinished(() =>
                    {
                        if (inst != null && inst.parent != null && !inst.parent.Destroyed)
                            changeM.Invoke(inst, null);
                    });
                }
            }
            return false;
        }
    }

    // =========================================================================
    // 18. P0-33: vanillaexpanded.vanillasocialinteractionsexpanded
    //     SpawnSetup_Patch outer ExecuteWhenFinished lambda gates on Faction.OfPlayer.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vanillasocialinteractionsexpanded")]
    public class FieldV2C4Vsie
    {
        public FieldV2C4Vsie(ModContentPack mod)
        {
            try
            {
                var tPatch = AccessTools.TypeByName("VanillaSocialInteractionsExpanded.SpawnSetup_Patch");
                if (tPatch == null)
                    return;
                MethodInfo lambda = null;
                try
                {
                    lambda = MpMethodUtil.GetLambda(
                        tPatch,
                        "Postfix",
                        parentArgs: new[] { typeof(Pawn), typeof(Map), typeof(bool) },
                        lambdaOrdinal: 0);
                }
                catch
                {
                    lambda = FindSpawnSetupLambdaFallback(tPatch);
                }

                if (Track2SMF.Patch(lambda, typeof(FieldV2C4Vsie),
                    transpiler: nameof(TranspileSpawnSetupLambda),
                    label: "C4 VSIE SpawnSetup_Patch.Postfix lambda"))
                {
                    Log.Message(FieldV2C4Util.Tag + "P0-33 VSIE: patched SpawnSetup_Patch lambda Faction.OfPlayer check.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-33 VSIE init failed: " + ex);
            }
        }

        private static MethodInfo FindSpawnSetupLambdaFallback(Type tPatch)
        {
            foreach (var nt in tPatch.GetNestedTypes(AccessTools.all))
            {
                foreach (var m in AccessTools.GetDeclaredMethods(nt))
                {
                    if (m.Name.Contains("Postfix") && FieldV2MfUtil.HasCallTo(m, FieldV2C4Util.MOfPlayerGetter))
                        return m;
                }
            }
            return null;
        }

        private static IEnumerable<CodeInstruction> TranspileSpawnSetupLambda(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = FieldV2C4Util.RewriteOfPlayerComparisons(
                list, FieldV2C4Util.MOfPlayerGetter, FieldV2C4Util.MIsRealPlayerOrOfPlayer);
            if (replaced == 0)
                Log.Warning(FieldV2C4Util.Tag + "P0-33 VSIE SpawnSetup_Patch lambda matched 0 Faction.OfPlayer comparisons in " + (original != null ? original.FullDescription() : "unknown"));
            return list;
        }
    }

    // =========================================================================
    // 19. P0-34: 7f.alienworlds
    //     PostSaveLoadHook only patches SavedGameLoaderNow.LoadGameFromSaveFileNow;
    //     deactivate cleanly on reset and trigger PlanetTypeManager.UpdateActive on
    //     Game.FinalizeInit in MP so Joiner & Host SaveAndReload stay identical.
    // =========================================================================
    [MpCompatFor("7f.alienworlds")]
    public class FieldV2C4AlienWorlds
    {
        private static FieldInfo fCurrentVersion;
        private static FieldInfo fPlanetTypeCurrent;
        private static MethodInfo mUpdateActiveZero;
        private static MethodInfo mUpdateActiveDef;
        private static bool activatedInMp;

        public FieldV2C4AlienWorlds(ModContentPack mod)
        {
            try
            {
                var tExtra = AccessTools.TypeByName("AlienWorlds.ExtraWorldData");
                var tMgr = AccessTools.TypeByName("AlienWorlds.PlanetTypeManager");
                var tPlanetDef = AccessTools.TypeByName("AlienWorlds.PlanetTypeDef");
                if (tExtra == null || tMgr == null)
                    return;

                fCurrentVersion = AccessTools.DeclaredField(tExtra, "currentVersion");
                fPlanetTypeCurrent = AccessTools.DeclaredField(tMgr, "current");
                mUpdateActiveZero = AccessTools.DeclaredMethod(tMgr, "UpdateActive", Type.EmptyTypes);
                mUpdateActiveDef = tPlanetDef == null ? null : AccessTools.DeclaredMethod(tMgr, "UpdateActive", new[] { tPlanetDef });

                if (mUpdateActiveZero != null)
                {
                    if (mUpdateActiveDef != null || fPlanetTypeCurrent != null || fCurrentVersion != null)
                        Track2SMF.RegisterReset(OnReset);
                    Track2SMF.RegisterFinalize(OnGameFinalizeInit);
                    Log.Message(FieldV2C4Util.Tag + "P0-34 AlienWorlds: registered PlanetTypeManager reset & Game.FinalizeInit activation.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-34 AlienWorlds init failed: " + ex);
            }
        }

        private static void OnReset()
        {
            if (!MP.IsInMultiplayer && !activatedInMp)
                return;
            activatedInMp = false;
            mUpdateActiveDef?.Invoke(null, new object[] { null });
            fPlanetTypeCurrent?.SetValue(null, null);
            fCurrentVersion?.SetValue(null, null);
        }

        private static void OnGameFinalizeInit()
        {
            if (!MP.IsInMultiplayer || mUpdateActiveZero == null)
                return;
            activatedInMp = true;
            if (fCurrentVersion != null && fCurrentVersion.GetValue(null) == null)
                fCurrentVersion.SetValue(null, "0.0.0");
            mUpdateActiveZero.Invoke(null, null);
        }
    }

    // =========================================================================
    // 20. P0-35: vanillaracesexpanded.lycanthrope
    //     MapComponent_PackMentalityTracker uses static map_PackMembers_backup,
    //     clears all maps on tick, and counts only FreeColonistsSpawned (OfPlayer).
    // =========================================================================
    [MpCompatFor("vanillaracesexpanded.lycanthrope")]
    public class FieldV2C4VreLycanthrope
    {
        private static Type tTracker;
        private static FieldInfo fStaticMapPack;
        private static FieldInfo fBackupMapPack;
        private static FieldInfo fTickCounter;
        private static FieldInfo fTickInterval;
        private static PawnRelationDef packMemberRelationDef;

        private static readonly ConditionalWeakTable<MapComponent, StrongBox<int>> PerMapPackCounts =
            new ConditionalWeakTable<MapComponent, StrongBox<int>>();

        public FieldV2C4VreLycanthrope(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var me = typeof(FieldV2C4VreLycanthrope);

                var tStatic = AccessTools.TypeByName("VanillaRacesExpandedLycanthrope.StaticCollectionsClass");
                tTracker = AccessTools.TypeByName("VanillaRacesExpandedLycanthrope.MapComponent_PackMentalityTracker");
                var tThought = AccessTools.TypeByName("VanillaRacesExpandedLycanthrope.ThoughtWorker_PackMembers");

                if (tStatic != null)
                    fStaticMapPack = AccessTools.DeclaredField(tStatic, "map_PackMembers");

                if (tTracker != null)
                {
                    fBackupMapPack = AccessTools.DeclaredField(tTracker, "map_PackMembers_backup");
                    fTickCounter = AccessTools.DeclaredField(tTracker, "tickCounter");
                    fTickInterval = AccessTools.DeclaredField(tTracker, "tickInterval");

                    Track2SMF.RegisterReset(ResetStatics);
                    patched++;

                    var mExpose = AccessTools.DeclaredMethod(tTracker, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mExpose, me, postfix: nameof(PostExposeData),
                        label: "C4 VRE-Lycanthrope MapComponent_PackMentalityTracker.ExposeData"))
                        patched++;

                    var mFin = AccessTools.DeclaredMethod(tTracker, "FinalizeInit", Type.EmptyTypes);
                    if (Track2SMF.Patch(mFin, me, prefix: nameof(PreFinalizeInit),
                        label: "C4 VRE-Lycanthrope MapComponent_PackMentalityTracker.FinalizeInit"))
                        patched++;

                    var mTick = AccessTools.DeclaredMethod(tTracker, "MapComponentTick", Type.EmptyTypes);
                    if (fTickCounter != null && fTickInterval != null && Track2SMF.Patch(mTick, me,
                        prefix: nameof(PreMapComponentTick),
                        label: "C4 VRE-Lycanthrope MapComponent_PackMentalityTracker.MapComponentTick"))
                        patched++;
                }

                if (tThought != null)
                {
                    var mMult = AccessTools.DeclaredMethod(tThought, "MoodMultiplier", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mMult, me, prefix: nameof(PreMoodMultiplier),
                        label: "C4 VRE-Lycanthrope ThoughtWorker_PackMembers.MoodMultiplier"))
                        patched++;
                }

                Log.Message(FieldV2C4Util.Tag + "P0-35 VRE-Lycanthrope: patched " + patched + "/5 sites.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-35 VRE-Lycanthrope init failed: " + ex);
            }
        }

        private static Dictionary<Map, int> EnsureGlobalDict()
        {
            if (fStaticMapPack == null)
                return null;
            var dict = fStaticMapPack.GetValue(null) as Dictionary<Map, int>;
            if (dict == null)
            {
                dict = new Dictionary<Map, int>();
                fStaticMapPack.SetValue(null, dict);
            }
            return dict;
        }

        private static void ResetStatics()
        {
            if (fStaticMapPack != null)
                fStaticMapPack.SetValue(null, new Dictionary<Map, int>());
            if (fBackupMapPack != null)
                fBackupMapPack.SetValue(null, new Dictionary<Map, int>());
        }

        private static void SetPerMapCount(MapComponent comp, int count)
        {
            PerMapPackCounts.Remove(comp);
            PerMapPackCounts.Add(comp, new StrongBox<int>(count));
        }

        private static void PostExposeData(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            int count = -1;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (PerMapPackCounts.TryGetValue(__instance, out var box) && box != null)
                {
                    count = box.Value;
                }
                else if (__instance.map != null && fStaticMapPack != null)
                {
                    var dict = fStaticMapPack.GetValue(null) as Dictionary<Map, int>;
                    if (dict != null && dict.TryGetValue(__instance.map, out var existing))
                        count = existing;
                    else
                        count = 0;
                }
            }
            Scribe_Values.Look(ref count, "mp_c4_lycanPackCount", -1);
            if (Scribe.mode == LoadSaveMode.LoadingVars && count >= 0)
                SetPerMapCount(__instance, count);
        }

        private static bool PreFinalizeInit(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;
            var dict = EnsureGlobalDict();
            int count = -1;
            if (PerMapPackCounts.TryGetValue(__instance, out var box) && box != null)
            {
                count = box.Value;
            }
            else if (__instance.map != null && fBackupMapPack != null)
            {
                var backup = fBackupMapPack.GetValue(null) as Dictionary<Map, int>;
                if (backup != null && backup.TryGetValue(__instance.map, out var legacy))
                {
                    count = legacy;
                    SetPerMapCount(__instance, count);
                }
            }

            if (dict != null && __instance.map != null)
            {
                if (count > 0)
                    dict[__instance.map] = count;
                else
                    dict.Remove(__instance.map);
            }
            return false;
        }

        private static bool PreMapComponentTick(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fTickCounter == null || fTickInterval == null)
                return true;
            int tc = (int)fTickCounter.GetValue(__instance) + 1;
            int ti = (int)fTickInterval.GetValue(__instance);
            if (tc <= ti)
            {
                fTickCounter.SetValue(__instance, tc);
                return false;
            }

            if (packMemberRelationDef == null)
                packMemberRelationDef = DefDatabase<PawnRelationDef>.GetNamedSilentFail("VRE_PackMember");

            int count = 0;
            var map = __instance.map;
            if (map != null && map.mapPawns != null && packMemberRelationDef != null)
            {
                var spawned = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < spawned.Count; i++)
                {
                    var p = spawned[i];
                    if (p == null || !FieldV2NewModsUtil.IsRealPlayer(p.Faction) || p.HostFaction != null
                        || p.RaceProps == null || !p.RaceProps.Humanlike)
                        continue;
                    var rels = p.relations != null ? p.relations.DirectRelations : null;
                    if (rels == null)
                        continue;
                    for (int r = 0; r < rels.Count; r++)
                    {
                        if (rels[r] != null && rels[r].def == packMemberRelationDef)
                        {
                            count++;
                            break;
                        }
                    }
                }
            }

            SetPerMapCount(__instance, count);
            var dict = EnsureGlobalDict();
            if (dict != null && map != null)
            {
                if (count > 0)
                    dict[map] = count;
                else
                    dict.Remove(map);
            }
            fTickCounter.SetValue(__instance, 0);
            return false;
        }

        private static bool PreMoodMultiplier(Pawn pawn, ref float __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var map = pawn != null ? pawn.Map : null;
            if (map != null)
            {
                if (tTracker != null)
                {
                    var comp = map.GetComponent(tTracker);
                    if (comp != null && PerMapPackCounts.TryGetValue(comp, out var box) && box != null)
                    {
                        __result = box.Value > 0 ? (float)box.Value : 1f;
                        return false;
                    }
                }
                if (fStaticMapPack != null)
                {
                    var dict = fStaticMapPack.GetValue(null) as Dictionary<Map, int>;
                    if (dict != null && dict.TryGetValue(map, out var c) && c > 0)
                    {
                        __result = c;
                        return false;
                    }
                }
            }
            __result = 1f;
            return false;
        }
    }

    // =========================================================================
    // 21. P0-36: redacted.segmentum.childrenoftheomnissiah
    //     MapComponent_MachineryTracker overwrites global StaticCollectionCached
    //     per map, checks OfPlayer.ideos / FreeColonistsSpawned, and
    //     ThoughtWorker_Precept_Machinery checks mapHeld.IsPlayerHome.
    // =========================================================================
    [MpCompatFor("redacted.segmentum.childrenoftheomnissiah")]
    public class FieldV2C4ChildrenOfTheOmnissiah
    {
        private static Type tComp;
        private static FieldInfo fStaticTracker;
        private static FieldInfo fBackupTracker;
        private static Type tExtMachinery;
        private static FieldInfo fExtCategories;
        private static FieldInfo fExtComps;
        private static PreceptDef machineryPreceptDef;

        public FieldV2C4ChildrenOfTheOmnissiah(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var me = typeof(FieldV2C4ChildrenOfTheOmnissiah);

                var tStatic = AccessTools.TypeByName("RimDarkRankPrecept.StaticCollectionCached");
                tComp = AccessTools.TypeByName("RimDarkRankPrecept.MapComponent_MachineryTracker");
                var tThought = AccessTools.TypeByName("RimDarkRankPrecept.ThoughtWorker_Precept_Machinery");
                tExtMachinery = AccessTools.TypeByName("RimDarkRankPrecept.DefModExtension_PreceptMachinery");

                if (tStatic != null)
                {
                    fStaticTracker = AccessTools.DeclaredField(tStatic, "ColonistMachineryTracker");
                    if (fStaticTracker != null)
                    {
                        Track2SMF.RegisterReset(ResetStatics);
                        patched++;
                    }
                }

                if (tExtMachinery != null)
                {
                    fExtCategories = AccessTools.DeclaredField(tExtMachinery, "categories");
                    fExtComps = AccessTools.DeclaredField(tExtMachinery, "comps");
                }

                if (tComp != null)
                {
                    fBackupTracker = AccessTools.DeclaredField(tComp, "ColonistMachineryTracker_Backup");
                    var mFin = AccessTools.DeclaredMethod(tComp, "FinalizeInit", Type.EmptyTypes);
                    var mDoCheck = AccessTools.DeclaredMethod(tComp, "DoCheck", Type.EmptyTypes);
                    if (fBackupTracker != null && fStaticTracker != null && Track2SMF.Patch(mFin, me,
                        prefix: nameof(PreFinalizeInit),
                        label: "C4 Omnissiah MapComponent_MachineryTracker.FinalizeInit"))
                        patched++;
                    if (fBackupTracker != null && fStaticTracker != null && tExtMachinery != null && Track2SMF.Patch(mDoCheck, me,
                        prefix: nameof(PreDoCheck),
                        label: "C4 Omnissiah MapComponent_MachineryTracker.DoCheck"))
                        patched++;
                }

                if (tThought != null)
                {
                    var mShould = AccessTools.DeclaredMethod(tThought, "ShouldHaveThought", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mShould, typeof(FieldV2C4Util),
                        transpiler: nameof(FieldV2C4Util.TranspileReplaceIsPlayerHome),
                        label: "C4 Omnissiah ThoughtWorker_Precept_Machinery.ShouldHaveThought"))
                        patched++;
                }

                Log.Message(FieldV2C4Util.Tag + "P0-36 ChildrenOfTheOmnissiah: patched " + patched + "/4 sites.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2C4Util.Tag + "P0-36 ChildrenOfTheOmnissiah init failed: " + ex);
            }
        }

        private static Dictionary<Pawn, int> EnsureGlobalDict()
        {
            if (fStaticTracker == null)
                return null;
            var dict = fStaticTracker.GetValue(null) as Dictionary<Pawn, int>;
            if (dict == null)
            {
                dict = new Dictionary<Pawn, int>();
                fStaticTracker.SetValue(null, dict);
            }
            return dict;
        }

        private static void ResetStatics()
        {
            if (fStaticTracker != null)
                fStaticTracker.SetValue(null, new Dictionary<Pawn, int>());
        }

        private static bool PreFinalizeInit(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fBackupTracker == null || fStaticTracker == null)
                return true;
            var globalDict = EnsureGlobalDict();
            var backup = fBackupTracker.GetValue(__instance) as Dictionary<Pawn, int>;
            if (backup != null && globalDict != null)
            {
                foreach (var kv in backup)
                {
                    if (kv.Key != null)
                        globalDict[kv.Key] = kv.Value;
                }
            }
            return false;
        }

        private static bool PreDoCheck(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fBackupTracker == null || fStaticTracker == null || tExtMachinery == null)
                return true;

            if (machineryPreceptDef == null)
                machineryPreceptDef = DefDatabase<PreceptDef>.GetNamedSilentFail("RD_Precept_MachineryPreferred");
            if (machineryPreceptDef == null || machineryPreceptDef.modExtensions == null)
                return false;

            DefModExtension ext = null;
            for (int i = 0; i < machineryPreceptDef.modExtensions.Count; i++)
            {
                var candidate = machineryPreceptDef.modExtensions[i];
                if (candidate != null && tExtMachinery.IsInstanceOfType(candidate))
                {
                    ext = candidate;
                    break;
                }
            }
            if (ext == null)
                return false;

            var categories = fExtCategories != null ? fExtCategories.GetValue(ext) as List<ThingCategoryDef> : null;
            var comps = fExtComps != null ? fExtComps.GetValue(ext) as List<Type> : null;
            var globalDict = EnsureGlobalDict();
            var backup = fBackupTracker.GetValue(__instance) as Dictionary<Pawn, int>;
            List<Pawn> prevKeys = null;
            if (backup == null || ReferenceEquals(backup, globalDict))
            {
                backup = new Dictionary<Pawn, int>();
                fBackupTracker.SetValue(__instance, backup);
            }
            else
            {
                if (backup.Count > 0)
                    prevKeys = new List<Pawn>(backup.Keys);
                backup.Clear();
            }

            var map = __instance.map;
            if (map == null || map.mapPawns == null)
            {
                PruneRemovedFromGlobal(__instance, prevKeys, backup, globalDict);
                return false;
            }

            var spawned = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < spawned.Count; i++)
            {
                var pawn = spawned[i];
                if (pawn == null || !FieldV2NewModsUtil.IsRealPlayer(pawn.Faction) || pawn.HostFaction != null
                    || pawn.RaceProps == null || !pawn.RaceProps.Humanlike)
                    continue;
                var ideo = pawn.ideo != null ? pawn.ideo.Ideo : null;
                if (ideo == null || !ideo.HasPrecept(machineryPreceptDef))
                    continue;

                int count = 0;
                try
                {
                    foreach (var thing in GenRadial.RadialDistinctThingsAround(pawn.Position, map, 20.9f, useCenter: true))
                    {
                        if (thing == null)
                            continue;
                        bool matched = false;
                        if (categories != null && categories.Count > 0)
                        {
                            for (int c = 0; c < categories.Count; c++)
                            {
                                if (categories[c] != null && thing.HasThingCategory(categories[c]))
                                {
                                    matched = true;
                                    break;
                                }
                            }
                        }
                        if (!matched && comps != null && comps.Count > 0 && thing.def != null)
                        {
                            for (int c = 0; c < comps.Count; c++)
                            {
                                if (comps[c] != null && thing.def.HasComp(comps[c]))
                                {
                                    matched = true;
                                    break;
                                }
                            }
                        }
                        if (matched)
                            count++;
                    }
                    backup[pawn] = count;
                    if (globalDict != null)
                        globalDict[pawn] = count;
                }
                catch (Exception ex)
                {
                    Log.Error("[RD_Precept_MachineryTracker] Pawn:" + pawn.LabelShort + ". Error: " + ex);
                }
            }

            PruneRemovedFromGlobal(__instance, prevKeys, backup, globalDict);
            return false;
        }

        private static void PruneRemovedFromGlobal(
            MapComponent currentComp,
            List<Pawn> prevKeys,
            Dictionary<Pawn, int> backup,
            Dictionary<Pawn, int> globalDict)
        {
            if (prevKeys == null || prevKeys.Count == 0 || globalDict == null)
                return;
            var maps = Find.Maps;
            for (int i = 0; i < prevKeys.Count; i++)
            {
                var oldPawn = prevKeys[i];
                if (oldPawn == null || backup.ContainsKey(oldPawn))
                    continue;
                bool inOtherMap = false;
                if (maps != null && tComp != null)
                {
                    for (int m = 0; m < maps.Count; m++)
                    {
                        var otherMap = maps[m];
                        if (otherMap == null)
                            continue;
                        var otherComp = otherMap.GetComponent(tComp);
                        if (otherComp == null || ReferenceEquals(otherComp, currentComp))
                            continue;
                        var otherBackup = fBackupTracker.GetValue(otherComp) as Dictionary<Pawn, int>;
                        if (otherBackup != null && !ReferenceEquals(otherBackup, globalDict) && otherBackup.ContainsKey(oldPawn))
                        {
                            inOtherMap = true;
                            break;
                        }
                    }
                }
                if (!inOtherMap)
                    globalDict.Remove(oldPawn);
            }
        }
    }
}
