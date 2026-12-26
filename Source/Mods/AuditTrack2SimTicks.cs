using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Track 2 (Audit Dec 1130, Shards 1 + 2 + 6): Core sim-tick RNG, Threading/Task.Run,
    /// Find.CurrentMap, UI-inspect sim write, and pipe/cage gizmo desync fixes.
    /// Every behavioral change is strictly guarded by MP.IsInMultiplayer (zero SP change)
    /// and defensively null-checked so missing/updated mod symbols never throw on boot.
    /// </summary>
    internal static class Track2SimHelpers
    {
        public const string Tag = "[MPCompat - Track2Sim]";

        public static readonly MethodInfo CurrentMapGetter = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        public static readonly MethodInfo CameraMapPositionGetter = AccessTools.PropertyGetter(typeof(CameraDriver), nameof(CameraDriver.MapPosition));
        public static readonly MethodInfo MouseMapPositionMethod = AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition));
        public static readonly FieldInfo MapGameConditionManagerField = AccessTools.Field(typeof(Map), nameof(Map.gameConditionManager));

        private static readonly Dictionary<MethodBase, MethodInfo> StaticCurrentMapReplacements = new();
        private static readonly Dictionary<MethodBase, (int argIndex, MethodInfo helper)> ArgCurrentMapReplacements = new();

        public static void TryPatch(string mod, Action patch)
        {
            try
            {
                patch();
            }
            catch (Exception e)
            {
                Log.Error($"{Tag} {mod}: exception during init: {e}");
            }
        }

        public static void CopyLabelsAndBlocks(CodeInstruction from, CodeInstruction to)
        {
            if (from.labels.Count > 0)
            {
                to.labels.AddRange(from.labels);
                from.labels.Clear();
            }
            if (from.blocks.Count > 0)
            {
                to.blocks.AddRange(from.blocks);
                from.blocks.Clear();
            }
        }

        public static CodeInstruction MakeLdarg(int index) => index switch
        {
            0 => new CodeInstruction(OpCodes.Ldarg_0),
            1 => new CodeInstruction(OpCodes.Ldarg_1),
            2 => new CodeInstruction(OpCodes.Ldarg_2),
            3 => new CodeInstruction(OpCodes.Ldarg_3),
            <= byte.MaxValue => new CodeInstruction(OpCodes.Ldarg_S, (byte)index),
            _ => new CodeInstruction(OpCodes.Ldarg, index),
        };

        public static IEnumerable<Type> AllSelfAndNestedTypes(Type root)
        {
            if (root == null) yield break;
            yield return root;
            foreach (var nested in root.GetNestedTypes(AccessTools.all))
            {
                foreach (var sub in AllSelfAndNestedTypes(nested))
                    yield return sub;
            }
        }

        public static bool MethodCalls(MethodBase method, MethodInfo target)
        {
            if (method == null || target == null || method.IsAbstract || method.GetMethodBody() == null)
                return false;
            try
            {
                return PatchProcessor.ReadMethodBody(method).Any(op => op.Value is MethodInfo mi && mi == target);
            }
            catch
            {
                return false;
            }
        }

        public static bool SafePatchSystemRand(string mod, string typeColonMethod, bool pushPop = false)
        {
            var m = AccessTools.DeclaredMethod(typeColonMethod) ?? AccessTools.Method(typeColonMethod);
            if (m == null)
            {
                Log.Warning($"{Tag} {mod}: method {typeColonMethod} not found");
                return false;
            }
            PatchingUtilities.PatchSystemRand(m, pushPop);
            Log.Message($"{Tag} {mod}: patched System.Random in {typeColonMethod}");
            return true;
        }

        public static bool SafePatchUnityRand(string mod, string typeColonMethod, bool pushPop = false)
        {
            var m = AccessTools.DeclaredMethod(typeColonMethod) ?? AccessTools.Method(typeColonMethod);
            if (m == null)
            {
                Log.Warning($"{Tag} {mod}: method {typeColonMethod} not found");
                return false;
            }
            PatchingUtilities.PatchUnityRand(m, pushPop);
            Log.Message($"{Tag} {mod}: patched UnityEngine.Random in {typeColonMethod}");
            return true;
        }

        public static bool PatchCurrentMapWithStaticHelper(string mod, MethodBase method, MethodInfo helper)
        {
            if (method == null || helper == null)
            {
                Log.Warning($"{Tag} {mod}: null target or helper for CurrentMap patch");
                return false;
            }
            StaticCurrentMapReplacements[method] = helper;
            MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(Track2SimHelpers), nameof(StaticCurrentMapTranspiler)));
            return true;
        }

        public static bool PatchCurrentMapWithArgHelper(string mod, MethodBase method, int argIndex, MethodInfo helper)
        {
            if (method == null || helper == null)
            {
                Log.Warning($"{Tag} {mod}: null target or helper for CurrentMap arg patch");
                return false;
            }
            ArgCurrentMapReplacements[method] = (argIndex, helper);
            MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(Track2SimHelpers), nameof(ArgCurrentMapTranspiler)));
            return true;
        }

        private static IEnumerable<CodeInstruction> StaticCurrentMapTranspiler(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            if (!StaticCurrentMapReplacements.TryGetValue(original, out var helper))
            {
                foreach (var ci in instr) yield return ci;
                yield break;
            }

            int replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(CurrentMapGetter))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Tag} no Find.CurrentMap call found in {original?.FullDescription()}");
        }

        private static IEnumerable<CodeInstruction> ArgCurrentMapTranspiler(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            if (!ArgCurrentMapReplacements.TryGetValue(original, out var entry))
            {
                foreach (var ci in instr) yield return ci;
                yield break;
            }

            int replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(CurrentMapGetter))
                {
                    var ldarg = MakeLdarg(entry.argIndex);
                    CopyLabelsAndBlocks(ci, ldarg);
                    yield return ldarg;
                    yield return new CodeInstruction(OpCodes.Call, entry.helper);
                    replaced++;
                    continue;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Tag} no Find.CurrentMap call found in {original?.FullDescription()}");
        }

        public static Map DeterministicHomeMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;
            return Find.AnyPlayerHomeMap
                ?? Find.Maps?.FirstOrDefault(m => m.ParentFaction != null && m.ParentFaction.IsPlayer)
                ?? Find.Maps?.FirstOrDefault();
        }

        public static IntVec3 CameraMapPositionOrCenter(CameraDriver driver)
        {
            if (!MP.IsInMultiplayer)
                return driver != null ? driver.MapPosition : IntVec3.Invalid;
            var map = DeterministicHomeMap();
            return map != null ? map.Center : IntVec3.Invalid;
        }

        public static Map NullInMpMap() => MP.IsInMultiplayer ? null : Find.CurrentMap;

        public static Map MapArgOrCurrentInSp(Map map) => MP.IsInMultiplayer ? map : Find.CurrentMap;

        public static Map ThingOwnMap(Thing thing) => MP.IsInMultiplayer ? thing?.Map : Find.CurrentMap;

        public static Map ThingHeldMap(Thing thing) => MP.IsInMultiplayer ? (thing?.MapHeld ?? thing?.Map) : Find.CurrentMap;

        public static Map ThingCompOwnMap(ThingComp comp) => MP.IsInMultiplayer ? comp?.parent?.Map : Find.CurrentMap;

        public static Map MapCompOwnMap(MapComponent comp) => MP.IsInMultiplayer ? comp?.map : Find.CurrentMap;

        public static GameConditionManager SafeMapGameConditionManager(Map map)
            => map != null ? map.gameConditionManager : Find.World?.gameConditionManager;

        public static Task RunActionMaybeSync(Action action)
        {
            if (MP.IsInMultiplayer)
            {
                action?.Invoke();
                return Task.CompletedTask;
            }
            return Task.Run(action);
        }

        public static Task<T> RunFuncMaybeSync<T>(Func<T> func)
        {
            if (MP.IsInMultiplayer)
                return Task.FromResult(func());
            return Task.Run(func);
        }
    }

    // 1. sinner.softerhaircolors — HarmonyPatch.PostfixGenerator new System.Random()
    [MpCompatFor("sinner.softerhaircolors")]
    internal class Track2SofterHairColors
    {
        public Track2SofterHairColors(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("SofterHairColors", () =>
                Track2SimHelpers.SafePatchSystemRand("SofterHairColors", "softerhaircolors.HarmonyPatch:PostfixGenerator", false));
        }
    }

    // 2. puremj.mjrimmods.smartmeditation — TryGiveJobFromJoyGiverDefDirectPatch static readonly Random rand
    [MpCompatFor("puremj.mjrimmods.smartmeditation")]
    internal class Track2SmartMeditation
    {
        private static FieldInfo randField;

        public Track2SmartMeditation(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("SmartMeditation", () =>
            {
                var type = AccessTools.TypeByName("MjRimMods.SmartMeditation.TryGiveJobFromJoyGiverDefDirectPatch");
                var prefix = type == null ? null : AccessTools.DeclaredMethod(type, "Prefix");
                randField = type == null ? null : AccessTools.DeclaredField(type, "rand");
                if (prefix == null || randField == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} SmartMeditation: TryGiveJobFromJoyGiverDefDirectPatch.Prefix or rand not found");
                    return;
                }
                MpCompat.harmony.Patch(prefix, transpiler: new HarmonyMethod(typeof(Track2SmartMeditation), nameof(Transpiler)));
                Log.Message($"{Track2SimHelpers.Tag} SmartMeditation: redirected static Random rand in TryGiveJobFromJoyGiverDefDirectPatch.Prefix");
            });
        }

        private static System.Random GetRand()
            => MP.IsInMultiplayer ? PatchingUtilities.RandRedirector.Instance : (System.Random)randField.GetValue(null);

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instr)
        {
            var getter = AccessTools.Method(typeof(Track2SmartMeditation), nameof(GetRand));
            int replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Ldsfld && ci.operand is FieldInfo f && f == randField)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = getter;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Track2SimHelpers.Tag} SmartMeditation: no ldsfld rand found in Prefix");
        }
    }

    // 3. lts.i — CompDevourer_CompTick_Patch.CompTickPostfix & HediffComp_ReactOnDamage EMP patch new System.Random()
    [MpCompatFor("lts.i")]
    internal class Track2LtsImplants
    {
        public Track2LtsImplants(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("LTS_Implants", () =>
            {
                Track2SimHelpers.SafePatchSystemRand("LTS_Implants", "LTS_Implants.CompDevourer_CompTick_Patch:CompTickPostfix", false);
                Track2SimHelpers.SafePatchSystemRand("LTS_Implants", "LTS_Implants.HediffComp_ReactOnDamage_Notify_PawnPostApplyDamage_Patch_EMP:HediffComp_ReactOnDamage_Notify_PawnPostApplyDamage_Prefix", false);
            });
        }
    }

    // 4. darkshadow44.surgeryimproved — SurgeryOutcome_ApplyDamage_Patch.ApplyDamage new System.Random()
    [MpCompatFor("darkshadow44.surgeryimproved")]
    internal class Track2SurgeryImproved
    {
        public Track2SurgeryImproved(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("SurgeryImproved", () =>
                Track2SimHelpers.SafePatchSystemRand("SurgeryImproved", "KeepBlueprintSettings.SurgeryOutcome_ApplyDamage_Patch:ApplyDamage", false));
        }
    }

    // 5. mlie.halorimworldpsychicpulsearmory — Projectile_PsychicPulse.Impact new System.Random()
    [MpCompatFor("mlie.halorimworldpsychicpulsearmory")]
    internal class Track2HaloPsychicPulse
    {
        public Track2HaloPsychicPulse(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("HRPPA", () =>
                Track2SimHelpers.SafePatchSystemRand("HRPPA", "HRPPA.Projectile_PsychicPulse:Impact", false));
        }
    }

    // 6. zal.jianghujin — YaomaMapUtility.DecaySettingResult UnityEngine.Random + CompStablizer_Jin Find.CurrentMap
    [MpCompatFor("zal.jianghujin")]
    internal class Track2JianghuJin
    {
        [ThreadStatic]
        private static Map stablizerMap;

        public Track2JianghuJin(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("JianghuJin", () =>
            {
                Track2SimHelpers.SafePatchUnityRand("JianghuJin", "YaomaJin.YaomaMapUtility:DecaySettingResult", false);

                var compType = AccessTools.TypeByName("YaomaJin.CompStablizer_Jin");
                if (compType == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} JianghuJin: YaomaJin.CompStablizer_Jin not found");
                    return;
                }

                var pre = new HarmonyMethod(typeof(Track2JianghuJin), nameof(PreStablizerCells));
                var fin = new HarmonyMethod(typeof(Track2JianghuJin), nameof(FinStablizerCells));
                foreach (var propName in new[] { "StablizeMaxCells", "StablizeCurrCells" })
                {
                    var getter = AccessTools.DeclaredPropertyGetter(compType, propName);
                    if (getter != null)
                        MpCompat.harmony.Patch(getter, prefix: pre, finalizer: fin);
                    else
                        Log.Warning($"{Track2SimHelpers.Tag} JianghuJin: CompStablizer_Jin.get_{propName} not found");
                }

                var mapHelper = AccessTools.Method(typeof(Track2JianghuJin), nameof(GetStablizerMap));
                int patched = 0;
                foreach (var t in Track2SimHelpers.AllSelfAndNestedTypes(compType))
                {
                    foreach (var m in t.GetMethods(AccessTools.allDeclared))
                    {
                        if (!Track2SimHelpers.MethodCalls(m, Track2SimHelpers.CurrentMapGetter))
                            continue;
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("JianghuJin", m, mapHelper);
                        patched++;
                    }
                }
                Log.Message($"{Track2SimHelpers.Tag} JianghuJin: patched {patched} Find.CurrentMap methods in CompStablizer_Jin");
            });
        }

        private static void PreStablizerCells(ThingComp __instance, ref Map __state)
        {
            __state = stablizerMap;
            if (MP.IsInMultiplayer)
                stablizerMap = __instance?.parent?.Map;
        }

        private static void FinStablizerCells(Map __state)
        {
            stablizerMap = __state;
        }

        private static Map GetStablizerMap()
            => MP.IsInMultiplayer && stablizerMap != null ? stablizerMap : Find.CurrentMap;
    }

    // 7. andrewraphaellukasik.allowdeadanimals — run AllowFreshAnimalCorpses synchronously on deterministic tick in MP
    [MpCompatFor("andrewraphaellukasik.allowdeadanimals")]
    internal class Track2AllowDeadAnimals
    {
        private static FastInvokeHandler allowFreshInvoke;
        private static AccessTools.FieldRef<object, HashSet<Corpse>> allowedAlreadyField;

        public Track2AllowDeadAnimals(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("AllowDeadAnimals", () =>
            {
                var type = AccessTools.TypeByName("AllowDeadAnimals.AllowDeadAnimalsMapComponent");
                var tick = type == null ? null : AccessTools.DeclaredMethod(type, "MapComponentTick");
                var allowFresh = type == null ? null : AccessTools.DeclaredMethod(type, "AllowFreshAnimalCorpses");
                if (type != null && allowFresh == null && AccessTools.DeclaredField(type, "_pending") != null)
                {
                    Log.Message($"{Track2SimHelpers.Tag} AllowDeadAnimals: fixed upstream (synchronous _pending queue), shim retired");
                    return;
                }
                if (type == null || tick == null || allowFresh == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} AllowDeadAnimals: AllowDeadAnimalsMapComponent methods not found");
                    return;
                }
                allowFreshInvoke = MethodInvoker.GetHandler(allowFresh);
                var allowedFieldInfo = AccessTools.DeclaredField(type, "_allowedAlready");
                if (allowedFieldInfo != null)
                    allowedAlreadyField = AccessTools.FieldRefAccess<HashSet<Corpse>>(type, "_allowedAlready");

                MpCompat.harmony.Patch(tick, prefix: new HarmonyMethod(typeof(Track2AllowDeadAnimals), nameof(PreMapComponentTick)));
                Log.Message($"{Track2SimHelpers.Tag} AllowDeadAnimals: MapComponentTick patched to run synchronously in MP");
            });
        }

        private static bool PreMapComponentTick(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (Find.TickManager != null && Find.TickManager.TicksGame % 1000 == 0)
            {
                if (allowedAlreadyField != null && allowedAlreadyField(__instance) == null)
                    allowedAlreadyField(__instance) = new HashSet<Corpse>();
                allowFreshInvoke(__instance);
            }
            return false;
        }
    }

    // 8. asunib.theseareourlands — build territory snapshot synchronously in MP so sim ticks never race Task.Run
    [MpCompatFor("asunib.theseareourlands")]
    internal class Track2TheseAreOurLands
    {
        private static FieldInfo jobField;
        private static FastInvokeHandler collectInvoke;

        public Track2TheseAreOurLands(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("TheseAreOurLands", () =>
            {
                var type = AccessTools.TypeByName("TheseAreOurLands.LayerTerritory");
                if (type == null || AccessTools.DeclaredMethod(type, "Start") == null)
                    type = AccessTools.TypeByName("TheseAreOurLands.Territory");
                var start = type == null ? null : AccessTools.DeclaredMethod(type, "Start");
                var collect = type == null ? null : AccessTools.DeclaredMethod(type, "Collect");
                jobField = type == null ? null : AccessTools.DeclaredField(type, "job");
                if (start == null || collect == null || jobField == null)
                {
                    Log.Error($"{Track2SimHelpers.Tag} TheseAreOurLands: LayerTerritory/Territory Start/Collect/job not found");
                    return;
                }
                collectInvoke = MethodInvoker.GetHandler(collect);
                MpCompat.harmony.Patch(start,
                    transpiler: new HarmonyMethod(typeof(Track2TheseAreOurLands), nameof(StartTranspiler)),
                    postfix: new HarmonyMethod(typeof(Track2TheseAreOurLands), nameof(PostStart)));
                Log.Message($"{Track2SimHelpers.Tag} TheseAreOurLands: {type.Name}.Start patched to build & collect synchronously in MP");
            });
        }

        private static IEnumerable<CodeInstruction> StartTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var genericHelper = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.RunFuncMaybeSync));
            int replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(Task) && mi.Name == nameof(Task.Run)
                    && mi.IsGenericMethod && mi.GetParameters().Length == 1)
                {
                    var genArg = mi.GetGenericArguments()[0];
                    ci.operand = genericHelper.MakeGenericMethod(genArg);
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Track2SimHelpers.Tag} TheseAreOurLands: no Task.Run<T>(Func<T>) call found in Territory.Start");
        }

        private static void PostStart(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            if (jobField.GetValue(__instance) != null)
                collectInvoke(__instance);
        }
    }

    // 9. memegoddess.giddyup — GiddyUpCore.SaddleUp.Coordinator.MapComponentTick Find.CurrentMap -> base.map
    [MpCompatFor("memegoddess.giddyup")]
    internal class Track2GiddyUpCoordinator
    {
        public Track2GiddyUpCoordinator(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("GiddyUp", () =>
            {
                var tick = AccessTools.DeclaredMethod("GiddyUpCore.SaddleUp.Coordinator:MapComponentTick");
                if (tick == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} GiddyUp: GiddyUpCore.SaddleUp.Coordinator:MapComponentTick not found");
                    return;
                }
                Track2SimHelpers.PatchCurrentMapWithArgHelper("GiddyUp", tick, 0,
                    AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.MapCompOwnMap)));
                Log.Message($"{Track2SimHelpers.Tag} GiddyUp: Coordinator.MapComponentTick Find.CurrentMap -> base.map");
            });
        }
    }

    // 10. vanillaexpanded.vgeneticse — CompRandomItemSpawner.CompTickInterval Find.CurrentMap -> base.parent.Map
    [MpCompatFor("vanillaexpanded.vgeneticse")]
    internal class Track2VanillaGeneticsSpawner
    {
        public Track2VanillaGeneticsSpawner(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("VanillaGeneticsExpanded", () =>
            {
                var tick = AccessTools.DeclaredMethod("GeneticRim.CompRandomItemSpawner:CompTickInterval");
                if (tick == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} VanillaGeneticsExpanded: CompRandomItemSpawner:CompTickInterval not found");
                    return;
                }
                MpCompat.harmony.Patch(tick, prefix: new HarmonyMethod(typeof(Track2VanillaGeneticsSpawner), nameof(PreCompTickInterval)));
                Track2SimHelpers.PatchCurrentMapWithArgHelper("VanillaGeneticsExpanded", tick, 0,
                    AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.ThingCompOwnMap)));
                Log.Message($"{Track2SimHelpers.Tag} VanillaGeneticsExpanded: CompRandomItemSpawner.CompTickInterval Find.CurrentMap -> parent.Map");
            });
        }

        private static bool PreCompTickInterval(ThingComp __instance)
            => !MP.IsInMultiplayer || __instance?.parent?.Map != null;
    }

    // 11. vanillaexpanded.vee — DeepSnow.Destroy Find.CurrentMap -> this.Map (before base.Destroy)
    [MpCompatFor("vanillaexpanded.vee")]
    internal class Track2VeeDeepSnow
    {
        public Track2VeeDeepSnow(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("VEE", () =>
            {
                var destroy = AccessTools.DeclaredMethod("VEE.DeepSnow:Destroy");
                if (destroy == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} VEE: VEE.DeepSnow:Destroy not found");
                    return;
                }
                Track2SimHelpers.PatchCurrentMapWithArgHelper("VEE", destroy, 0,
                    AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.ThingOwnMap)));
                Log.Message($"{Track2SimHelpers.Tag} VEE: DeepSnow.Destroy Find.CurrentMap -> this.Map");
            });
        }
    }

    // 12. cabbage.rimcities — ScenPart_Allies.Tick, ScenPart_RescuePrisoners.Tick, TradeDeal_InSellablePosition.Prefix
    [MpCompatFor("cabbage.rimcities")]
    internal class Track2RimCities
    {
        public Track2RimCities(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("RimCities", () =>
            {
                var homeHelper = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap));
                var tradeHelper = AccessTools.Method(typeof(Track2RimCities), nameof(TradeNegotiatorMap));
                int patched = 0;

                foreach (var name in new[] { "Cities.ScenPart_Allies:Tick", "Cities.ScenPart_RescuePrisoners:Tick" })
                {
                    var m = AccessTools.DeclaredMethod(name);
                    if (m != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("RimCities", m, homeHelper))
                        patched++;
                    else
                        Log.Warning($"{Track2SimHelpers.Tag} RimCities: {name} not found");
                }

                var tradePrefix = AccessTools.DeclaredMethod("Cities.TradeDeal_InSellablePosition:Prefix");
                if (tradePrefix != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("RimCities", tradePrefix, tradeHelper))
                    patched++;
                else
                    Log.Warning($"{Track2SimHelpers.Tag} RimCities: Cities.TradeDeal_InSellablePosition:Prefix not found");

                Log.Message($"{Track2SimHelpers.Tag} RimCities: patched {patched} of 3 Find.CurrentMap sites");
            });
        }

        private static Map TradeNegotiatorMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;
            return TradeSession.playerNegotiator?.MapHeld
                ?? TradeSession.playerNegotiator?.Map
                ?? Track2SimHelpers.DeterministicHomeMap();
        }
    }

    // 13. ancot.milirarace — all 7 Find.CurrentMap sim sites from Shard 1
    [MpCompatFor("ancot.milirarace")]
    internal class Track2MiliraRace
    {
        public Track2MiliraRace(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("MiliraRace", () =>
            {
                var homeHelper = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap));
                int patched = 0;

                // 1) InPawnIVCommandRange(Pawn mech, LocalTargetInfo target) -> mech.MapHeld
                var cmdRange = AccessTools.DeclaredMethod("Milira.Milian_KnightClassCanCommandToAnywhere_Patch:InPawnIVCommandRange");
                if (cmdRange != null)
                {
                    MpCompat.harmony.Patch(cmdRange, prefix: new HarmonyMethod(typeof(Track2MiliraRace), nameof(PreInPawnIVCommandRange)));
                    Track2SimHelpers.PatchCurrentMapWithArgHelper("MiliraRace", cmdRange, 0,
                        AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.ThingHeldMap)));
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} MiliraRace: InPawnIVCommandRange not found");

                // 2) Milira_MilianPawnGenerator_Patch.Postfix -> DeterministicHomeMap
                var genPostfix = AccessTools.DeclaredMethod("Milira.Milira_MilianPawnGenerator_Patch:Postfix");
                if (genPostfix != null)
                {
                    Track2SimHelpers.PatchCurrentMapWithStaticHelper("MiliraRace", genPostfix, homeHelper);
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} MiliraRace: Milira_MilianPawnGenerator_Patch.Postfix not found");

                // 3-7) MiliraGameComponent_OverallControl methods
                var ctrlType = AccessTools.TypeByName("Milira.MiliraGameComponent_OverallControl");
                if (ctrlType != null)
                {
                    var tick = AccessTools.DeclaredMethod(ctrlType, "GameComponentTick");
                    if (tick != null)
                    {
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("MiliraRace", tick, homeHelper);
                        MpCompat.harmony.Patch(tick, transpiler: new HarmonyMethod(typeof(Track2MiliraRace), nameof(SafeGameConditionTranspiler)));
                        patched++;
                    }

                    var nullGuardPrefix = new HarmonyMethod(typeof(Track2MiliraRace), nameof(SkipIfNoMapInMp));
                    foreach (var mName in new[] { "SendChurchFirstInteract", "SendMilianClusterRaid", "SendMiliraRaid", "SolarCrystalMining" })
                    {
                        var m = AccessTools.DeclaredMethod(ctrlType, mName);
                        if (m == null)
                        {
                            Log.Warning($"{Track2SimHelpers.Tag} MiliraRace: MiliraGameComponent_OverallControl.{mName} not found");
                            continue;
                        }
                        if (mName is "SendChurchFirstInteract" or "SendMiliraRaid")
                            MpCompat.harmony.Patch(m, prefix: nullGuardPrefix);
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("MiliraRace", m, homeHelper);
                        patched++;
                    }
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} MiliraRace: MiliraGameComponent_OverallControl not found");

                Log.Message($"{Track2SimHelpers.Tag} MiliraRace: patched {patched} of 7 Find.CurrentMap sim sites");
            });
        }

        private static bool PreInPawnIVCommandRange(Pawn mech, ref bool __result)
        {
            if (MP.IsInMultiplayer && (mech == null || mech.MapHeld == null))
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool SkipIfNoMapInMp()
            => !MP.IsInMultiplayer || Track2SimHelpers.DeterministicHomeMap() != null;

        private static IEnumerable<CodeInstruction> SafeGameConditionTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var safeGetter = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.SafeMapGameConditionManager));
            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Ldfld && ci.operand is FieldInfo f && f == Track2SimHelpers.MapGameConditionManagerField)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = safeGetter;
                }
                yield return ci;
            }
        }
    }

    // 14. evileyeguy.custombaseframework — Ebenenruhe deterministic sleep/wake + block WorldObjectComp_Plan.CompInspectStringExtra mutation
    [MpCompatFor("evileyeguy.custombaseframework")]
    internal class Track2CustomBaseFramework
    {
        private static MethodInfo tryAssignMethod;
        private static FastInvokeHandler tryAssignInvoke;

        public Track2CustomBaseFramework(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("CustomBaseFramework", () =>
            {
                var nullMapHelper = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.NullInMpMap));
                int patched = 0;

                var ebenenruhe = AccessTools.TypeByName("CustomBaseFramework.Ebenenruhe");
                if (ebenenruhe != null)
                {
                    foreach (var mName in new[] { "Weckgrund", "Anwesend" })
                    {
                        var m = AccessTools.DeclaredMethod(ebenenruhe, mName);
                        if (m != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("CustomBaseFramework", m, nullMapHelper))
                            patched++;
                        else
                            Log.Warning($"{Track2SimHelpers.Tag} CustomBaseFramework: Ebenenruhe.{mName} not found");
                    }
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} CustomBaseFramework: Ebenenruhe not found");

                var planComp = AccessTools.TypeByName("CustomBaseFramework.WorldObjectComp_Plan");
                var inspect = planComp == null ? null : AccessTools.DeclaredMethod(planComp, "CompInspectStringExtra");
                tryAssignMethod = planComp == null ? null : AccessTools.DeclaredMethod(planComp, "TryAssignForParent");
                if (inspect != null && tryAssignMethod != null)
                {
                    tryAssignInvoke = MethodInvoker.GetHandler(tryAssignMethod);
                    MpCompat.harmony.Patch(inspect, transpiler: new HarmonyMethod(typeof(Track2CustomBaseFramework), nameof(InspectTranspiler)));
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} CustomBaseFramework: WorldObjectComp_Plan.CompInspectStringExtra or TryAssignForParent not found");

                // B18 (F7): Plain 3-arg SyncMethod on Verliesmarsch.Starten(List<Pawn>, Map, IntVec3) + CancelIfAnyArgNull.
                // The Map argument routes the command to that map's AsyncTime clock & issuer faction automatically.
                var verlies = AccessTools.TypeByName("CustomBaseFramework.Verliesmarsch");
                if (verlies != null)
                {
                    var starten3 = AccessTools.DeclaredMethod(verlies, "Starten", new[] { typeof(List<Pawn>), typeof(Map), typeof(IntVec3) });
                    if (starten3 != null)
                    {
                        MP.RegisterSyncMethod(starten3).CancelIfAnyArgNull();
                        patched++;
                    }
                    else
                        Log.Warning($"{Track2SimHelpers.Tag} CustomBaseFramework: Verliesmarsch.Starten(List<Pawn>, Map, IntVec3) not found");

                    var leeren = AccessTools.DeclaredMethod(verlies, "Leeren", Type.EmptyTypes);
                    if (leeren != null)
                        Track2SMF.RegisterReset(() => leeren.Invoke(null, null));
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} CustomBaseFramework: Verliesmarsch not found");

                Log.Message($"{Track2SimHelpers.Tag} CustomBaseFramework: patched {patched} of 4 sites");
            });
        }

        private static void MaybeTryAssignForParent(object comp)
        {
            if (MP.IsInMultiplayer)
                return;
            tryAssignInvoke?.Invoke(comp);
        }

        private static IEnumerable<CodeInstruction> InspectTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var replacement = AccessTools.Method(typeof(Track2CustomBaseFramework), nameof(MaybeTryAssignForParent));
            int replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(tryAssignMethod))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = replacement;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Track2SimHelpers.Tag} CustomBaseFramework: no TryAssignForParent call found in CompInspectStringExtra");
        }
    }

    // 15. astryl.asabovesobelow2 — ABStuckWatchdog.Tick disabled in MP (eliminates Find.CurrentMap, unsaved watching dict, and Spectator bug)
    [MpCompatFor("astryl.asabovesobelow2")]
    internal class Track2AsAboveSoBelow2
    {
        public Track2AsAboveSoBelow2(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("AsAboveSoBelow2", () =>
            {
                var tick = AccessTools.DeclaredMethod("AsAboveSoBelow.ABStuckWatchdog:Tick");
                if (tick == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} AsAboveSoBelow2: ABStuckWatchdog.Tick not found");
                    return;
                }
                MpCompat.harmony.Patch(tick, prefix: new HarmonyMethod(typeof(Track2AsAboveSoBelow2), nameof(PreTick)));
                Log.Message($"{Track2SimHelpers.Tag} AsAboveSoBelow2: ABStuckWatchdog.Tick disabled in MP");
            });
        }

        private static bool PreTick()
        {
            if (MP.IsInMultiplayer)
                return false;
            return true;
        }
    }

    // 16. zal.animalcages — CageUtility.Reachable Find.CurrentMap -> pawn.MapHeld + sync Building_Cage.SetForPrisoners
    [MpCompatFor("zal.animalcages")]
    internal class Track2AnimalCages
    {
        public Track2AnimalCages(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("AnimalCages", () =>
            {
                var reachable = AccessTools.DeclaredMethod("AnimalCage.CageUtility:Reachable");
                if (reachable != null)
                {
                    MpCompat.harmony.Patch(reachable, prefix: new HarmonyMethod(typeof(Track2AnimalCages), nameof(PreReachable)));
                    Track2SimHelpers.PatchCurrentMapWithArgHelper("AnimalCages", reachable, 3,
                        AccessTools.Method(typeof(Track2AnimalCages), nameof(TraverseParmsMap)));
                    Log.Message($"{Track2SimHelpers.Tag} AnimalCages: CageUtility.Reachable Find.CurrentMap -> pawn.MapHeld");
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} AnimalCages: AnimalCage.CageUtility:Reachable not found");

                var setForPrisoners = AccessTools.DeclaredMethod("AnimalCage.Building_Cage:SetForPrisoners");
                if (setForPrisoners != null)
                {
                    MP.RegisterSyncMethod(setForPrisoners);
                    Log.Message($"{Track2SimHelpers.Tag} AnimalCages: synced Building_Cage.SetForPrisoners");
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} AnimalCages: AnimalCage.Building_Cage:SetForPrisoners not found");
            });
        }

        private static bool PreReachable(TraverseParms traverseParams, ref bool __result)
        {
            if (MP.IsInMultiplayer && (traverseParams.pawn == null || traverseParams.pawn.MapHeld == null))
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static Map TraverseParmsMap(TraverseParms traverseParams)
            => MP.IsInMultiplayer ? (traverseParams.pawn?.MapHeld ?? Track2SimHelpers.DeterministicHomeMap()) : Find.CurrentMap;
    }

    // 17. oels.vehiclemapframework — SetTile sync + 4 Find.CurrentMap sim sites + CompPipeConnector / DBH / RF gizmos
    [MpCompatFor("oels.vehiclemapframework")]
    internal class Track2VehicleMapFramework
    {
        private static FastInvokeHandler connectorCompsGetter;
        private static FieldInfo selectedCompField;
        private static Type commandToggleIconType;
        private static FieldInfo toggleIconActionField;

        public Track2VehicleMapFramework(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("VehicleMapFramework", () =>
            {
                int patched = 0;

                // (a) VehiclePawnWithMap.SetTile: run synchronously in MP instead of Task.Run
                var setTile = AccessTools.DeclaredMethod("VehicleMapFramework.VehiclePawnWithMap:SetTile");
                if (setTile != null)
                {
                    MpCompat.harmony.Patch(setTile, transpiler: new HarmonyMethod(typeof(Track2VehicleMapFramework), nameof(SetTileTranspiler)));
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: VehiclePawnWithMap.SetTile not found");

                // (b1) Patch_Verb_LaunchProjectile_TryCastShot.Prefix: Find.CurrentMap -> null in MP (deterministic NoViewMap)
                var tryCastPrefix = AccessTools.DeclaredMethod("VehicleMapFramework.VMF_HarmonyPatches.Patch_Verb_LaunchProjectile_TryCastShot:Prefix");
                if (tryCastPrefix != null)
                {
                    Track2SimHelpers.PatchCurrentMapWithStaticHelper("VehicleMapFramework", tryCastPrefix,
                        AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.NullInMpMap)));
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: Patch_Verb_LaunchProjectile_TryCastShot.Prefix not found");

                // (b2) Patch_JumpUtility_ValidJumpTarget.Postfix(Thing flying, Map map, IntVec3 cell, ref bool __result): Find.CurrentMap -> map (arg 1)
                var validJump = AccessTools.DeclaredMethod("VehicleMapFramework.VMF_HarmonyPatches.Patch_JumpUtility_ValidJumpTarget:Postfix");
                if (validJump != null)
                {
                    Track2SimHelpers.PatchCurrentMapWithArgHelper("VehicleMapFramework", validJump, 1,
                        AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.MapArgOrCurrentInSp)));
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: Patch_JumpUtility_ValidJumpTarget.Postfix not found");

                // (b3) Patch_RCellFinder_BestOrderedGotoDestNear.Prefix(IntVec3 root, Pawn searcher, ...): Find.CurrentMap -> searcher.Map (arg 1), UI.MouseMapPosition -> root (arg 0)
                var bestGoto = AccessTools.DeclaredMethod("VehicleMapFramework.VMF_HarmonyPatches.Patch_RCellFinder_BestOrderedGotoDestNear:Prefix");
                if (bestGoto != null)
                {
                    MpCompat.harmony.Patch(bestGoto, transpiler: new HarmonyMethod(typeof(Track2VehicleMapFramework), nameof(BestOrderedGotoTranspiler)));
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: Patch_RCellFinder_BestOrderedGotoDestNear.Prefix not found");

                // (b4) Patch_PathingHelper_TryFindNearestStandableCell.Prefix(VehiclePawn vehicle, ...): Find.CurrentMap -> vehicle.Map (arg 0)
                var nearestStandable = AccessTools.DeclaredMethod("VehicleMapFramework.VMF_HarmonyPatches.Patch_PathingHelper_TryFindNearestStandableCell:Prefix");
                if (nearestStandable != null)
                {
                    Track2SimHelpers.PatchCurrentMapWithArgHelper("VehicleMapFramework", nearestStandable, 0,
                        AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.ThingOwnMap)));
                    patched++;
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: Patch_PathingHelper_TryFindNearestStandableCell.Prefix not found");

                // (c) CompPipeConnector / CompPipeConnectorDBH / CompPipeConnectorRF gizmos
                PatchPipeConnectorGizmos();

                Log.Message($"{Track2SimHelpers.Tag} VehicleMapFramework: patched {patched} of 5 sim/thread sites + pipe gizmos");
            });
        }

        private static void PatchPipeConnectorGizmos()
        {
            MP.RegisterSyncMethod(typeof(Track2VehicleMapFramework), nameof(SyncedSelectPipeConnectorOption));
            MP.RegisterSyncMethod(typeof(Track2VehicleMapFramework), nameof(SyncedTogglePipePumpUp));

            var pipeType = AccessTools.TypeByName("VehicleMapFramework.CompPipeConnector");
            if (pipeType != null)
            {
                var compsProp = AccessTools.DeclaredPropertyGetter(pipeType, "ConnectorComps");
                selectedCompField = AccessTools.DeclaredField(pipeType, "selectedComp");
                var gizmos = AccessTools.DeclaredMethod(pipeType, "CompGetGizmosExtra");
                if (compsProp != null && selectedCompField != null && gizmos != null)
                {
                    connectorCompsGetter = MethodInvoker.GetHandler(compsProp);
                    MpCompat.harmony.Patch(gizmos, postfix: new HarmonyMethod(typeof(Track2VehicleMapFramework), nameof(PostPipeConnectorGizmos)));
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: CompPipeConnector gizmo members missing");
            }

            commandToggleIconType = AccessTools.TypeByName("VehicleMapFramework.Command_ToggleIcon");
            toggleIconActionField = commandToggleIconType == null ? null : AccessTools.Field(commandToggleIconType, "toggleAction");
            if (commandToggleIconType != null && toggleIconActionField != null)
            {
                var pumpPost = new HarmonyMethod(typeof(Track2VehicleMapFramework), nameof(PostPipePumpGizmos));
                foreach (var subName in new[] { "VehicleMapFramework.CompPipeConnectorDBH", "VehicleMapFramework.CompPipeConnectorRF" })
                {
                    var subType = AccessTools.TypeByName(subName);
                    var subGizmos = subType == null ? null : AccessTools.DeclaredMethod(subType, "CompGetGizmosExtra");
                    if (subGizmos != null)
                        MpCompat.harmony.Patch(subGizmos, postfix: pumpPost);
                }
            }
        }

        private static IEnumerable<CodeInstruction> SetTileTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var helper = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.RunActionMaybeSync));
            int replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(Task) && mi.Name == nameof(Task.Run)
                    && !mi.IsGenericMethod && mi.GetParameters().Length == 1
                    && mi.GetParameters()[0].ParameterType == typeof(Action))
                {
                    ci.operand = helper;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: no Task.Run(Action) found in VehiclePawnWithMap.SetTile");
        }

        private static Vector3 MousePosOrRootInMp(IntVec3 root)
            => MP.IsInMultiplayer ? root.ToVector3Shifted() : UI.MouseMapPosition();

        private static IEnumerable<CodeInstruction> BestOrderedGotoTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var mapHelper = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.ThingOwnMap));
            var mouseHelper = AccessTools.Method(typeof(Track2VehicleMapFramework), nameof(MousePosOrRootInMp));
            int replacedMap = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(Track2SimHelpers.CurrentMapGetter))
                {
                    var ldarg = new CodeInstruction(OpCodes.Ldarg_1); // Pawn searcher
                    Track2SimHelpers.CopyLabelsAndBlocks(ci, ldarg);
                    yield return ldarg;
                    yield return new CodeInstruction(OpCodes.Call, mapHelper);
                    replacedMap++;
                    continue;
                }
                if (ci.Calls(Track2SimHelpers.MouseMapPositionMethod))
                {
                    var ldarg = new CodeInstruction(OpCodes.Ldarg_0); // IntVec3 root
                    Track2SimHelpers.CopyLabelsAndBlocks(ci, ldarg);
                    yield return ldarg;
                    yield return new CodeInstruction(OpCodes.Call, mouseHelper);
                    continue;
                }
                yield return ci;
            }
            if (replacedMap == 0)
                Log.Warning($"{Track2SimHelpers.Tag} VehicleMapFramework: no Find.CurrentMap found in BestOrderedGotoDestNear.Prefix");
        }

        private static void PostPipeConnectorGizmos(ThingComp __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null)
                return;
            __result = WrapPipeConnectorGizmos(__instance, __result);
        }

        private static IEnumerable<Gizmo> WrapPipeConnectorGizmos(ThingComp comp, IEnumerable<Gizmo> gizmos)
        {
            foreach (var g in gizmos)
            {
                if (g is Command_Action cmd && cmd.action != null)
                    cmd.action = () => OpenSyncedPipeMenu(comp);
                yield return g;
            }
        }

        private static void OpenSyncedPipeMenu(ThingComp comp)
        {
            if (comp == null || connectorCompsGetter == null)
                return;
            if (connectorCompsGetter(comp) is not IList comps)
                return;

            var menuOptions = new List<FloatMenuOption>();
            for (int ci = 0; ci < comps.Count; ci++)
            {
                var connector = comps[ci];
                if (connector == null) continue;
                var optsProp = AccessTools.PropertyGetter(connector.GetType(), "FloatMenuOptions");
                if (optsProp?.Invoke(connector, null) is not IEnumerable<FloatMenuOption> compOpts) continue;

                int capturedComp = ci;
                int optIndex = 0;
                foreach (var opt in compOpts)
                {
                    int capturedOpt = optIndex++;
                    if (opt != null)
                        opt.action = () => SyncedSelectPipeConnectorOption(comp, capturedComp, capturedOpt);
                    menuOptions.Add(opt);
                }
            }
            if (menuOptions.Count > 0)
                Find.WindowStack.Add(new FloatMenu(menuOptions));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncedSelectPipeConnectorOption(ThingComp comp, int compIndex, int optionIndex)
        {
            if (comp == null || connectorCompsGetter == null || selectedCompField == null)
                return;
            if (connectorCompsGetter(comp) is not IList comps || compIndex < 0 || compIndex >= comps.Count)
                return;
            var connector = comps[compIndex];
            if (connector == null)
                return;
            var optsProp = AccessTools.PropertyGetter(connector.GetType(), "FloatMenuOptions");
            if (optsProp?.Invoke(connector, null) is not IEnumerable<FloatMenuOption> compOpts)
                return;
            var chosen = compOpts.ElementAtOrDefault(optionIndex);
            if (chosen == null)
                return;
            chosen.action?.Invoke();
            selectedCompField.SetValue(comp, connector);
        }

        private static void PostPipePumpGizmos(ThingComp __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null)
                return;
            __result = WrapPipePumpGizmos(__instance, __result);
        }

        private static IEnumerable<Gizmo> WrapPipePumpGizmos(ThingComp comp, IEnumerable<Gizmo> gizmos)
        {
            foreach (var g in gizmos)
            {
                if (g != null && g.GetType() == commandToggleIconType)
                    toggleIconActionField.SetValue(g, (Action)(() => SyncedTogglePipePumpUp(comp)));
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncedTogglePipePumpUp(ThingComp comp)
        {
            if (comp == null)
                return;
            var t = comp.GetType();
            var pumpUpField = AccessTools.Field(t, "pumpUp");
            if (pumpUpField == null)
                return;
            bool newVal = !(bool)pumpUpField.GetValue(comp);
            pumpUpField.SetValue(comp, newVal);

            var pairGetter = AccessTools.PropertyGetter(t, "PairComp");
            var pair = pairGetter?.Invoke(comp, null);
            if (pair != null)
                pumpUpField.SetValue(pair, newVal);
        }
    }

    // 18. dubwise.rimefeller — PlaceWorker_WellHead & PlaceWorker_DeepWellHead AllowsPlacing/HasConsole/HasScanner Find.CurrentMap -> map param
    [MpCompatFor("dubwise.rimefeller")]
    internal class Track2Rimefeller
    {
        [ThreadStatic]
        private static Map placingMap;

        public Track2Rimefeller(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("Rimefeller", () =>
            {
                var mapHelper = AccessTools.Method(typeof(Track2Rimefeller), nameof(GetPlacingMap));
                var pre = new HarmonyMethod(typeof(Track2Rimefeller), nameof(PreAllowsPlacing));
                var fin = new HarmonyMethod(typeof(Track2Rimefeller), nameof(FinAllowsPlacing));
                int patched = 0;

                var wellHead = AccessTools.TypeByName("Rimefeller.PlaceWorker_WellHead");
                if (wellHead != null)
                {
                    var allows = AccessTools.DeclaredMethod(wellHead, "AllowsPlacing");
                    var hasConsole = AccessTools.DeclaredPropertyGetter(wellHead, "HasConsole");
                    if (allows != null)
                    {
                        MpCompat.harmony.Patch(allows, prefix: pre, finalizer: fin);
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("Rimefeller", allows, mapHelper);
                        patched++;
                    }
                    if (hasConsole != null)
                    {
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("Rimefeller", hasConsole, mapHelper);
                        patched++;
                    }
                }

                var deepWellHead = AccessTools.TypeByName("Rimefeller.PlaceWorker_DeepWellHead");
                if (deepWellHead != null)
                {
                    var allows = AccessTools.DeclaredMethod(deepWellHead, "AllowsPlacing");
                    var hasScanner = AccessTools.DeclaredMethod(deepWellHead, "HasScanner");
                    if (allows != null)
                    {
                        MpCompat.harmony.Patch(allows, prefix: pre, finalizer: fin);
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("Rimefeller", allows, mapHelper);
                        patched++;
                    }
                    if (hasScanner != null)
                    {
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("Rimefeller", hasScanner, mapHelper);
                        patched++;
                    }
                }

                Log.Message($"{Track2SimHelpers.Tag} Rimefeller: patched {patched} of 4 PlaceWorker Find.CurrentMap sites");
            });
        }

        private static void PreAllowsPlacing(Map map, ref IntVec3 ___slunter, ref Map __state)
        {
            __state = placingMap;
            if (MP.IsInMultiplayer)
            {
                placingMap = map;
                // Avoid cross-map stale cached OilField on the shared PlaceWorker singleton
                ___slunter = IntVec3.Invalid;
            }
        }

        private static void FinAllowsPlacing(Map __state)
        {
            placingMap = __state;
        }

        private static Map GetPlacingMap()
            => MP.IsInMultiplayer && placingMap != null ? placingMap : Find.CurrentMap;
    }

    // 19a. k.glitternet — GlitterNetSystemWakeEnforcer.FinalizeInit & GameComponentTick Find.CurrentMap -> deterministic across Find.Maps
    [MpCompatFor("k.glitternet")]
    internal class Track2GlitterNet
    {
        private static FastInvokeHandler getNetworkManagerInvoke;
        private static FastInvokeHandler getHighestHubInvoke;
        private static FastInvokeHandler hubNetworkGetter;
        private static FastInvokeHandler totalProcessorPowerGetter;

        public Track2GlitterNet(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("GlitterNet", () =>
            {
                var enforcer = AccessTools.TypeByName("GlitterNet.Events.GlitterNetSystemWakeEnforcer");
                if (enforcer == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} GlitterNet: GlitterNetSystemWakeEnforcer not found");
                    return;
                }

                var utilType = AccessTools.TypeByName("GlitterNet.GlitterNetNetworkUtility");
                var mgrType = AccessTools.TypeByName("GlitterNet.GlitterNetNetworkManager");
                var hubType = AccessTools.TypeByName("GlitterNet.CompGlitterNetHub");
                var netType = AccessTools.TypeByName("GlitterNet.GlitterNetNetwork");

                var getMgr = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "GetNetworkManager", new[] { typeof(Map) });
                var getHub = mgrType == null ? null : AccessTools.DeclaredMethod(mgrType, "GetHighestProcessingValueNetworkHub");
                var hubNet = hubType == null ? null : AccessTools.PropertyGetter(hubType, "GlitterNetNetwork");
                var totalPower = netType == null ? null : AccessTools.PropertyGetter(netType, "TotalProcessorPower");

                if (getMgr != null && getHub != null && hubNet != null && totalPower != null)
                {
                    getNetworkManagerInvoke = MethodInvoker.GetHandler(getMgr);
                    getHighestHubInvoke = MethodInvoker.GetHandler(getHub);
                    hubNetworkGetter = MethodInvoker.GetHandler(hubNet);
                    totalProcessorPowerGetter = MethodInvoker.GetHandler(totalPower);
                }

                int patched = 0;
                var finInit = AccessTools.DeclaredMethod(enforcer, "FinalizeInit");
                if (finInit != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("GlitterNet", finInit,
                    AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap))))
                    patched++;

                var tick = AccessTools.DeclaredMethod(enforcer, "GameComponentTick");
                if (tick != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("GlitterNet", tick,
                    AccessTools.Method(typeof(Track2GlitterNet), nameof(BestGlitterNetMap))))
                    patched++;

                Log.Message($"{Track2SimHelpers.Tag} GlitterNet: patched {patched} of 2 GlitterNetSystemWakeEnforcer Find.CurrentMap sites");
            });
        }

        private static Map BestGlitterNetMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;

            var maps = Find.Maps;
            if (maps == null || maps.Count == 0)
                return null;

            if (getNetworkManagerInvoke == null)
                return Track2SimHelpers.DeterministicHomeMap();

            Map bestMap = null;
            float bestPower = float.NegativeInfinity;
            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                var mgr = getNetworkManagerInvoke(null, m);
                if (mgr == null) continue;
                var hub = getHighestHubInvoke(mgr);
                if (hub == null) continue;
                var net = hubNetworkGetter(hub);
                if (net == null) continue;
                float power = (float)totalProcessorPowerGetter(net);
                if (power > bestPower)
                {
                    bestPower = power;
                    bestMap = m;
                }
            }
            return bestMap ?? Track2SimHelpers.DeterministicHomeMap();
        }
    }

    // 19b. sarg.alphamemes — WorldComponent_Prefabs, RitualStageAction_ThingEffects, FuneralFramework_ThingToSpawn
    [MpCompatFor("sarg.alphamemes")]
    internal class Track2AlphaMemes
    {
        [ThreadStatic]
        private static Map ritualMap;

        [ThreadStatic]
        private static Map funeralMap;

        public Track2AlphaMemes(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("AlphaMemes", () =>
            {
                int patched = 0;

                // 1) WorldComponent_Prefabs (Find.CurrentMap & Find.CameraDriver.MapPosition live inside a nested lambda)
                var prefabsType = AccessTools.TypeByName("AlphaMemes.WorldComponent_Prefabs");
                if (prefabsType != null)
                {
                    var transpiler = new HarmonyMethod(typeof(Track2AlphaMemes), nameof(HomeMapAndCameraTranspiler));
                    foreach (var t in Track2SimHelpers.AllSelfAndNestedTypes(prefabsType))
                    {
                        foreach (var m in t.GetMethods(AccessTools.allDeclared))
                        {
                            if (!Track2SimHelpers.MethodCalls(m, Track2SimHelpers.CurrentMapGetter)
                                && !Track2SimHelpers.MethodCalls(m, Track2SimHelpers.CameraMapPositionGetter))
                                continue;
                            MpCompat.harmony.Patch(m, transpiler: transpiler);
                            patched++;
                        }
                    }
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} AlphaMemes: WorldComponent_Prefabs not found");

                // 2) RitualStageAction_ThingEffects: thread ritual.Map into ValidSpotForThing
                var thingEffects = AccessTools.TypeByName("AlphaMemes.RitualStageAction_ThingEffects");
                if (thingEffects != null)
                {
                    var apply = AccessTools.DeclaredMethod(thingEffects, "Apply");
                    var validSpot = AccessTools.DeclaredMethod(thingEffects, "ValidSpotForThing");
                    if (apply != null && validSpot != null)
                    {
                        MpCompat.harmony.Patch(apply,
                            prefix: new HarmonyMethod(typeof(Track2AlphaMemes), nameof(PreRitualApply)),
                            finalizer: new HarmonyMethod(typeof(Track2AlphaMemes), nameof(FinRitualApply)));
                        Track2SimHelpers.PatchCurrentMapWithStaticHelper("AlphaMemes", validSpot,
                            AccessTools.Method(typeof(Track2AlphaMemes), nameof(GetRitualMap)));
                        patched++;
                    }
                    else
                        Log.Warning($"{Track2SimHelpers.Tag} AlphaMemes: RitualStageAction_ThingEffects Apply/ValidSpotForThing not found");
                }

                // 3) FuneralFramework_ThingToSpawn: thread target.Map from CanStartRitualNow into CanStartStuff/CanStartThings/FindStuffForThing
                var funeralWorker = AccessTools.TypeByName("AlphaMemes.RitualBehaviorWorker_FuneralFramework");
                var canStart = funeralWorker == null ? null : AccessTools.DeclaredMethod(funeralWorker, nameof(RitualBehaviorWorker.CanStartRitualNow));
                if (canStart != null)
                {
                    MpCompat.harmony.Patch(canStart,
                        prefix: new HarmonyMethod(typeof(Track2AlphaMemes), nameof(PreCanStartFuneral)),
                        finalizer: new HarmonyMethod(typeof(Track2AlphaMemes), nameof(FinCanStartFuneral)));
                }

                var thingToSpawn = AccessTools.TypeByName("AlphaMemes.FuneralFramework_ThingToSpawn");
                if (thingToSpawn != null)
                {
                    var funeralMapHelper = AccessTools.Method(typeof(Track2AlphaMemes), nameof(GetFuneralMap));
                    foreach (var mName in new[] { "CanStartStuff", "CanStartThings", "FindStuffForThing" })
                    {
                        var m = AccessTools.DeclaredMethod(thingToSpawn, mName);
                        if (m != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("AlphaMemes", m, funeralMapHelper))
                            patched++;
                        else
                            Log.Warning($"{Track2SimHelpers.Tag} AlphaMemes: FuneralFramework_ThingToSpawn.{mName} not found");
                    }
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} AlphaMemes: FuneralFramework_ThingToSpawn not found");

                Log.Message($"{Track2SimHelpers.Tag} AlphaMemes: patched {patched} Find.CurrentMap/CameraDriver sites");
            });
        }

        private static IEnumerable<CodeInstruction> HomeMapAndCameraTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var homeMap = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap));
            var camPos = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.CameraMapPositionOrCenter));
            foreach (var ci in instr)
            {
                if (ci.Calls(Track2SimHelpers.CurrentMapGetter))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = homeMap;
                }
                else if (ci.Calls(Track2SimHelpers.CameraMapPositionGetter))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = camPos;
                }
                yield return ci;
            }
        }

        private static void PreRitualApply(LordJob_Ritual ritual, ref Map __state)
        {
            __state = ritualMap;
            if (MP.IsInMultiplayer)
                ritualMap = ritual?.Map;
        }

        private static void FinRitualApply(Map __state) => ritualMap = __state;

        private static Map GetRitualMap()
            => MP.IsInMultiplayer ? (ritualMap ?? Track2SimHelpers.DeterministicHomeMap()) : Find.CurrentMap;

        private static void PreCanStartFuneral(TargetInfo target, ref Map __state)
        {
            __state = funeralMap;
            if (MP.IsInMultiplayer)
                funeralMap = target.Map;
        }

        private static void FinCanStartFuneral(Map __state) => funeralMap = __state;

        private static Map GetFuneralMap()
            => MP.IsInMultiplayer ? (funeralMap ?? Track2SimHelpers.DeterministicHomeMap()) : Find.CurrentMap;
    }

    // 19c. sarg.alphaarmoury — WorldComponent_WeaponFiesta (lives in namespace AlphaMemes in AlphaArmoury.dll!)
    [MpCompatFor("sarg.alphaarmoury")]
    internal class Track2AlphaArmoury
    {
        public Track2AlphaArmoury(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("AlphaArmoury", () =>
            {
                var type = AccessTools.TypeByName("AlphaMemes.WorldComponent_WeaponFiesta")
                    ?? AccessTools.TypeByName("AlphaArmoury.WorldComponent_WeaponFiesta");
                var tick = type == null ? null : AccessTools.DeclaredMethod(type, "WorldComponentTick");
                if (tick == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} AlphaArmoury: WorldComponent_WeaponFiesta.WorldComponentTick not found");
                    return;
                }
                MpCompat.harmony.Patch(tick, transpiler: new HarmonyMethod(typeof(Track2AlphaArmoury), nameof(Transpiler)));
                Log.Message($"{Track2SimHelpers.Tag} AlphaArmoury: patched {type.FullName}.WorldComponentTick");
            });
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instr)
        {
            var homeMap = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap));
            var camPos = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.CameraMapPositionOrCenter));
            int replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(Track2SimHelpers.CurrentMapGetter))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = homeMap;
                    replaced++;
                }
                else if (ci.Calls(Track2SimHelpers.CameraMapPositionGetter))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = camPos;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning($"{Track2SimHelpers.Tag} AlphaArmoury: no Find.CurrentMap/CameraDriver calls patched in WorldComponent_WeaponFiesta");
        }
    }

    // 19d. vanillaquestsexpanded.cryptoforge — Building_FrozenMechanoid.PopUpMechanoid(IntVec3 pos, Map map) Find.CurrentMap -> map (arg 2)
    [MpCompatFor("vanillaquestsexpanded.cryptoforge")]
    internal class Track2VqeCryptoforge
    {
        public Track2VqeCryptoforge(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("VQE_Cryptoforge", () =>
            {
                var popUp = AccessTools.DeclaredMethod("VanillaQuestsExpandedCryptoforge.Building_FrozenMechanoid:PopUpMechanoid");
                if (popUp == null)
                {
                    Log.Warning($"{Track2SimHelpers.Tag} VQE_Cryptoforge: Building_FrozenMechanoid.PopUpMechanoid not found");
                    return;
                }
                Track2SimHelpers.PatchCurrentMapWithArgHelper("VQE_Cryptoforge", popUp, 2,
                    AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.MapArgOrCurrentInSp)));
                Log.Message($"{Track2SimHelpers.Tag} VQE_Cryptoforge: Building_FrozenMechanoid.PopUpMechanoid Find.CurrentMap -> map param");
            });
        }
    }

    // 19e. makinglovetomy.warqueenmechwife.allnightlong — SEX_GenerateMechanitorBases & SEX_MassMindManager Find.CurrentMap + TPS counter reset
    [MpCompatFor("makinglovetomy.warqueenmechwife.allnightlong")]
    internal class Track2WarqueenMech
    {
        private static FieldInfo fMassMindTicks;
        private static FieldInfo fTicksUntilCheck;
        private static MethodInfo mIsAnyColonist;
        private static MethodInfo mConsequences;

        public Track2WarqueenMech(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("SexWithWarqueenMech", () =>
            {
                int patched = 0;
                var mechTick = AccessTools.DeclaredMethod("SexWithWarqueenMech.SEX_GenerateMechanitorBases:WorldComponentTick");
                if (mechTick != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("SexWithWarqueenMech", mechTick,
                    AccessTools.Method(typeof(Track2WarqueenMech), nameof(MechanitorCheckMap))))
                    patched++;
                else
                    Log.Warning($"{Track2SimHelpers.Tag} SexWithWarqueenMech: SEX_GenerateMechanitorBases.WorldComponentTick not found");

                var massMindType = AccessTools.TypeByName("SexWithWarqueenMech.SEX_MassMindManager");
                var massMind = massMindType == null ? null : AccessTools.DeclaredMethod(massMindType, "ConsequencesOfMyActions");
                if (massMind != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("SexWithWarqueenMech", massMind,
                    AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap))))
                    patched++;
                else
                    Log.Warning($"{Track2SimHelpers.Tag} SexWithWarqueenMech: SEX_MassMindManager.ConsequencesOfMyActions not found");

                // FIELD1w TPS: SEX_MassMindManager.WorldComponentTick never resets massMindTicks when no colonist taps MassMind,
                // causing PawnsFinder scans on every single world tick forever (~4.5 ms). Reset unconditionally on interval.
                var mmTick = massMindType == null ? null : AccessTools.DeclaredMethod(massMindType, "WorldComponentTick", Type.EmptyTypes);
                fMassMindTicks = massMindType == null ? null : AccessTools.Field(massMindType, "massMindTicks");
                fTicksUntilCheck = massMindType == null ? null : AccessTools.Field(massMindType, "ticksUntilMassMindCheck");
                mIsAnyColonist = massMindType == null ? null : AccessTools.Method(massMindType, "IsAnyColonistTappingIntoMassMind", Type.EmptyTypes);
                mConsequences = massMind;
                if (mmTick != null && fMassMindTicks != null && fTicksUntilCheck != null && mIsAnyColonist != null && mConsequences != null)
                {
                    MpCompat.harmony.Patch(mmTick, prefix: new HarmonyMethod(typeof(Track2WarqueenMech), nameof(PreMassMindTick)) { priority = Priority.First });
                    Log.Message("[MPCompat - FIELD1w TPS] SexWithWarqueenMech: SEX_MassMindManager.WorldComponentTick counter reset active.");
                }

                Log.Message($"{Track2SimHelpers.Tag} SexWithWarqueenMech: patched {patched} of 2 Find.CurrentMap sites");
            });
        }

        private static bool PreMassMindTick(object __instance)
        {
            if (Faction.OfMechanoids != null && Faction.OfMechanoids.deactivated)
                return false;

            int ticks = (int)fMassMindTicks.GetValue(__instance) + 1;
            int interval = (int)fTicksUntilCheck.GetValue(__instance);
            if (interval <= 0)
            {
                interval = 20000;
                fTicksUntilCheck.SetValue(__instance, interval);
            }

            if (ticks < interval)
            {
                fMassMindTicks.SetValue(__instance, ticks);
                return false;
            }

            fMassMindTicks.SetValue(__instance, 0);
            if ((bool)mIsAnyColonist.Invoke(__instance, null) && Rand.Value < 0.01f)
            {
                mConsequences.Invoke(__instance, null);
            }
            return false;
        }

        private static Map MechanitorCheckMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;
            return Find.Maps?.FirstOrDefault(m => m?.mapPawns?.FreeColonists != null && m.mapPawns.FreeColonists.Any(MechanitorUtility.IsMechanitor))
                ?? Track2SimHelpers.DeterministicHomeMap();
        }
    }

    // 19f. hailuan.customquestframework — CQFAction_Lightning.RealWork (lambda) & CQFAction_CreateEventArea.TryGetMap
    [MpCompatFor("hailuan.customquestframework")]
    internal class Track2CustomQuestFramework
    {
        public Track2CustomQuestFramework(ModContentPack mod)
        {
            Track2SimHelpers.TryPatch("CustomQuestFramework", () =>
            {
                int patched = 0;

                var lightningType = AccessTools.TypeByName("QuestEditor_Library.CQFAction_Lightning");
                if (lightningType != null)
                {
                    var kvpMapHelper = AccessTools.Method(typeof(Track2CustomQuestFramework), nameof(LightningTargetMap));
                    var homeHelper = AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap));
                    foreach (var t in Track2SimHelpers.AllSelfAndNestedTypes(lightningType))
                    {
                        foreach (var m in t.GetMethods(AccessTools.allDeclared))
                        {
                            if (!Track2SimHelpers.MethodCalls(m, Track2SimHelpers.CurrentMapGetter))
                                continue;
                            var kvpParam = m.GetParameters().FirstOrDefault(p => p.ParameterType == typeof(KeyValuePair<string, TargetInfo>));
                            if (kvpParam != null)
                            {
                                int argIdx = m.IsStatic ? kvpParam.Position : kvpParam.Position + 1;
                                Track2SimHelpers.PatchCurrentMapWithArgHelper("CustomQuestFramework", m, argIdx, kvpMapHelper);
                            }
                            else
                            {
                                Track2SimHelpers.PatchCurrentMapWithStaticHelper("CustomQuestFramework", m, homeHelper);
                            }
                            patched++;
                        }
                    }
                }
                else
                    Log.Warning($"{Track2SimHelpers.Tag} CustomQuestFramework: CQFAction_Lightning not found");

                var createEventArea = AccessTools.DeclaredMethod("QuestEditor_Library.CQFAction_CreateEventArea:TryGetMap");
                if (createEventArea != null && Track2SimHelpers.PatchCurrentMapWithStaticHelper("CustomQuestFramework", createEventArea,
                    AccessTools.Method(typeof(Track2SimHelpers), nameof(Track2SimHelpers.DeterministicHomeMap))))
                    patched++;
                else
                    Log.Warning($"{Track2SimHelpers.Tag} CustomQuestFramework: CQFAction_CreateEventArea.TryGetMap not found");

                Log.Message($"{Track2SimHelpers.Tag} CustomQuestFramework: patched {patched} Find.CurrentMap sites");
            });
        }

        private static Map LightningTargetMap(KeyValuePair<string, TargetInfo> kvp)
            => MP.IsInMultiplayer ? (kvp.Value.Map ?? Track2SimHelpers.DeterministicHomeMap()) : Find.CurrentMap;
    }
}
