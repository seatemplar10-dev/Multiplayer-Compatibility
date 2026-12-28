using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Shared helpers for Track 2 audit fixes (Combat RNG isolation, GravshipFleet unwatched determinism,
    /// unsaved static dictionary/cache clears &amp; rebuilds, UI->Sim sync, and Multifaction Spectator-69 fixes).
    /// Every behavioral patch is a strict no-op in single-player, null-safe at startup, and uses only
    /// natively MP-serializable parameter types in synced methods.
    /// </summary>
    internal static class Track2SMF
    {
        public const string Tag = "[MPCompat - Track2SMF] ";

        private static readonly List<Action> ResetCallbacks = new List<Action>();
        private static readonly List<Action> FinalizeCallbacks = new List<Action>();
        private static bool resetHooked;
        private static bool finalizeHooked;

        public static bool Patch(
            MethodBase target,
            Type owner,
            string prefix = null,
            string postfix = null,
            string transpiler = null,
            string finalizer = null,
            int prefixPriority = Priority.Normal,
            string label = null)
        {
            if (target == null)
            {
                Log.Warning(Tag + (label ?? "unknown target") + ": method not found, skipped");
                return false;
            }
            try
            {
                var pre = prefix == null ? null : new HarmonyMethod(owner, prefix) { priority = prefixPriority };
                var post = postfix == null ? null : new HarmonyMethod(owner, postfix);
                var tr = transpiler == null ? null : new HarmonyMethod(owner, transpiler);
                var fin = finalizer == null ? null : new HarmonyMethod(owner, finalizer);
                MpCompat.harmony.Patch(target, prefix: pre, postfix: post, transpiler: tr, finalizer: fin);
                return true;
            }
            catch (Exception e)
            {
                Log.Error(Tag + (label ?? target.Name) + ": patch failed: " + e);
                return false;
            }
        }

        public static bool PatchPushPopRandMp(MethodBase target, string label)
        {
            return Patch(
                target,
                typeof(Track2SMF),
                prefix: nameof(PushRandPre),
                finalizer: nameof(PopRandFin),
                prefixPriority: Priority.First,
                label: label);
        }

        private static void PushRandPre(out bool __state)
        {
            // Keep Host (main thread) and joining Client (LongEvent worker thread via OffThreadRand)
            // symmetric during Game.LoadGame() so both isolate Rand identically.
            if (!MP.IsInMultiplayer)
            {
                __state = false;
                return;
            }
            Rand.PushState();
            __state = true;
        }

        private static void PopRandFin(bool __state)
        {
            if (__state && (UnityData.IsInMainThread || MP.IsInMultiplayer))
                Rand.PopState();
        }

        public static void RegisterReset(Action callback)
        {
            if (callback == null) return;
            ResetCallbacks.Add(callback);
            if (resetHooked) return;
            resetHooked = true;
            var me = typeof(Track2SMF);
            Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)), me, postfix: nameof(RunResets), label: "ClearAllMapsAndWorld reset hook");
            Patch(AccessTools.Method(typeof(Game), nameof(Game.LoadGame)), me, prefix: nameof(RunResets), label: "Game.LoadGame reset hook");
            Patch(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)), me, prefix: nameof(RunResets), label: "Game.InitNewGame reset hook");
        }

        public static void RegisterFinalize(Action callback)
        {
            if (callback == null) return;
            FinalizeCallbacks.Add(callback);
            if (finalizeHooked) return;
            finalizeHooked = true;
            Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), typeof(Track2SMF), postfix: nameof(RunFinalizes), label: "Game.FinalizeInit hook");
        }

        private static void RunResets()
        {
            for (int i = 0; i < ResetCallbacks.Count; i++)
            {
                try { ResetCallbacks[i](); }
                catch (Exception e) { Log.Warning(Tag + "reset callback failed: " + e.Message); }
            }
        }

        private static void RunFinalizes()
        {
            if (!MP.IsInMultiplayer) return;
            for (int i = 0; i < FinalizeCallbacks.Count; i++)
            {
                try { FinalizeCallbacks[i](); }
                catch (Exception e) { Log.Warning(Tag + "finalize callback failed: " + e.Message); }
            }
        }

        public static void ClearFieldCollection(FieldInfo field, object instance = null)
        {
            if (field == null) return;
            try
            {
                var val = field.GetValue(instance);
                ClearCollection(val);
            }
            catch { }
        }

        public static void ClearCollection(object col)
        {
            if (col == null) return;
            if (col is IDictionary dict) { dict.Clear(); return; }
            if (col is IList list) { list.Clear(); return; }
            var clearM = AccessTools.Method(col.GetType(), "Clear", Type.EmptyTypes);
            clearM?.Invoke(col, null);
        }

        public static bool IsMultifactionMp()
            => MP.IsInMultiplayer && RightPlayerFaction.PlayerFactionCount() >= 2;

        public static List<Faction> RealPlayerFactions()
        {
            var result = new List<Faction>();
            var all = Find.FactionManager?.AllFactionsListForReading;
            if (all == null) return result;
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f != null && f.IsPlayer && !FullCust3.IsSpectator(f))
                    result.Add(f);
            }
            result.Sort((a, b) => a.loadID.CompareTo(b.loadID));
            return result;
        }

        public static bool IsRealPlayerFaction(Faction f)
            => f != null && f.IsPlayer && !FullCust3.IsSpectator(f);

        public static Map HomeMapOf(Faction f)
        {
            if (f == null || Find.Maps == null) return null;
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m != null && m.ParentFaction == f && m.Parent is Settlement)
                    return m;
            }
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m != null && m.ParentFaction == f)
                    return m;
            }
            return null;
        }

        public static Map DeterministicPlayerHomeMap(Faction preferred = null)
        {
            if (IsRealPlayerFaction(preferred))
            {
                var pm = HomeMapOf(preferred);
                if (pm != null) return pm;
            }
            var low = FullCust3.LowestRealPlayer();
            if (low != null)
            {
                var lm = HomeMapOf(low);
                if (lm != null) return lm;
            }
            if (Find.Maps != null)
            {
                for (int i = 0; i < Find.Maps.Count; i++)
                {
                    var m = Find.Maps[i];
                    if (m != null && IsRealPlayerFaction(m.ParentFaction))
                        return m;
                }
                if (Find.Maps.Count > 0) return Find.Maps[0];
            }
            return null;
        }

        /// <summary>Replaces every (getter -> Faction.get_OfPlayer) pair with (getter -> Dup -> RightPlayerFaction.Resolve).</summary>
        public static IEnumerable<CodeInstruction> TranspileResolveAfterGetter(
            IEnumerable<CodeInstruction> instr,
            MethodInfo precedingGetter,
            out int swapped)
        {
            var list = new List<CodeInstruction>(instr);
            swapped = 0;
            for (int i = 1; i < list.Count; i++)
            {
                if (!list[i].Calls(FullCust3.OfPlayerGetter) || !list[i - 1].Calls(precedingGetter))
                    continue;
                var dup = new CodeInstruction(OpCodes.Dup);
                dup.labels.AddRange(list[i].labels);
                list[i].labels.Clear();
                list.Insert(i, dup);
                list[i + 1].opcode = OpCodes.Call;
                list[i + 1].operand = FullCust3.ResolveM;
                i++;
                swapped++;
            }
            return list;
        }
    }

    // ===========================================================================================================
    // 1. astryl.flourish (Flourish.dll) — Superseded by Source/Mods/FlourishCompat.cs (full deterministic MP +
    //    session-synced settings + deterministic DoGore + NowTick AsyncTime isolation + 15 static cache resets).
    // ===========================================================================================================

    // ===========================================================================================================
    // 2. asunib.gravshipfleet (GravshipFleet.dll) — FleetLauncher.Begin unwatched determinism
    //    (Note: AdvanceAirborne, Patch_VanillaClock, Patch_FleetClock are already patched in FullCust1.cs)
    // ===========================================================================================================
    [MpCompatFor("asunib.gravshipfleet")]
    internal class Track2GravshipFleet
    {
        private static int replaced;

        public Track2GravshipFleet(ModContentPack mod)
        {
            try
            {
                var launcher = AccessTools.TypeByName("GravshipFleet.FleetLauncher");
                var beginM = launcher == null ? null : AccessTools.DeclaredMethod(launcher, "Begin");
                bool ok = Track2SMF.Patch(beginM, typeof(Track2GravshipFleet), transpiler: nameof(TranspileBegin), label: "GravshipFleet.FleetLauncher:Begin");
                Log.Message(Track2SMF.Tag + "asunib.gravshipfleet: FleetLauncher.Begin unwatched determinism " + (ok ? "active (CurrentMap x" + replaced + ")" : "FAILED"));
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "asunib.gravshipfleet init failed: " + e);
            }
        }

        public static Map CurrentMapOrNullInMp() => MP.IsInMultiplayer ? null : Find.CurrentMap;

        private static IEnumerable<CodeInstruction> TranspileBegin(IEnumerable<CodeInstruction> instr)
        {
            var curMapGetter = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var helper = AccessTools.Method(typeof(Track2GravshipFleet), nameof(CurrentMapOrNullInMp));
            foreach (var ci in instr)
            {
                if (ci.Calls(curMapGetter))
                {
                    replaced++;
                    yield return new CodeInstruction(OpCodes.Call, helper) { labels = ci.labels, blocks = ci.blocks };
                }
                else yield return ci;
            }
        }
    }

    // ===========================================================================================================
    // 3. linnun.fluffybreakdowns (Fluffy_Breakdowns.dll) — Push/Pop Rand on MapComponentTick + no UI dict insert
    // ===========================================================================================================
    [MpCompatFor("linnun.fluffybreakdowns")]
    internal class Track2FluffyBreakdowns
    {
        private static FieldInfo fDurabilities;

        public Track2FluffyBreakdowns(ModContentPack mod)
        {
            try
            {
                var compT = AccessTools.TypeByName("Fluffy_Breakdowns.MapComponent_Durability");
                if (compT == null) { Log.Warning(Track2SMF.Tag + "linnun.fluffybreakdowns: MapComponent_Durability not found"); return; }

                fDurabilities = AccessTools.Field(compT, "_durabilities");
                var tickM = AccessTools.DeclaredMethod(compT, "MapComponentTick");
                var getDurM = AccessTools.DeclaredMethod(compT, "GetDurability", new[] { typeof(CompBreakdownable) });

                bool okTick = Track2SMF.PatchPushPopRandMp(tickM, "FluffyBreakdowns MapComponentTick");
                bool okGet = Track2SMF.Patch(getDurM, typeof(Track2FluffyBreakdowns), prefix: nameof(GetDurabilityPre), label: "FluffyBreakdowns GetDurability");
                Log.Message(Track2SMF.Tag + "linnun.fluffybreakdowns: tick Rand=" + okTick + ", UI GetDurability guard=" + okGet);
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "linnun.fluffybreakdowns init failed: " + e);
            }
        }

        private static bool GetDurabilityPre(object __instance, CompBreakdownable comp, ref float __result)
        {
            if (!MP.IsInMultiplayer || !FullCust3.InInterface()) return true;
            if (comp == null || fDurabilities == null) { __result = 1f; return false; }
            if (fDurabilities.GetValue(__instance) is Dictionary<CompBreakdownable, float> dict && dict.TryGetValue(comp, out float v))
                __result = v;
            else
                __result = 1f;
            return false;
        }
    }

    // ===========================================================================================================
    // 4. telardo.fireworks (Fireworks.dll) — Launch gizmo sync, UnityRand on GetRandomOutcome, PushPopRand on VFX
    // ===========================================================================================================
    [MpCompatFor("telardo.fireworks")]
    internal class Track2Fireworks
    {
        public Track2Fireworks(ModContentPack mod)
        {
            try
            {
                var compT = AccessTools.TypeByName("Fireworks.CompLaunchFireworks");
                if (compT != null)
                {
                    try { MpCompat.RegisterLambdaMethod(compT, "CompGetGizmosExtra", 0); }
                    catch (Exception e) { Log.Warning(Track2SMF.Tag + "Fireworks CompGetGizmosExtra lambda sync failed: " + e.Message); }

                    var getOutcome = AccessTools.DeclaredMethod(compT, "GetRandomOutcome");
                    if (getOutcome != null)
                        PatchingUtilities.PatchUnityRand(getOutcome, false);
                }

                int vfxPatched = 0;
                var spawnerT = AccessTools.TypeByName("Fireworks.FireworkSpawner");
                if (spawnerT != null)
                {
                    if (Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(spawnerT, "TrySpawnParticleForSubEmitter"), "Fireworks TrySpawnParticleForSubEmitter"))
                        vfxPatched++;
                    foreach (var m in spawnerT.GetMethods(AccessTools.allDeclared))
                        if (m.Name == "TrySpawnFleck" && Track2SMF.PatchPushPopRandMp(m, "Fireworks TrySpawnFleck"))
                            vfxPatched++;
                }

                var particleT = AccessTools.TypeByName("Fireworks.FleckParticle");
                if (particleT != null)
                {
                    foreach (var name in new[] { "TimeInterval", "Setup", "Tick", "Explode" })
                    {
                        var m = AccessTools.DeclaredMethod(particleT, name);
                        if (m != null && Track2SMF.PatchPushPopRandMp(m, "Fireworks FleckParticle:" + name))
                            vfxPatched++;
                    }
                }

                Log.Message(Track2SMF.Tag + "telardo.fireworks: gizmo synced, GetRandomOutcome UnityRand patched, " + vfxPatched + " VFX Rand methods isolated");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "telardo.fireworks init failed: " + e);
            }
        }
    }

    // ===========================================================================================================
    // 5. biomesteam.geneticsmushkin (BiomesGeneticsMushkin.dll) — Per-faction symbiosis lookup + cache clear
    // ===========================================================================================================
    [MpCompatFor("biomesteam.geneticsmushkin")]
    internal class Track2GeneticsMushkin
    {
        private static FieldInfo fAllPawns, fPlayerPawns, fLastTick;
        private static MethodInfo mGetAllPawns;
        [ThreadStatic] private static Faction thoughtFaction;

        public Track2GeneticsMushkin(ModContentPack mod)
        {
            try
            {
                var utilT = AccessTools.TypeByName("BiomesGeneticsMushkin.GeneralUtility");
                var thoughtT = AccessTools.TypeByName("BiomesGeneticsMushkin.Thought_FungalSymbiosis");
                if (utilT == null) { Log.Warning(Track2SMF.Tag + "biomesteam.geneticsmushkin: GeneralUtility not found"); return; }

                fAllPawns = AccessTools.Field(utilT, "fungalSymbiosisPawns");
                fPlayerPawns = AccessTools.Field(utilT, "fungalSymbiosisPawns_Player");
                fLastTick = AccessTools.Field(utilT, "lastRecacheTick");
                mGetAllPawns = AccessTools.PropertyGetter(utilT, "GetFungalSymbiosisPawns");
                var mGetPlayer = AccessTools.PropertyGetter(utilT, "GetFungalSymbiosisPawns_Player");

                var me = typeof(Track2GeneticsMushkin);
                Track2SMF.Patch(mGetPlayer, me, prefix: nameof(GetPlayerPre), label: "Mushkin GetFungalSymbiosisPawns_Player");
                if (thoughtT != null)
                {
                    Track2SMF.Patch(AccessTools.DeclaredMethod(thoughtT, "ThoughtInterval"), me, prefix: nameof(ThoughtPre), finalizer: nameof(ThoughtFin), label: "Mushkin ThoughtInterval");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(thoughtT, "MoodOffset"), me, prefix: nameof(ThoughtPre), finalizer: nameof(ThoughtFin), label: "Mushkin MoodOffset");
                }
                Track2SMF.RegisterReset(ClearCache);
                Log.Message(Track2SMF.Tag + "biomesteam.geneticsmushkin: per-faction fungal symbiosis lookup + load clear active");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "biomesteam.geneticsmushkin init failed: " + e);
            }
        }

        private static void ThoughtPre(Thought __instance, out Faction __state)
        {
            __state = thoughtFaction;
            if (MP.IsInMultiplayer)
                thoughtFaction = __instance?.pawn?.Faction;
        }

        private static void ThoughtFin(Faction __state)
        {
            if (MP.IsInMultiplayer)
                thoughtFaction = __state;
        }

        private static bool GetPlayerPre(ref List<Pawn> __result)
        {
            if (!MP.IsInMultiplayer) return true;
            var targetFaction = thoughtFaction ?? Faction.OfPlayerSilentFail;
            var all = mGetAllPawns?.Invoke(null, null) as List<Pawn>;
            var filtered = new List<Pawn>();
            if (all != null && targetFaction != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    var p = all[i];
                    if (p != null && p.Faction == targetFaction)
                        filtered.Add(p);
                }
            }
            __result = filtered;
            return false;
        }

        private static void ClearCache()
        {
            fAllPawns?.SetValue(null, null);
            fPlayerPawns?.SetValue(null, null);
            fLastTick?.SetValue(null, -1);
        }
    }

    // ===========================================================================================================
    // 6. vanillaexpanded.vmemese (VanillaMemesExpanded.dll)
    //    - Clear 13 unsaved StaticCollections caches on load
    //    - Merge (instead of overwrite) colonist_junk_tracker / colonist_obelisk_tracker across maps
    //    - Recompute map caches deterministically on FinalizeInit
    //    - Loop all 8 Spectator-69 WorldComponentTick classes over real player factions in multifaction MP
    // ===========================================================================================================
    [MpCompatFor("vanillaexpanded.vmemese")]
    internal class Track2VanillaMemesExpanded
    {
        private static readonly string[] StaticCollectionNames =
        {
            "colonist_junk_tracker", "colonist_obelisk_tracker",
            "hospitalTilesInMap", "hospitalDirty", "hospitalImpressive",
            "libraryTilesInMap", "libraryDirty", "libraryImpressive",
            "roomsInMap", "objectsToDeconstruct_InMap",
            "firesInTheMap", "pensInTheMap", "legendaryBooksInTheMap"
        };

        private static readonly (string typeName, int defaultInterval)[] WorldTickSpecs =
        {
            ("VanillaMemesExpanded.WorldComponent_AgeAndIllnessTracker", 3000),
            ("VanillaMemesExpanded.WorldComponent_AlcoholScarsAndSlaveryTracker", 15000),
            ("VanillaMemesExpanded.WorldComponent_BestCrafterTracker", 6000),
            ("VanillaMemesExpanded.WorldComponent_BestMeleeLeaderTracker", 6000),
            ("VanillaMemesExpanded.WorldComponent_BestPsycasterAndTitleTracker", 6000),
            ("VanillaMemesExpanded.WorldComponent_BonfireTracker", 10000),
            ("VanillaMemesExpanded.WorldComponent_MoodTracker", 6000),
            ("VanillaMemesExpanded.WorldComponent_TravellingAndTradingTracker", 6000)
        };

        private static readonly (string typeName, int interval)[] MapCompSpecs =
        {
            ("VanillaMemesExpanded.MapComponent_FireAndPenTracker", 2000),
            ("VanillaMemesExpanded.MapComponent_JunkTracker", 12000),
            ("VanillaMemesExpanded.MapComponent_ObeliskTracker", 3000),
            ("VanillaMemesExpanded.MapComponent_RoomsInMap", 6000)
        };

        private static FieldInfo[] staticFields;
        private static FieldInfo fStaticJunk, fStaticObelisk, fJunkBackup, fObeliskBackup;
        private static readonly Dictionary<Type, (FieldInfo tickCounter, FieldInfo tickIntervalField, int defaultInterval)> wcMeta
            = new Dictionary<Type, (FieldInfo, FieldInfo, int)>();
        private static readonly List<(Type type, FieldInfo tickCounter, int interval)> mcMeta
            = new List<(Type, FieldInfo, int)>();

        [ThreadStatic] private static bool inWorldLoop;

        public Track2VanillaMemesExpanded(ModContentPack mod)
        {
            try
            {
                var scType = AccessTools.TypeByName("VanillaMemesExpanded.StaticCollections");
                if (scType != null)
                {
                    staticFields = StaticCollectionNames.Select(n => AccessTools.Field(scType, n)).Where(f => f != null).ToArray();
                    fStaticJunk = AccessTools.Field(scType, "colonist_junk_tracker");
                    fStaticObelisk = AccessTools.Field(scType, "colonist_obelisk_tracker");
                }

                var me = typeof(Track2VanillaMemesExpanded);

                var junkT = AccessTools.TypeByName("VanillaMemesExpanded.MapComponent_JunkTracker");
                if (junkT != null)
                {
                    fJunkBackup = AccessTools.Field(junkT, "colonist_junk_tracker_backup");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(junkT, "FinalizeInit"), me, prefix: nameof(JunkFinalizePre), label: "VME JunkTracker.FinalizeInit");
                }

                var obeliskT = AccessTools.TypeByName("VanillaMemesExpanded.MapComponent_ObeliskTracker");
                if (obeliskT != null)
                {
                    fObeliskBackup = AccessTools.Field(obeliskT, "colonist_obelisk_tracker_backup");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(obeliskT, "FinalizeInit"), me, prefix: nameof(ObeliskFinalizePre), label: "VME ObeliskTracker.FinalizeInit");
                }

                foreach (var (tn, interval) in MapCompSpecs)
                {
                    var t = AccessTools.TypeByName(tn);
                    if (t == null) continue;
                    var tc = AccessTools.Field(t, "tickCounter");
                    if (tc != null) mcMeta.Add((t, tc, interval));
                }

                int wcPatched = 0;
                foreach (var (tn, defInterval) in WorldTickSpecs)
                {
                    var t = AccessTools.TypeByName(tn);
                    if (t == null) continue;
                    var tc = AccessTools.Field(t, "tickCounter");
                    var ti = AccessTools.Field(t, "tickInterval");
                    var m = AccessTools.DeclaredMethod(t, "WorldComponentTick");
                    if (tc != null && m != null)
                    {
                        wcMeta[t] = (tc, ti != null && !ti.IsLiteral ? ti : null, defInterval);
                        if (Track2SMF.Patch(m, me, prefix: nameof(WorldTickPre), label: "VME " + t.Name))
                            wcPatched++;
                    }
                }

                Track2SMF.RegisterReset(ClearStaticCollections);
                Track2SMF.RegisterFinalize(RebuildMapCaches);
                Log.Message(Track2SMF.Tag + "vanillaexpanded.vmemese: " + (staticFields?.Length ?? 0) + " static dicts cleared, multi-map merge + finalize rebuild, " + wcPatched + "/8 WorldComponentTicks multifaction-safe");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "vanillaexpanded.vmemese init failed: " + e);
            }
        }

        private static void ClearStaticCollections()
        {
            if (staticFields == null) return;
            for (int i = 0; i < staticFields.Length; i++)
                Track2SMF.ClearFieldCollection(staticFields[i]);
        }

        private static bool JunkFinalizePre(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || fStaticJunk == null || fJunkBackup == null) return true;
            var target = fStaticJunk.GetValue(null) as Dictionary<Pawn, int>;
            if (target == null)
            {
                target = new Dictionary<Pawn, int>();
                fStaticJunk.SetValue(null, target);
            }
            if (fJunkBackup.GetValue(__instance) is Dictionary<Pawn, int> backup)
            {
                foreach (var kv in backup)
                    if (kv.Key != null) target[kv.Key] = kv.Value;
            }
            return false;
        }

        private static bool ObeliskFinalizePre(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || fStaticObelisk == null || fObeliskBackup == null) return true;
            var target = fStaticObelisk.GetValue(null) as Dictionary<Pawn, bool>;
            if (target == null)
            {
                target = new Dictionary<Pawn, bool>();
                fStaticObelisk.SetValue(null, target);
            }
            if (fObeliskBackup.GetValue(__instance) is Dictionary<Pawn, bool> backup)
            {
                foreach (var kv in backup)
                    if (kv.Key != null) target[kv.Key] = kv.Value;
            }
            return false;
        }

        private static void RebuildMapCaches()
        {
            if (Find.Maps == null || mcMeta.Count == 0) return;
            foreach (var map in Find.Maps)
            {
                if (map == null) continue;
                var owner = Track2SMF.IsRealPlayerFaction(map.ParentFaction) ? map.ParentFaction : FullCust3.LowestRealPlayer();
                bool pushed = owner != null && owner != Faction.OfPlayer;
                if (pushed) FullCust3.Push(map, owner);
                try
                {
                    foreach (var (t, tc, interval) in mcMeta)
                    {
                        var comp = map.GetComponent(t);
                        if (comp == null) continue;
                        int saved = (int)tc.GetValue(comp);
                        try
                        {
                            tc.SetValue(comp, interval);
                            comp.MapComponentTick();
                        }
                        finally
                        {
                            tc.SetValue(comp, saved);
                        }
                    }
                }
                catch (Exception e) { Log.Warning(Track2SMF.Tag + "VME RebuildMapCaches error: " + e.Message); }
                finally { if (pushed) FullCust3.Pop(map); }
            }
        }

        private static bool WorldTickPre(WorldComponent __instance)
        {
            if (inWorldLoop || !Track2SMF.IsMultifactionMp()) return true;
            if (!wcMeta.TryGetValue(__instance.GetType(), out var meta)) return true;

            int threshold = meta.tickIntervalField != null ? (int)meta.tickIntervalField.GetValue(__instance) : meta.defaultInterval;
            int current = (int)meta.tickCounter.GetValue(__instance);
            if (current < threshold) return true; // fast path: just let stock increment tickCounter and return

            var factions = Track2SMF.RealPlayerFactions();
            if (factions.Count == 0) return true;

            inWorldLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    meta.tickCounter.SetValue(__instance, threshold);
                    FullCust3.Push(null, factions[i]);
                    try { __instance.WorldComponentTick(); }
                    finally { FullCust3.Pop(null); }
                }
            }
            finally { inWorldLoop = false; }
            return false;
        }
    }

    // ===========================================================================================================
    // 7. sarg.alphabooks (AlphaBooks.dll) — Clear & rebuild pawnsAndBiomes / pawnsAndCondiments on load
    // ===========================================================================================================
    [MpCompatFor("sarg.alphabooks")]
    internal class Track2AlphaBooks
    {
        private static FieldInfo fBiomes, fCondiments, fBiomeDef, fCondimentDef;
        private static MethodInfo mAddBiome, mAddCondiment;

        public Track2AlphaBooks(ModContentPack mod)
        {
            try
            {
                var scT = AccessTools.TypeByName("AlphaBooks.StaticCollections");
                var biomeT = AccessTools.TypeByName("AlphaBooks.HediffComp_AddBiome");
                var condT = AccessTools.TypeByName("AlphaBooks.HediffComp_AddCondiment");
                if (scT == null) { Log.Warning(Track2SMF.Tag + "sarg.alphabooks: StaticCollections not found"); return; }

                fBiomes = AccessTools.Field(scT, "pawnsAndBiomes");
                fCondiments = AccessTools.Field(scT, "pawnsAndCondiments");
                mAddBiome = AccessTools.Method(scT, "AddPawnAndBiomeToList");
                mAddCondiment = AccessTools.Method(scT, "AddPawnAndCondimentToList");

                var me = typeof(Track2AlphaBooks);
                if (biomeT != null)
                {
                    fBiomeDef = AccessTools.Field(biomeT, "biomeDef");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(biomeT, "CompExposeData"), me, postfix: nameof(BiomeExposePost), label: "AlphaBooks AddBiome.CompExposeData");
                }
                if (condT != null)
                {
                    fCondimentDef = AccessTools.Field(condT, "condimentDef");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(condT, "CompExposeData"), me, postfix: nameof(CondimentExposePost), label: "AlphaBooks AddCondiment.CompExposeData");
                }
                Track2SMF.RegisterReset(ClearAll);
                Log.Message(Track2SMF.Tag + "sarg.alphabooks: pawnsAndBiomes & pawnsAndCondiments cleared on load + rebuilt on PostLoadInit");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "sarg.alphabooks init failed: " + e);
            }
        }

        private static void ClearAll()
        {
            Track2SMF.ClearFieldCollection(fBiomes);
            Track2SMF.ClearFieldCollection(fCondiments);
        }

        private static void BiomeExposePost(HediffComp __instance)
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.PostLoadInit) return;
            var pawn = __instance?.parent?.pawn;
            var biome = fBiomeDef?.GetValue(__instance) as BiomeDef;
            if (pawn != null && biome != null)
                mAddBiome?.Invoke(null, new object[] { pawn, biome });
        }

        private static void CondimentExposePost(HediffComp __instance)
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.PostLoadInit) return;
            var pawn = __instance?.parent?.pawn;
            var cond = fCondimentDef?.GetValue(__instance) as ThingDef;
            if (pawn != null && cond != null)
                mAddCondiment?.Invoke(null, new object[] { pawn, cond });
        }
    }

    // ===========================================================================================================
    // 8. chaotic.rvinterior (VehicleInteriorFramework.dll)
    //    - Deterministic tick-indexed ConnectedHaulableRefresh + cursor clear
    //    - Sync RemoteSeat_Building.UnloadPawn, CompLinkedFueld.ChargeGizmo, ConnectedEntityHolders.Choose
    // ===========================================================================================================
    [MpCompatFor("chaotic.rvinterior")]
    internal class Track2RvInterior
    {
        private static FieldInfo fCursors, fHandlers;
        private static MethodInfo mHasConnections, mAreConnected, mUnloadPawn;
        private static FieldInfo fClosureChosen, fClosureParent, fClosureCarrier, fClosureEntity, fClosureTransfer, fClosureSource;

        public Track2RvInterior(ModContentPack mod)
        {
            try
            {
                var me = typeof(Track2RvInterior);

                // 1) ConnectedHaulableRefresh deterministic scan + cursor reset
                var refreshT = AccessTools.TypeByName("VehicleInteriorFramework.ConnectedMaps.ConnectedHaulableRefresh");
                var graphT = AccessTools.TypeByName("VehicleInteriorFramework.ConnectedMaps.InteriorGraph");
                mHasConnections = graphT == null ? null : AccessTools.Method(graphT, "HasConnections", new[] { typeof(Map) });
                mAreConnected = graphT == null ? null : AccessTools.Method(graphT, "AreConnected", new[] { typeof(Map), typeof(Map) });
                if (refreshT != null)
                {
                    fCursors = AccessTools.Field(refreshT, "cursors");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(refreshT, "Postfix"), me, prefix: nameof(HaulableRefreshPre), label: "RVInterior ConnectedHaulableRefresh");
                    Track2SMF.RegisterReset(() => Track2SMF.ClearFieldCollection(fCursors));
                }

                // 2) RemoteSeat_Building.UnloadPawn UI sync (avoids unserializable VehicleRoleHandler)
                var seatT = AccessTools.TypeByName("RVwithPD.RemoteBox.RemoteSeat_Building");
                if (seatT != null)
                {
                    mUnloadPawn = AccessTools.DeclaredMethod(seatT, "UnloadPawn");
                    if (mUnloadPawn != null)
                    {
                        var vehicleT = mUnloadPawn.GetParameters()[0].ParameterType;
                        fHandlers = AccessTools.Field(vehicleT, "handlers");
                        Track2SMF.Patch(mUnloadPawn, me, prefix: nameof(UnloadPawnPre), prefixPriority: Priority.First, label: "RVInterior RemoteSeat_Building.UnloadPawn");
                        MP.RegisterSyncMethod(me, nameof(SyncedUnloadPawn));
                    }
                }

                // 3) CompLinkedFueld.ChargeGizmo toggleAction sync
                var fuelT = AccessTools.TypeByName("RVwithPD.CompLinkedFueld");
                if (fuelT != null)
                {
                    try
                    {
                        var toggleLam = MpMethodUtil.GetLambda(fuelT, "ChargeGizmo", MethodType.Normal, null, 1);
                        if (toggleLam != null && toggleLam.ReturnType == typeof(void))
                            MP.RegisterSyncMethod(toggleLam);
                        else
                            MpCompat.RegisterLambdaMethod(fuelT, "ChargeGizmo", 1);
                    }
                    catch (Exception e) { Log.Warning(Track2SMF.Tag + "RVInterior ChargeGizmo sync failed: " + e.Message); }
                }

                // 4) ConnectedEntityHolders.Choose FloatMenu action sync
                var holdersT = AccessTools.TypeByName("VehicleInteriorFramework.ConnectedMaps.ConnectedEntityHolders");
                bool syncedChoose = false;
                if (holdersT != null)
                {
                    foreach (var nt in holdersT.GetNestedTypes(AccessTools.all))
                    {
                        var chosenF = AccessTools.Field(nt, "chosen");
                        if (chosenF == null) continue;
                        var m = nt.GetMethods(AccessTools.allDeclared).FirstOrDefault(x => !x.IsStatic && x.ReturnType == typeof(void) && x.GetParameters().Length == 0 && x.Name.Contains("Choose"));
                        if (m == null) continue;
                        fClosureChosen = chosenF;
                        var parentF = nt.GetFields(AccessTools.all).FirstOrDefault(f => f.FieldType.IsNested && f.FieldType.DeclaringType == holdersT);
                        fClosureParent = parentF;
                        var outerT = parentF != null ? parentF.FieldType : nt;
                        fClosureCarrier = AccessTools.Field(outerT, "carrier");
                        fClosureEntity = AccessTools.Field(outerT, "entity");
                        fClosureTransfer = AccessTools.Field(outerT, "transferBetweenPlatforms");
                        fClosureSource = AccessTools.Field(outerT, "sourcePlatform");
                        if (fClosureEntity != null && Track2SMF.Patch(m, me, prefix: nameof(ChooseActionPre), prefixPriority: Priority.First, label: "RVInterior ConnectedEntityHolders.Choose lambda"))
                        {
                            MP.RegisterSyncMethod(me, nameof(SyncedChooseEntityHolder));
                            syncedChoose = true;
                            break;
                        }
                    }
                }

                Log.Message(Track2SMF.Tag + "chaotic.rvinterior: HaulableRefresh deterministic, UnloadPawn=" + (mUnloadPawn != null) + ", ChargeGizmo=" + (fuelT != null) + ", EntityHolders.Choose=" + syncedChoose);
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "chaotic.rvinterior init failed: " + e);
            }
        }

        private static bool HaulableRefreshPre(ListerHaulables __0, Map __1)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || __1 == null || mHasConnections == null) return false;
            if (!(bool)mHasConnections.Invoke(null, new object[] { __1 })) return false;

            var groups = __1.haulDestinationManager?.AllGroupsListForReading;
            if (groups == null || groups.Count == 0) return false;

            int total = 0;
            for (int g = 0; g < groups.Count; g++)
                total += groups[g].CellsList.Count;
            if (total <= 0) return false;

            long baseIdx = (long)Find.TickManager.TicksGame * 4L;
            int count = Math.Min(4, total);
            for (int i = 0; i < count; i++)
            {
                int rem = (int)((baseIdx + i) % total);
                for (int g = 0; g < groups.Count; g++)
                {
                    var cells = groups[g].CellsList;
                    if (rem < cells.Count)
                    {
                        __0.RecalcAllInCell(cells[rem]);
                        break;
                    }
                    rem -= cells.Count;
                }
            }
            return false;
        }

        private static bool UnloadPawnPre(Building __instance, object vehicle, object handler, Pawn pawn, bool notify, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true;
            var vehicleThing = vehicle as Thing;
            if (__instance == null || vehicleThing == null || handler == null || pawn == null || fHandlers == null) return true;
            var list = fHandlers.GetValue(vehicle) as IList;
            int idx = list == null ? -1 : list.IndexOf(handler);
            if (idx < 0) return true;
            SyncedUnloadPawn(__instance, vehicleThing, idx, pawn, notify);
            __result = true;
            return false;
        }

        private static void SyncedUnloadPawn(Building seat, Thing vehicle, int handlerIndex, Pawn pawn, bool notify)
        {
            if (seat == null || vehicle == null || pawn == null || mUnloadPawn == null || fHandlers == null) return;
            var list = fHandlers.GetValue(vehicle) as IList;
            if (list == null || handlerIndex < 0 || handlerIndex >= list.Count) return;
            mUnloadPawn.Invoke(seat, new object[] { vehicle, list[handlerIndex], pawn, notify });
        }

        private static bool ChooseActionPre(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var chosen = fClosureChosen?.GetValue(__instance) as Thing;
            var outer = fClosureParent != null ? fClosureParent.GetValue(__instance) : __instance;
            if (chosen == null || outer == null) return true;
            var carrier = fClosureCarrier?.GetValue(outer) as Pawn;
            var entity = fClosureEntity?.GetValue(outer) as Thing;
            bool transfer = fClosureTransfer != null && (bool)fClosureTransfer.GetValue(outer);
            var source = fClosureSource?.GetValue(outer) as Thing;
            if (entity == null) return true;
            SyncedChooseEntityHolder(carrier, entity, transfer, source, chosen);
            return false;
        }

        private static void SyncedChooseEntityHolder(Pawn carrier, Thing entity, bool transferBetweenPlatforms, Thing sourcePlatform, Thing chosen)
        {
            if (chosen == null || !chosen.Spawned || entity == null || entity.MapHeld == null || chosen.Map == null) return;
            if (mAreConnected != null && !(bool)mAreConnected.Invoke(null, new object[] { entity.MapHeld, chosen.Map })) return;

            var holder = chosen.TryGetComp<CompEntityHolder>();
            Pawn reservedBy = null;
            if (holder == null || !holder.Available || StudyUtility.AlreadyReserved(chosen, out reservedBy)) return;
            if (carrier != null && !carrier.CanReserveAndReach(chosen, PathEndMode.Touch, Danger.Deadly)) return;

            var targetComp = entity.TryGetComp<CompHoldingPlatformTarget>();
            if (targetComp == null) return;
            targetComp.targetHolder = chosen;
            if (carrier != null)
            {
                Job job = transferBetweenPlatforms
                    ? JobMaker.MakeJob(JobDefOf.TransferBetweenEntityHolders, sourcePlatform, chosen, entity)
                    : JobMaker.MakeJob(JobDefOf.CarryToEntityHolder, chosen, entity);
                job.count = 1;
                carrier.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
            }
            if (!ContainmentUtility.SafelyContains(chosen, entity))
                Messages.Message("MessageTargetBelowMinimumContainmentStrength".Translate(chosen.Label, entity.Label), MessageTypeDefOf.ThreatSmall, true);
        }
    }

    // ===========================================================================================================
    // 9. pb3n.simplewarrants (SimpleWarrants.dll) — Clear lastFactionThreats + deterministic fallback + Fulfill sync
    // ===========================================================================================================
    [MpCompatFor("pb3n.simplewarrants")]
    internal class Track2SimpleWarrants
    {
        private static FieldInfo fLastThreats;

        public Track2SimpleWarrants(ModContentPack mod)
        {
            try
            {
                var patchT = AccessTools.TypeByName("SimpleWarrants.GenHostility_AnyHostileActiveThreatTo_Patch");
                if (patchT != null)
                {
                    fLastThreats = AccessTools.Field(patchT, "lastFactionThreats");
                    Track2SMF.RegisterReset(() => Track2SMF.ClearFieldCollection(fLastThreats));
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(patchT, "GetLastHostileFactionFromMap"),
                        typeof(Track2SimpleWarrants),
                        prefix: nameof(GetLastHostilePre),
                        label: "SimpleWarrants GetLastHostileFactionFromMap");
                }

                var reqT = AccessTools.TypeByName("SimpleWarrants.WarrantRequestComp");
                var fulfillM = reqT == null ? null : AccessTools.DeclaredMethod(reqT, "Fulfill", new[] { typeof(Caravan) });
                bool synced = false;
                if (fulfillM != null)
                {
                    MP.RegisterSyncMethod(fulfillM);
                    synced = true;
                }
                Log.Message(Track2SMF.Tag + "pb3n.simplewarrants: lastFactionThreats cleared/deterministic, WarrantRequestComp.Fulfill synced=" + synced);
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "pb3n.simplewarrants init failed: " + e);
            }
        }

        private static bool GetLastHostilePre(Map map, ref Faction __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (map == null) { __result = null; return false; }

            var player = PlayerFactionForTick.ForMap(map);
            Faction best = null;
            var spawned = map.mapPawns?.AllPawnsSpawned;
            if (spawned != null)
            {
                for (int i = 0; i < spawned.Count; i++)
                {
                    var p = spawned[i];
                    var f = p?.Faction;
                    if (p == null || p.Dead || f == null || !f.def.humanlikeFaction || !f.HostileTo(player)) continue;
                    if (best == null || f.loadID < best.loadID) best = f;
                }
            }
            if (best != null) { __result = best; return false; }

            var pf = map.ParentFaction;
            __result = (pf != null && pf.def.humanlikeFaction && pf.HostileTo(player)) ? pf : null;
            return false;
        }
    }

    // ===========================================================================================================
    // 10. toxicbuckle565.imperialknightsoftherim (LocalImperialKnights.dll) — Clear all 13 unsaved static sim dicts
    // ===========================================================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    internal class Track2ImperialKnights
    {
        private static readonly (string typeName, string fieldName)[] Targets =
        {
            ("LIK.KnightLanding", "until"),
            ("LIK.KnightLanding", "savedAuto"),
            ("LIK.Patch_KnightExplosiveOnce", "exploded"),
            ("LIK.KnightFacing", "lastTurn"),
            ("LIK.KnightRam", "goal"),
            ("LIK.KnightRam", "watch"),
            ("LIK.KnightRam", "nextRam"),
            ("LIK.KnightRam", "breachUntil"),
            ("LIK.MapComponent_KnightSeek", "SeekOrders"),
            ("LIK.MapComponent_KnightSeek", "Arrived"),
            ("LIK.MapComponent_KnightSeek", "peakKnights"),
            ("LIK.MapComponent_KnightSeek", "retreatRoll"),
            ("LIK.Projectile_KnightShell", "lastStreamShot")
        };

        private static readonly List<FieldInfo> Fields = new List<FieldInfo>();

        public Track2ImperialKnights(ModContentPack mod)
        {
            try
            {
                foreach (var (tn, fn) in Targets)
                {
                    var f = AccessTools.Field(tn + ":" + fn);
                    if (f != null) Fields.Add(f);
                    else Log.Warning(Track2SMF.Tag + "ImperialKnights: missing field " + tn + "." + fn);
                }
                Track2SMF.RegisterReset(ClearAll);
                Log.Message(Track2SMF.Tag + "toxicbuckle565.imperialknightsoftherim: " + Fields.Count + "/" + Targets.Length + " unsaved static sim dicts registered for load clear");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "toxicbuckle565.imperialknightsoftherim init failed: " + e);
            }
        }

        private static void ClearAll()
        {
            for (int i = 0; i < Fields.Count; i++)
                Track2SMF.ClearFieldCollection(Fields[i]);
        }
    }

    // ===========================================================================================================
    // 11a. nightmare.dbhhotspringcompatibility (DBH_Hotspring_Compatibility.dll)
    // ===========================================================================================================
    [MpCompatFor("nightmare.dbhhotspringcompatibility")]
    internal class Track2DbhHotspring
    {
        private static FieldInfo fBathing, fIgnoreApparel;
        private static Type extHygieneType;

        public Track2DbhHotspring(ModContentPack mod)
        {
            try
            {
                fBathing = AccessTools.Field("DBH_Hotspring_Compatibility.Patch_Pawn:bathingPawnsWithBaths");
                fIgnoreApparel = AccessTools.Field("DBH_Hotspring_Compatibility.Patch_PawnRenderer:pawnsToIgnoreApparelDrawing");
                extHygieneType = AccessTools.TypeByName("DBH_Hotspring_Compatibility.ThingDefExtension_HygieneProvider");

                Track2SMF.RegisterReset(ClearAll);
                Track2SMF.RegisterFinalize(RebuildBathers);
                Log.Message(Track2SMF.Tag + "nightmare.dbhhotspringcompatibility: bathingPawnsWithBaths clear + FinalizeInit rebuild active");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "nightmare.dbhhotspringcompatibility init failed: " + e);
            }
        }

        private static void ClearAll()
        {
            Track2SMF.ClearFieldCollection(fBathing);
            Track2SMF.ClearFieldCollection(fIgnoreApparel);
        }

        private static void RebuildBathers()
        {
            if (fBathing == null || Find.Maps == null) return;
            var dict = fBathing.GetValue(null) as Dictionary<Pawn, Thing>;
            if (dict == null) return;
            dict.Clear();
            foreach (var map in Find.Maps)
            {
                var pawns = map?.mapPawns?.AllPawnsSpawned;
                if (pawns == null) continue;
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    var driver = p?.jobs?.curDriver;
                    if (driver == null) continue;
                    var dn = driver.GetType().Name;
                    if (dn != "JobDriver_bathHotSpring" && dn != "JobDriver_bathSmallHotSpring" && dn != "JobDriver_bathStandaloneHotSpring" && dn != "JobDriver_SitInBuilding")
                        continue;
                    var bath = p.jobs.curJob?.targetA.Thing;
                    if (bath?.def?.modExtensions == null || extHygieneType == null) continue;
                    bool hasExt = false;
                    for (int e = 0; e < bath.def.modExtensions.Count; e++)
                        if (extHygieneType.IsInstanceOfType(bath.def.modExtensions[e])) { hasExt = true; break; }
                    if (!hasExt) continue;
                    dict[p] = bath;
                }
            }
        }
    }

    // ===========================================================================================================
    // 11b. mlie.pawnsusefireextinguishers (FireExtinguisher.dll)
    // ===========================================================================================================
    [MpCompatFor("mlie.pawnsusefireextinguishers")]
    internal class Track2FireExtinguishers
    {
        private static FieldInfo fPrevWeapons, fLastCheck;

        public Track2FireExtinguishers(ModContentPack mod)
        {
            try
            {
                fPrevWeapons = AccessTools.Field("FireExtinguisher.InventoryUtils:PreviousWeapons");
                fLastCheck = AccessTools.Field("FireExtinguisher.CastUtils:LastCheck");
                Track2SMF.RegisterReset(() =>
                {
                    Track2SMF.ClearFieldCollection(fPrevWeapons);
                    Track2SMF.ClearFieldCollection(fLastCheck);
                });
                Log.Message(Track2SMF.Tag + "mlie.pawnsusefireextinguishers: PreviousWeapons & LastCheck registered for load clear");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "mlie.pawnsusefireextinguishers init failed: " + e);
            }
        }
    }

    // ===========================================================================================================
    // 11c. cn.morereasonablemortars (MoreReasonableMortars.dll)
    // ===========================================================================================================
    [MpCompatFor("cn.morereasonablemortars")]
    internal class Track2MoreReasonableMortars
    {
        private static FieldInfo fLastTargets;

        public Track2MoreReasonableMortars(ModContentPack mod)
        {
            try
            {
                fLastTargets = AccessTools.Field("MoreReasonableMortars.HarmonyPatches:lastTargets");
                Track2SMF.RegisterReset(() => Track2SMF.ClearFieldCollection(fLastTargets));
                Log.Message(Track2SMF.Tag + "cn.morereasonablemortars: lastTargets registered for load clear");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "cn.morereasonablemortars init failed: " + e);
            }
        }
    }

    // ===========================================================================================================
    // 11d. sarg.alpharandom (AlphaRandom.dll) — Preserve nextChange on load + scribe tickCounter
    // ===========================================================================================================
    [MpCompatFor("sarg.alpharandom")]
    internal class Track2AlphaRandom
    {
        private static FieldInfo fNextChange, fTickCounter;

        public Track2AlphaRandom(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("AlphaRandom.InertFateManipulator");
                if (t == null) { Log.Warning(Track2SMF.Tag + "sarg.alpharandom: InertFateManipulator not found"); return; }

                fNextChange = AccessTools.Field(t, "nextChange");
                fTickCounter = AccessTools.Field(t, "tickCounter");
                var me = typeof(Track2AlphaRandom);
                Track2SMF.Patch(AccessTools.DeclaredMethod(t, "SpawnSetup"), me, prefix: nameof(SpawnPre), finalizer: nameof(SpawnFin), label: "AlphaRandom InertFateManipulator.SpawnSetup");
                Track2SMF.Patch(AccessTools.DeclaredMethod(t, "ExposeData"), me, postfix: nameof(ExposePost), label: "AlphaRandom InertFateManipulator.ExposeData");
                Log.Message(Track2SMF.Tag + "sarg.alpharandom: InertFateManipulator nextChange preservation + tickCounter scribe active");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "sarg.alpharandom init failed: " + e);
            }
        }

        private struct SpawnState { public bool active; public int savedNext; }

        private static void SpawnPre(object __instance, bool respawningAfterLoad, out SpawnState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !respawningAfterLoad || fNextChange == null) return;
            __state.active = true;
            __state.savedNext = (int)fNextChange.GetValue(__instance);
            Rand.PushState();
        }

        private static void SpawnFin(object __instance, SpawnState __state)
        {
            if (!__state.active) return;
            Rand.PopState();
            fNextChange?.SetValue(__instance, __state.savedNext);
        }

        private static void ExposePost(object __instance)
        {
            if (!MP.IsInMultiplayer || fTickCounter == null) return;
            int tc = (int)fTickCounter.GetValue(__instance);
            Scribe_Values.Look(ref tc, "mp_tickCounter", 0);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fTickCounter.SetValue(__instance, tc);
        }
    }

    // ===========================================================================================================
    // 11e. sarg.alphaimplants (AlphaImplants.dll) — Clear/rebuild pawn_and_jobgivers + PushPopRand on shambler VFX
    // ===========================================================================================================
    [MpCompatFor("sarg.alphaimplants")]
    internal class Track2AlphaImplants
    {
        private static FieldInfo fPawnJobs, fJobToAdd;
        private static MethodInfo mAddJobgiver;
        private static Type addJobCompType;

        public Track2AlphaImplants(ModContentPack mod)
        {
            try
            {
                var scT = AccessTools.TypeByName("AlphaImplants.StaticCollectionsClass");
                addJobCompType = AccessTools.TypeByName("AlphaImplants.HediffComp_AddJob");
                var addJobPropsT = AccessTools.TypeByName("AlphaImplants.HediffCompProperties_AddJob");
                var shamblerT = AccessTools.TypeByName("AlphaImplants.HediffComp_PseudoShambler");

                if (scT != null)
                {
                    fPawnJobs = AccessTools.Field(scT, "pawn_and_jobgivers");
                    mAddJobgiver = AccessTools.Method(scT, "AddPawnAndJobgiver");
                }
                if (addJobPropsT != null)
                    fJobToAdd = AccessTools.Field(addJobPropsT, "jobToAdd");

                bool okShambler = shamblerT != null && Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(shamblerT, "CompPostTick"), "AlphaImplants PseudoShambler.CompPostTick");

                Track2SMF.RegisterReset(() => Track2SMF.ClearFieldCollection(fPawnJobs));
                Track2SMF.RegisterFinalize(RebuildJobgivers);
                Log.Message(Track2SMF.Tag + "sarg.alphaimplants: pawn_and_jobgivers clear + FinalizeInit rebuild, PseudoShambler Rand=" + okShambler);
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "sarg.alphaimplants init failed: " + e);
            }
        }

        private static void RebuildJobgivers()
        {
            if (addJobCompType == null || fJobToAdd == null || mAddJobgiver == null) return;
            Track2SMF.ClearFieldCollection(fPawnJobs);
            var pawns = PawnsFinder.AllMapsAndWorld_Alive;
            if (pawns == null) return;
            foreach (var p in pawns)
            {
                var hediffs = p?.health?.hediffSet?.hediffs;
                if (hediffs == null) continue;
                for (int h = 0; h < hediffs.Count; h++)
                {
                    if (!(hediffs[h] is HediffWithComps hwc) || hwc.comps == null) continue;
                    for (int c = 0; c < hwc.comps.Count; c++)
                    {
                        var comp = hwc.comps[c];
                        if (!addJobCompType.IsInstanceOfType(comp)) continue;
                        var jobName = fJobToAdd.GetValue(comp.props) as string;
                        if (!string.IsNullOrEmpty(jobName))
                            mAddJobgiver.Invoke(null, new object[] { p, jobName });
                    }
                }
            }
        }
    }

    // ===========================================================================================================
    // 11f. lee4733.tyranid (CompBossleaperAmbush.dll + TyranidBossSave.dll)
    // ===========================================================================================================
    [MpCompatFor("lee4733.tyranid")]
    internal class Track2Tyranid
    {
        private static FieldInfo fBlockedCache, fCampaignId;
        private static MethodInfo mBlockedRemove, mIllusionClear, mSoulClear, mBladeClear;
        private static FieldInfo fMimicVisual, fMimicMap, fMimicSpeed;
        private static MethodInfo mAcceptGod, mAckGaze;
        private static Type chaosGodEnum;

        public Track2Tyranid(ModContentPack mod)
        {
            try
            {
                var me = typeof(Track2Tyranid);

                // Part A: CompBossleaperAmbush.dll
                var jgT = AccessTools.TypeByName("Tyranid_Stealth.JobGiver_BossleaperShadowTarget");
                if (jgT != null)
                {
                    fBlockedCache = AccessTools.Field(jgT, "BlockedApproachCache");
                    if (fBlockedCache != null)
                        mBlockedRemove = AccessTools.Method(fBlockedCache.FieldType, "Remove", new[] { typeof(Pawn) });
                    Track2SMF.Patch(AccessTools.DeclaredMethod(jgT, "TryFindBlockedApproachCell"), me, prefix: nameof(BypassBlockedCachePre), label: "Tyranid TryFindBlockedApproachCell");
                }

                var illT = AccessTools.TypeByName("Tyranid_Stealth.DeathleaperIllusionRuntime");
                var soulT = AccessTools.TypeByName("Tyranid_Stealth.DeathleaperSoulRuntime");
                var mimicT = AccessTools.TypeByName("Tyranid_Stealth.DeathleaperMimicRuntime");
                var bladeT = AccessTools.TypeByName("Tyranid_Stealth.DeathleaperBladeDanceRuntime");
                mIllusionClear = illT == null ? null : AccessTools.Method(illT, "Clear");
                mSoulClear = soulT == null ? null : AccessTools.Method(soulT, "Clear");
                mBladeClear = bladeT == null ? null : AccessTools.Method(bladeT, "Clear");
                if (mimicT != null)
                {
                    fMimicVisual = AccessTools.Field(mimicT, "visualControllers");
                    fMimicMap = AccessTools.Field(mimicT, "mapControllers");
                    fMimicSpeed = AccessTools.Field(mimicT, "failureSpeedBoostControllers");
                }
                Track2SMF.RegisterReset(ClearBossleaperCaches);

                // Part B: TyranidBossSave.dll
                var bossCompT = AccessTools.TypeByName("TyranidChaosBoss.GameComponent_TyranidChaosBoss");
                if (bossCompT != null)
                {
                    fCampaignId = AccessTools.Field(bossCompT, "campaignId");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(bossCompT, "EnsureCampaignId"), me, prefix: nameof(EnsureCampaignIdPre), label: "Tyranid EnsureCampaignId");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(bossCompT, "SyncFromExternal"), me, prefix: nameof(SkipInMpPre), label: "Tyranid SyncFromExternal");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(bossCompT, "GameComponentTick"), me, prefix: nameof(BossTickPre), finalizer: nameof(BossTickFin), label: "Tyranid GameComponentTick");

                    // Patch iterator MoveNext on EligiblePawns & AllPlayerPawnsAliveOrDead for Thing.Faction == Faction.OfPlayer
                    foreach (var nt in bossCompT.GetNestedTypes(AccessTools.all))
                    {
                        if (!nt.Name.Contains("EligiblePawns") && !nt.Name.Contains("AllPlayerPawnsAliveOrDead")) continue;
                        var moveNext = AccessTools.DeclaredMethod(nt, "MoveNext");
                        if (moveNext != null)
                            Track2SMF.Patch(moveNext, me, transpiler: nameof(TranspileThingOfPlayer), label: "Tyranid " + nt.Name + ".MoveNext");
                    }
                }

                var utilT = AccessTools.TypeByName("TyranidChaosBoss.TyranidChaosUtility");
                chaosGodEnum = AccessTools.TypeByName("TyranidChaosBoss.ChaosGod");
                if (utilT != null && chaosGodEnum != null)
                {
                    mAcceptGod = AccessTools.DeclaredMethod(utilT, "AcceptGod", new[] { chaosGodEnum });
                    if (mAcceptGod != null)
                    {
                        Track2SMF.Patch(mAcceptGod, me, prefix: nameof(AcceptGodPre), prefixPriority: Priority.First, label: "Tyranid AcceptGod");
                        MP.RegisterSyncMethod(me, nameof(SyncedAcceptGod));
                    }
                }

                var flowT = AccessTools.TypeByName("TyranidChaosBoss.TyranidChaosSaveFlow");
                if (flowT != null)
                {
                    mAckGaze = AccessTools.DeclaredMethod(flowT, "OnGazeLetterAcknowledged", new[] { typeof(string) });
                    if (mAckGaze != null)
                    {
                        Track2SMF.Patch(mAckGaze, me, prefix: nameof(AckGazePre), prefixPriority: Priority.First, label: "Tyranid OnGazeLetterAcknowledged");
                        MP.RegisterSyncMethod(me, nameof(SyncedAckGaze));
                    }
                }

                Log.Message(Track2SMF.Tag + "lee4733.tyranid: Bossleaper caches cleared/bypassed + TyranidBossSave deterministic ID, no external XML, UI synced, multifaction tick safe");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "lee4733.tyranid init failed: " + e);
            }
        }

        private static void ClearBossleaperCaches()
        {
            Track2SMF.ClearFieldCollection(fBlockedCache);
            try { mIllusionClear?.Invoke(null, null); } catch { }
            try { mSoulClear?.Invoke(null, null); } catch { }
            try { mBladeClear?.Invoke(null, null); } catch { }
            Track2SMF.ClearFieldCollection(fMimicVisual);
            Track2SMF.ClearFieldCollection(fMimicMap);
            Track2SMF.ClearFieldCollection(fMimicSpeed);
        }

        private static void BypassBlockedCachePre(Pawn pawn)
        {
            if (!MP.IsInMultiplayer || pawn == null || fBlockedCache == null || mBlockedRemove == null) return;
            var cache = fBlockedCache.GetValue(null);
            if (cache != null) mBlockedRemove.Invoke(cache, new object[] { pawn });
        }

        private static bool EnsureCampaignIdPre(object __instance)
        {
            if (!MP.IsInMultiplayer || fCampaignId == null) return true;
            var cur = fCampaignId.GetValue(__instance) as string;
            if (string.IsNullOrEmpty(cur))
            {
                int seed = Find.World?.info?.Seed ?? 0;
                fCampaignId.SetValue(__instance, "mp_" + seed.ToString("x8"));
            }
            return false;
        }

        private static bool SkipInMpPre() => !MP.IsInMultiplayer;

        private static bool AcceptGodPre(object god)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true;
            SyncedAcceptGod(Convert.ToInt32(god));
            return false;
        }

        private static void SyncedAcceptGod(int godInt)
        {
            if (mAcceptGod == null || chaosGodEnum == null) return;
            mAcceptGod.Invoke(null, new object[] { Enum.ToObject(chaosGodEnum, godInt) });
        }

        private static bool AckGazePre(string sessionId)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true;
            SyncedAckGaze(sessionId ?? "");
            return false;
        }

        private static void SyncedAckGaze(string sessionId)
        {
            mAckGaze?.Invoke(null, new object[] { sessionId });
        }

        private static void BossTickPre(out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp()) return;
            var f = FullCust3.LowestRealPlayer();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void BossTickFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }

        private static IEnumerable<CodeInstruction> TranspileThingOfPlayer(IEnumerable<CodeInstruction> instr)
            => Track2SMF.TranspileResolveAfterGetter(instr, FullCust3.ThingFactionGetter, out _);
    }

    // ===========================================================================================================
    // 12a. oskarpotocki.vfe.empire (VFEEmpire.dll) — Multifaction & Hierarchy fixes (B1, B2, B3)
    // ===========================================================================================================
    [MpCompatFor("oskarpotocki.vfe.empire")]
    internal class Track2VfeEmpire
    {
        private static FieldInfo fCheckTick, fColonistsWithTitle, fTitheLord, fAscensionStellarch;
        private static PropertyInfo pDeserter;
        private static MethodInfo mIsColonistWithTitle, mNotifyColonistsChanged, mRefreshPawns;
        private static object removeOnlyHandling;
        // FIELD1s (10 Dec 2026 VFEEmpire): all null on older builds, which have none of these members.
        private static FieldInfo fReleasedFormerNobles, fGenerationQueue;
        private static MethodInfo mInitializeHierarchy;
        private const string GenerationQueueKey = "mp_generationQueue";
        private static bool hierarchyUpgradeLogged;
        private static readonly Dictionary<int, List<Pawn>> titledByFaction = new Dictionary<int, List<Pawn>>();
        private static readonly List<Pawn> EmptyPawns = new List<Pawn>(0);
        [ThreadStatic] private static bool inEmpireTickLoop;
        [ThreadStatic] private static bool inHierarchyRefresh;
        [ThreadStatic] private static bool inRebuildTitled;

        public Track2VfeEmpire(ModContentPack mod)
        {
            try
            {
                var me = typeof(Track2VfeEmpire);
                Track2SMF.RegisterReset(() => { titledByFaction.Clear(); hierarchyUpgradeLogged = false; });

                // 1) GameComponent_Empire.GameComponentTick + EmpireUtility per-faction titled list (B2)
                var gcT = AccessTools.TypeByName("VFEEmpire.GameComponent_Empire");
                if (gcT != null)
                {
                    fCheckTick = AccessTools.Field(gcT, "checkTick");
                    pDeserter = AccessTools.Property(gcT, "Deserter");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(gcT, "GameComponentTick"), me, prefix: nameof(EmpireTickPre), label: "VFEEmpire GameComponent_Empire.GameComponentTick");
                }
                var utilT = AccessTools.TypeByName("VFEEmpire.EmpireUtility");
                if (utilT != null)
                {
                    fColonistsWithTitle = AccessTools.Field(utilT, "colonistsWithTitle");
                    mIsColonistWithTitle = AccessTools.DeclaredMethod(utilT, "IsColonistWithTitle");
                    mNotifyColonistsChanged = AccessTools.DeclaredMethod(utilT, "Notify_ColonistsChanged");
                    Track2SMF.Patch(mNotifyColonistsChanged, me, prefix: nameof(NotifyColonistsPre), label: "VFEEmpire EmpireUtility.Notify_ColonistsChanged");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(utilT, "Notify_TitlesChanged"), me, postfix: nameof(NotifyTitlesChangedPost), label: "VFEEmpire EmpireUtility.Notify_TitlesChanged");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(utilT, "AllColonistsWithTitle"), me, prefix: nameof(AllColonistsWithTitlePre), label: "VFEEmpire EmpireUtility.AllColonistsWithTitle");
                }

                // 2) WorldComponent_Hierarchy.ShouldRemoveFromTitleHolders Prefix (B1/F5) + RefreshPawns union scope (B2)
                var hierT = AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy");
                if (hierT != null)
                {
                    var handlingEnumT = AccessTools.Inner(hierT, "PawnRemovalHandling");
                    if (handlingEnumT != null && handlingEnumT.IsEnum)
                    {
                        removeOnlyHandling = Enum.IsDefined(handlingEnumT, "RemoveOnly")
                            ? Enum.Parse(handlingEnumT, "RemoveOnly")
                            : Enum.ToObject(handlingEnumT, 1);
                    }
                    Track2SMF.Patch(AccessTools.DeclaredMethod(hierT, "ShouldRemoveFromTitleHolders"), me, prefix: nameof(ShouldRemoveTitleHolderPre), label: "VFEEmpire ShouldRemoveFromTitleHolders");

                    mRefreshPawns = AccessTools.DeclaredMethod(hierT, "RefreshPawns", new[] { typeof(bool) });
                    Track2SMF.Patch(mRefreshPawns, me, prefix: nameof(RefreshPawnsPre), finalizer: nameof(RefreshPawnsFin), label: "VFEEmpire WorldComponent_Hierarchy.RefreshPawns");

                    // 2a) FIELD1s: 10 Dec 2026 WorldComponent_Hierarchy (WorldComponent_Hierarchy.cs:34, :71-113, :185-208, :352-365, :417-423).
                    // Every target is optional: an older VFEEmpire has none of them and gets no patch and no warning.
                    int hierarchy10Dec = 0;
                    fReleasedFormerNobles = AccessTools.DeclaredField(hierT, "releasedFormerNobles");
                    mInitializeHierarchy = AccessTools.DeclaredMethod(hierT, "InitializeHierarchy", Type.EmptyTypes);
                    var hierFinalizeInit = AccessTools.DeclaredMethod(hierT, "FinalizeInit", new[] { typeof(bool) });
                    var hierTick = AccessTools.DeclaredMethod(hierT, "WorldComponentTick", Type.EmptyTypes);
                    if (fReleasedFormerNobles != null && fReleasedFormerNobles.FieldType == typeof(bool) && !fReleasedFormerNobles.IsStatic
                        && mInitializeHierarchy != null && !mInitializeHierarchy.IsStatic
                        && mNotifyColonistsChanged != null && hierFinalizeInit != null && hierTick != null)
                    {
                        // (a) no hierarchy work from LongEventHandler.ExecuteWhenFinished on a load, (b) the one-time upgrade runs in the world tick
                        if (Track2SMF.Patch(hierFinalizeInit, me, prefix: nameof(HierarchyFinalizeInitPre), label: "VFEEmpire WorldComponent_Hierarchy.FinalizeInit")) hierarchy10Dec++;
                        if (Track2SMF.Patch(hierTick, me, prefix: nameof(HierarchyTickPre), label: "VFEEmpire WorldComponent_Hierarchy.WorldComponentTick")) hierarchy10Dec++;
                    }
                    else
                    {
                        fReleasedFormerNobles = null;
                        mInitializeHierarchy = null;
                    }

                    // (c) generationQueue is not saved by the mod: host and joiner must hold the same queue after a join point
                    fGenerationQueue = AccessTools.DeclaredField(hierT, "generationQueue");
                    var hierExposeData = AccessTools.DeclaredMethod(hierT, "ExposeData", Type.EmptyTypes);
                    if (fGenerationQueue != null && fGenerationQueue.FieldType == typeof(List<RoyalTitleDef>) && !fGenerationQueue.IsStatic && hierExposeData != null)
                    {
                        if (Track2SMF.Patch(hierExposeData, me, postfix: nameof(HierarchyExposeDataPost), label: "VFEEmpire WorldComponent_Hierarchy.ExposeData")) hierarchy10Dec++;
                    }
                    else
                    {
                        fGenerationQueue = null;
                    }

                    // (d) CompareSortKeys compares names with StringComparison.CurrentCulture: the TitleHolders order depends on the PC's locale
                    var compareSortKeys = AccessTools.DeclaredMethod(hierT, "CompareSortKeys");
                    if (compareSortKeys != null
                        && Track2SMF.Patch(compareSortKeys, me, transpiler: nameof(TranspileCompareSortKeys), label: "VFEEmpire WorldComponent_Hierarchy.CompareSortKeys"))
                        hierarchy10Dec++;

                    if (hierarchy10Dec > 0)
                        Log.Message(Track2SMF.Tag + $"oskarpotocki.vfe.empire: 10 Dec hierarchy determinism patches active ({hierarchy10Dec}/4: load init, tick upgrade, generationQueue save, ordinal sort)");
                }

                // 2a-ii) FIELD1s (10 Dec 2026 VFEEmpire): GameComponent_Honors.ExposeData calls RemoveInvalidHonors during Saving
                // (GameComponent_Honors.cs:56-59), mutating honors/pawn.Name on the saving PC only (non-reload manual save / autosave).
                // FinalizeInit already runs RemoveInvalidHonors on load on every peer.
                var honorsGcT = AccessTools.TypeByName("VFEEmpire.GameComponent_Honors");
                var removeInvalidHonorsM = honorsGcT == null ? null : AccessTools.DeclaredMethod(honorsGcT, "RemoveInvalidHonors");
                if (removeInvalidHonorsM != null)
                {
                    Track2SMF.Patch(removeInvalidHonorsM, me, prefix: nameof(HonorsRemoveInvalidPre), label: "VFEEmpire GameComponent_Honors.RemoveInvalidHonors");
                }

                // 2b) RoyaltyTabWorker_Hierarchy.Notify_Open Transpiler (B3/F4): skip UI-only world mutation in MP
                var tabHierT = AccessTools.TypeByName("VFEEmpire.RoyaltyTabWorker_Hierarchy");
                if (tabHierT != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tabHierT, "Notify_Open"), me, transpiler: nameof(TranspileHierarchyNotifyOpen), label: "VFEEmpire RoyaltyTabWorker_Hierarchy.Notify_Open");

                // 3) TitheWorker.Deliver (pushes info.Lord.Faction so DeliverInt's IsPlayerHome succeeds)
                var titheWorkerT = AccessTools.TypeByName("VFEEmpire.TitheWorker");
                var titheInfoT = AccessTools.TypeByName("VFEEmpire.TitheInfo");
                if (titheWorkerT != null && titheInfoT != null)
                {
                    fTitheLord = AccessTools.Field(titheInfoT, "Lord");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(titheWorkerT, "Deliver"), me, prefix: nameof(TitheDeliverPre), finalizer: nameof(TitheDeliverFin), label: "VFEEmpire TitheWorker.Deliver");
                }

                // 4) QuestPart_Ascension.Notify_QuestSignalReceived + nested <>c lambda
                var ascT = AccessTools.TypeByName("VFEEmpire.QuestPart_Ascension");
                if (ascT != null)
                {
                    fAscensionStellarch = AccessTools.Field(ascT, "stellarch");
                    var notifyM = AccessTools.DeclaredMethod(ascT, "Notify_QuestSignalReceived");
                    Track2SMF.Patch(notifyM, me, prefix: nameof(AscensionPre), transpiler: nameof(TranspileThingOfPlayer), finalizer: nameof(AscensionFin), label: "VFEEmpire QuestPart_Ascension.Notify_QuestSignalReceived");
                    foreach (var nt in ascT.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in nt.GetMethods(AccessTools.allDeclared))
                        {
                            if (!PatchProcessor.GetCurrentInstructions(m).Any(ci => ci.Calls(FullCust3.OfPlayerGetter))) continue;
                            Track2SMF.Patch(m, me, transpiler: nameof(TranspileThingOfPlayer), label: "VFEEmpire QuestPart_Ascension lambda " + m.Name);
                        }
                    }
                }

                Log.Message(Track2SMF.Tag + "oskarpotocki.vfe.empire: GameComponent_Empire, per-faction titled list, Hierarchy (B1/B2/B3), TitheWorker, QuestPart_Ascension fixes active");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "oskarpotocki.vfe.empire init failed: " + e);
            }
        }

        private static bool EmpireTickPre(GameComponent __instance)
        {
            if (inEmpireTickLoop || !Track2SMF.IsMultifactionMp() || fCheckTick == null || pDeserter == null) return true;
            int checkTick = (int)fCheckTick.GetValue(__instance);
            if (Find.TickManager.TicksGame <= checkTick || pDeserter.GetValue(__instance) == null) return true;

            var factions = Track2SMF.RealPlayerFactions();
            if (factions.Count == 0) return true;

            // Refresh titled-colonist caches once before the per-faction loop so Notify_ColonistsChanged inside the loop is O(1) no-op.
            RebuildTitledLists();

            inEmpireTickLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    fCheckTick.SetValue(__instance, checkTick);
                    FullCust3.Push(null, factions[i]);
                    try { __instance.GameComponentTick(); }
                    finally { FullCust3.Pop(null); }
                }
            }
            finally { inEmpireTickLoop = false; }
            return false;
        }

        private static bool RebuildTitledLists()
        {
            if (inRebuildTitled || fColonistsWithTitle == null || mIsColonistWithTitle == null || Find.FactionManager == null)
                return false;
            var col = fColonistsWithTitle.GetValue(null) as List<Pawn>;
            if (col == null) return false;

            inRebuildTitled = true;
            try
            {
                col.Clear();
                titledByFaction.Clear();

                var factions = Track2SMF.RealPlayerFactions();
                for (int f = 0; f < factions.Count; f++)
                {
                    var fac = factions[f];
                    List<Pawn> facList = null;
                    FullCust3.Push(null, fac);
                    try
                    {
                        var list = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists;
                        for (int i = 0; i < list.Count; i++)
                        {
                            var p = list[i];
                            if (p != null && (bool)mIsColonistWithTitle.Invoke(null, new object[] { p }))
                            {
                                col.Add(p);
                                (facList ??= new List<Pawn>()).Add(p);
                            }
                        }
                    }
                    finally { FullCust3.Pop(null); }

                    if (facList != null)
                        titledByFaction[fac.loadID] = facList;
                }
                return true;
            }
            finally { inRebuildTitled = false; }
        }

        private static bool NotifyColonistsPre()
        {
            if (!Track2SMF.IsMultifactionMp()) return true;
            if (inEmpireTickLoop) return false;
            return !RebuildTitledLists();
        }

        private static void NotifyTitlesChangedPost()
        {
            if (!Track2SMF.IsMultifactionMp() || Scribe.mode != LoadSaveMode.Inactive) return;
            RebuildTitledLists();
        }

        private static bool AllColonistsWithTitlePre(ref IEnumerable<Pawn> __result)
        {
            if (!Track2SMF.IsMultifactionMp() || inHierarchyRefresh) return true;
            var cur = Faction.OfPlayerSilentFail;
            if (!Track2SMF.IsRealPlayerFaction(cur)) return true;
            __result = titledByFaction.TryGetValue(cur.loadID, out var list) ? (IEnumerable<Pawn>)list : EmptyPawns;
            return false;
        }

        private static void RefreshPawnsPre(out bool __state)
        {
            __state = inHierarchyRefresh;
            inHierarchyRefresh = true;
        }

        private static void RefreshPawnsFin(bool __state)
        {
            inHierarchyRefresh = __state;
        }

        // FIELD1s (a). 10 Dec FinalizeInit(fromLoad: true) defers InitializeHierarchy to LongEventHandler.ExecuteWhenFinished
        // (WorldComponent_Hierarchy.cs:75-84). That runs outside a tick on each PC: it may release kept world pawns, generate nobles
        // (Rand, new ids), rebuild generationQueue and re-sort TitleHolders. In MP a load only does the Notify_ColonistsChanged part.
        // The one-time upgrade moves to the first world tick (b), and generationQueue comes from the save (c).
        // A new world (fromLoad: false) keeps the mod's own code.
        private static bool HonorsRemoveInvalidPre()
            => !(MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving);

        private static bool HierarchyFinalizeInitPre(bool fromLoad)
        {
            if (!MP.IsInMultiplayer || !fromLoad || mNotifyColonistsChanged == null) return true;
            mNotifyColonistsChanged.Invoke(null, null);
            return false;
        }

        // FIELD1s (b). A save from before 10 Dec (or one never initialized) has releasedFormerNobles = false. In MP the upgrade that
        // (a) skipped runs here, inside the deterministic world tick, at the same tick on every PC. InitializeHierarchy sets the
        // flag before any other work (:97-99), so this runs once. Without an Empire faction it returns at once and keeps the flag.
        private static void HierarchyTickPre(WorldComponent __instance)
        {
            if (!MP.IsInMultiplayer || fReleasedFormerNobles == null || mInitializeHierarchy == null || __instance == null) return;
            if ((bool)fReleasedFormerNobles.GetValue(__instance) || Faction.OfEmpire == null) return;

            bool wasInRefresh = inHierarchyRefresh;
            inHierarchyRefresh = true;
            try
            {
                mInitializeHierarchy.Invoke(__instance, null);
                if (!hierarchyUpgradeLogged)
                {
                    hierarchyUpgradeLogged = true;
                    Log.Message(Track2SMF.Tag + $"VFEEmpire: hierarchy initialized in the world tick (tick {Find.TickManager.TicksGame}), not at load");
                }
            }
            catch (Exception e)
            {
                // The flag is already set (first statement of the upgrade), so there is no retry on the next tick.
                Log.Error(Track2SMF.Tag + "VFEEmpire: InitializeHierarchy in the world tick failed: " + (e.InnerException ?? e));
            }
            finally
            {
                inHierarchyRefresh = wasInRefresh;
            }
        }

        // FIELD1s (c). generationQueue (:34) is filled by FillTitles and emptied one entry per 600 ticks (:195-198), but not saved.
        // With (a) nothing rebuilds it at load, so in MP it is saved under our own key and restored into the readonly list.
        // A save without the key leaves the queue empty until the next daily RefreshPawns, the same on every PC.
        private static void HierarchyExposeDataPost(WorldComponent __instance)
        {
            if (!MP.IsInMultiplayer || fGenerationQueue == null || __instance == null) return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (fGenerationQueue.GetValue(__instance) is not List<RoyalTitleDef> queue) return;
                var copy = new List<RoyalTitleDef>(queue);
                Scribe_Collections.Look(ref copy, GenerationQueueKey, LookMode.Def);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                List<RoyalTitleDef> saved = null;
                Scribe_Collections.Look(ref saved, GenerationQueueKey, LookMode.Def);
                if (saved == null || fGenerationQueue.GetValue(__instance) is not List<RoyalTitleDef> queue) return;
                saved.RemoveAll(def => def == null); // a title def removed from the mod list
                queue.Clear();
                queue.AddRange(saved);
            }
        }

        // FIELD1s (d). Same result as the original outside MP (cmp is passed through unchanged).
        internal static int CompareNamesOrdinalInMp(string a, string b, StringComparison cmp)
            => string.Compare(a, b, MP.IsInMultiplayer ? StringComparison.Ordinal : cmp);

        private static IEnumerable<CodeInstruction> TranspileCompareSortKeys(IEnumerable<CodeInstruction> instr)
        {
            var compare = AccessTools.Method(typeof(string), nameof(string.Compare), new[] { typeof(string), typeof(string), typeof(StringComparison) });
            var helper = AccessTools.Method(typeof(Track2VfeEmpire), nameof(CompareNamesOrdinalInMp));
            int replaced = 0;

            foreach (var ci in instr)
            {
                if (compare != null && helper != null && ci.Calls(compare))
                {
                    // Same stack shape (string, string, StringComparison) -> int: only the call target changes.
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    replaced++;
                }
                yield return ci;
            }

            if (replaced != 1)
                Log.Warning(Track2SMF.Tag + $"VFEEmpire WorldComponent_Hierarchy.CompareSortKeys transpiler replaced {replaced} string.Compare call(s) (expected 1)");
        }

        // B1 (F5): mirrors VFEEmpire.cs:3292-3296 for every real player faction (bypassing MP-scoped pawn.IsColonist).
        private static bool ShouldRemoveTitleHolderPre(Pawn pawn, ref object __result)
        {
            if (!Track2SMF.IsMultifactionMp() || pawn == null || removeOnlyHandling == null) return true;
            var fac = pawn.Faction;
            if (Track2SMF.IsRealPlayerFaction(fac)
                && pawn.RaceProps != null && pawn.RaceProps.Humanlike
                && (!pawn.IsSlave || (pawn.guest != null && pawn.guest.SlaveIsSecure))
                && !pawn.IsSubhuman
                && pawn.HomeFaction == fac)
            {
                __result = removeOnlyHandling;
                return false;
            }
            return true;
        }

        // B3 (F4): RoyaltyTabWorker_Hierarchy.Notify_Open runs locally on UI open; skip Notify_ColonistsChanged & RefreshPawns in MP.
        internal static void NotifyColonistsChangedUnlessMp()
        {
            if (MP.IsInMultiplayer) return;
            mNotifyColonistsChanged?.Invoke(null, null);
        }

        internal static void RefreshPawnsUnlessMp(object hierarchy, bool isDailyCheck)
        {
            if (MP.IsInMultiplayer || hierarchy == null) return;
            mRefreshPawns?.Invoke(hierarchy, new object[] { isDailyCheck });
        }

        private static IEnumerable<CodeInstruction> TranspileHierarchyNotifyOpen(IEnumerable<CodeInstruction> instr)
        {
            var notifyHelper = AccessTools.Method(typeof(Track2VfeEmpire), nameof(NotifyColonistsChangedUnlessMp));
            var refreshHelper = AccessTools.Method(typeof(Track2VfeEmpire), nameof(RefreshPawnsUnlessMp));
            int replacedNotify = 0, replacedRefresh = 0;

            foreach (var ci in instr)
            {
                if (mNotifyColonistsChanged != null && ci.Calls(mNotifyColonistsChanged))
                {
                    var repl = new CodeInstruction(OpCodes.Call, notifyHelper);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    replacedNotify++;
                    yield return repl;
                }
                else if (mRefreshPawns != null && ci.Calls(mRefreshPawns))
                {
                    var repl = new CodeInstruction(OpCodes.Call, refreshHelper);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    replacedRefresh++;
                    yield return repl;
                }
                else
                {
                    yield return ci;
                }
            }

            if (replacedNotify != 1 || replacedRefresh != 1)
                Log.Warning(Track2SMF.Tag + $"VFEEmpire RoyaltyTabWorker_Hierarchy.Notify_Open transpiler replaced Notify={replacedNotify}, Refresh={replacedRefresh} (expected 1, 1)");
        }

        private static IEnumerable<CodeInstruction> TranspileThingOfPlayer(IEnumerable<CodeInstruction> instr)
            => Track2SMF.TranspileResolveAfterGetter(instr, FullCust3.ThingFactionGetter, out _);

        private static void TitheDeliverPre(object info, out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp() || info == null || fTitheLord == null) return;
            var lord = fTitheLord.GetValue(info) as Pawn;
            var f = lord?.Faction;
            if (!Track2SMF.IsRealPlayerFaction(f) || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void TitheDeliverFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }

        private static void AscensionPre(object __instance, out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp() || fAscensionStellarch == null) return;
            var st = fAscensionStellarch.GetValue(__instance) as Pawn;
            var f = Track2SMF.IsRealPlayerFaction(st?.Faction) ? st.Faction : FullCust3.LowestRealPlayer();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void AscensionFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }
    }

    // ===========================================================================================================
    // 12b. oskarpotocki.vfe.deserters (VFED.dll) — Per-faction deserter tracking & scoping (B4-B8)
    // ===========================================================================================================
    [MpCompatFor("oskarpotocki.vfe.deserters")]
    internal class Track2VfeDeserters
    {
        private static FieldInfo fAeroActive, fWcInstance, fWcActive;
        private static PropertyInfo pEmpireDeserters;
        private static MethodInfo mDoAerodroneStrike, mSchedule, mAeroSchedule;
        private static HashSet<int> deserterFactionIds = new HashSet<int>();
        [ThreadStatic] private static bool inStripLoop, inGoodwillLoop;

        public Track2VfeDeserters(ModContentPack mod)
        {
            try
            {
                var me = typeof(Track2VfeDeserters);
                Track2SMF.RegisterReset(() =>
                {
                    deserterFactionIds.Clear();
                    fAeroActive?.SetValue(null, false);
                });

                var empUtilT = AccessTools.TypeByName("VFEEmpire.EmpireUtility");
                if (empUtilT != null)
                    pEmpireDeserters = AccessTools.Property(empUtilT, "Deserters");

                var wcT = AccessTools.TypeByName("VFED.WorldComponent_Deserters");
                if (wcT != null)
                {
                    fWcInstance = AccessTools.Field(wcT, "Instance");
                    fWcActive = AccessTools.Field(wcT, "Active");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(wcT, "ExposeData"), me, postfix: nameof(WcExposeDataPost), label: "VFED WorldComponent_Deserters.ExposeData");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(wcT, "JoinDeserters"), me, prefix: nameof(JoinDesertersPre), finalizer: nameof(JoinDesertersFin), label: "VFED WorldComponent_Deserters.JoinDeserters");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(wcT, "BetrayDeserters"), me, postfix: nameof(BetrayDesertersPost), label: "VFED WorldComponent_Deserters.BetrayDeserters");
                }

                var scraperT = AccessTools.TypeByName("VFED.CompIntelScraper");
                if (scraperT != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(scraperT, "PostSpawnSetup"), me, prefix: nameof(CompIntelScraperPre), finalizer: nameof(PopBoolFin), label: "VFED CompIntelScraper.PostSpawnSetup");

                var qpJoinT = AccessTools.TypeByName("VFED.QuestPart_JoinDeserters");
                if (qpJoinT != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(qpJoinT, "Notify_QuestSignalReceived"), me, prefix: nameof(QuestPartJoinPre), finalizer: nameof(PopBoolFin), label: "VFED QuestPart_JoinDeserters.Notify_QuestSignalReceived");

                var gwPatchT = AccessTools.TypeByName("VFED.HarmonyPatches.GoodwillPatches")
                    ?? AccessTools.TypeByName("VFED.GoodwillPatches");
                if (gwPatchT != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(gwPatchT, "IsEnemyBecauseDeserter", new[] { typeof(Faction), typeof(Faction) }), me, prefix: nameof(IsEnemyBecauseDeserterPre), label: "VFED GoodwillPatches.IsEnemyBecauseDeserter");

                var utilT = AccessTools.TypeByName("VFED.Utilities");
                if (utilT != null)
                {
                    mDoAerodroneStrike = AccessTools.Method(utilT, "DoAerodroneStrike", new[] { typeof(IntVec3), typeof(Map) });
                    mSchedule = AccessTools.Method(utilT, "Schedule", new[] { typeof(Action), typeof(int) });
                    Track2SMF.Patch(AccessTools.DeclaredMethod(utilT, "StripTitles"), me, prefix: nameof(StripTitlesPre), label: "VFED Utilities.StripTitles");
                }

                var gwT = AccessTools.TypeByName("VFED.VisibilityEffect_Goodwill");
                if (gwT != null)
                    Track2SMF.Patch(AccessTools.DeclaredMethod(gwT, "TickDay"), me, prefix: nameof(GoodwillTickDayPre), label: "VFED VisibilityEffect_Goodwill.TickDay");

                var aeroNewT = AccessTools.TypeByName("VFED.AerodroneBombardment");
                var aeroNewTrigger = aeroNewT == null ? null : AccessTools.DeclaredMethod(aeroNewT, "Trigger");
                if (aeroNewTrigger != null)
                {
                    Track2SMF.Patch(aeroNewTrigger, me, prefix: nameof(AeroBombardmentTriggerPre), label: "VFED AerodroneBombardment.Trigger");
                }
                else
                {
                    var aeroT = AccessTools.TypeByName("VFED.VisibilityEffect_AerodroneBombardment");
                    if (aeroT != null)
                    {
                        fAeroActive = AccessTools.Field(aeroT, "active");
                        mAeroSchedule = AccessTools.DeclaredMethod(aeroT, "Schedule");
                        Track2SMF.Patch(AccessTools.DeclaredMethod(aeroT, "Trigger"), me, prefix: nameof(AeroTriggerPre), label: "VFED VisibilityEffect_AerodroneBombardment.Trigger");
                    }
                }

                Log.Message(Track2SMF.Tag + "oskarpotocki.vfe.deserters: per-faction deserter persistence/migration, IsEnemyBecauseDeserter, JoinDeserters, StripTitles, Goodwill.TickDay, AerodroneBombardment fixes active");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "oskarpotocki.vfe.deserters init failed: " + e);
            }
        }

        private static bool IsDeserterFaction(Faction f)
            => f != null && Track2SMF.IsRealPlayerFaction(f) && deserterFactionIds.Contains(f.loadID);

        private static List<Faction> DeserterFactionsSorted()
        {
            var result = new List<Faction>();
            if (deserterFactionIds.Count == 0) return result;
            var realPlayers = Track2SMF.RealPlayerFactions();
            for (int i = 0; i < realPlayers.Count; i++)
            {
                if (deserterFactionIds.Contains(realPlayers[i].loadID))
                    result.Add(realPlayers[i]);
            }
            return result;
        }

        // B4 (F6) + B5: Save/load deserterFactionIds without an MP gate, null-coalesce after Look, migrate existing Active saves in PostLoadInit.
        private static void WcExposeDataPost(object __instance)
        {
            Scribe_Collections.Look(ref deserterFactionIds, "mp_deserterFactionIds", LookMode.Value);
            deserterFactionIds ??= new HashSet<int>();

            if (Scribe.mode == LoadSaveMode.PostLoadInit
                && __instance != null
                && fWcActive != null
                && (bool)fWcActive.GetValue(__instance)
                && deserterFactionIds.Count == 0)
            {
                MigrateDeserterFactionsOnLoad();
            }
        }

        private static void MigrateDeserterFactionsOnLoad()
        {
            var realPlayers = Track2SMF.RealPlayerFactions();
            if (realPlayers.Count == 0) return;

            // Signal 1 (unique exact signal): Ally relation with VFEE_Deserters.
            Faction desertersFac = (pEmpireDeserters?.GetValue(null) as Faction)
                ?? Find.FactionManager?.FirstFactionOfDef(DefDatabase<FactionDef>.GetNamedSilentFail("VFEE_Deserters"));
            if (desertersFac != null)
            {
                for (int i = 0; i < realPlayers.Count; i++)
                {
                    if (realPlayers[i].RelationKindWith(desertersFac) == FactionRelationKind.Ally)
                        deserterFactionIds.Add(realPlayers[i].loadID);
                }
            }

            // Signal 2: VFED_JoinedDeserters colonist memory backup.
            if (deserterFactionIds.Count == 0)
            {
                var joinedThought = DefDatabase<ThoughtDef>.GetNamedSilentFail("VFED_JoinedDeserters");
                if (joinedThought != null)
                {
                    var allAlive = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive;
                    for (int i = 0; i < allAlive.Count; i++)
                    {
                        var p = allAlive[i];
                        if (p != null
                            && Track2SMF.IsRealPlayerFaction(p.Faction)
                            && !p.IsPrisoner
                            && !p.IsSlave
                            && p.needs?.mood?.thoughts?.memories?.GetFirstMemoryOfDef(joinedThought) != null)
                        {
                            deserterFactionIds.Add(p.Faction.loadID);
                        }
                    }
                }
            }

            // Signal 3: Hostile to Empire and untitled.
            if (deserterFactionIds.Count == 0)
            {
                var empire = Faction.OfEmpire;
                if (empire != null)
                {
                    var titledIds = new HashSet<int>();
                    var allAlive = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive;
                    for (int i = 0; i < allAlive.Count; i++)
                    {
                        var p = allAlive[i];
                        if (p != null
                            && Track2SMF.IsRealPlayerFaction(p.Faction)
                            && !p.IsPrisoner
                            && !p.IsSlave
                            && p.royalty != null
                            && p.royalty.HasAnyTitleIn(empire))
                        {
                            titledIds.Add(p.Faction.loadID);
                        }
                    }

                    for (int i = 0; i < realPlayers.Count; i++)
                    {
                        var f = realPlayers[i];
                        if (f.HostileTo(empire) && !titledIds.Contains(f.loadID))
                            deserterFactionIds.Add(f.loadID);
                    }
                }
            }

            // Final fallback: lowest real player loadID.
            if (deserterFactionIds.Count == 0)
                deserterFactionIds.Add(realPlayers[0].loadID);
        }

        private static Faction ResolveQuestOwner(Quest quest)
        {
            if (quest == null) return null;
            if (Track2SMF.IsRealPlayerFaction(quest.AccepterPawn?.Faction))
                return quest.AccepterPawn.Faction;
            try
            {
                foreach (var t in quest.QuestLookTargets)
                {
                    if (t.Thing is Pawn p && Track2SMF.IsRealPlayerFaction(p.Faction))
                        return p.Faction;
                    if (Track2SMF.IsRealPlayerFaction(t.Thing?.Faction))
                        return t.Thing.Faction;
                    if (Track2SMF.IsRealPlayerFaction(t.Map?.ParentFaction))
                        return t.Map.ParentFaction;
                    if (Track2SMF.IsRealPlayerFaction(t.WorldObject?.Faction))
                        return t.WorldObject.Faction;
                }
            }
            catch { }
            return null;
        }

        private static void CompIntelScraperPre(ThingComp __instance, out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp() || __instance?.parent == null) return;
            var owner = Track2SMF.IsRealPlayerFaction(__instance.parent.Faction)
                ? __instance.parent.Faction
                : (Track2SMF.IsRealPlayerFaction(__instance.parent.Map?.ParentFaction) ? __instance.parent.Map.ParentFaction : null);
            if (owner == null || owner == Faction.OfPlayerSilentFail) return;
            FullCust3.Push(null, owner);
            __state = true;
        }

        private static void QuestPartJoinPre(QuestPart __instance, out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp() || __instance?.quest == null) return;
            if (Track2SMF.IsRealPlayerFaction(Faction.OfPlayerSilentFail)) return;
            var owner = ResolveQuestOwner(__instance.quest) ?? FullCust3.LowestRealPlayer();
            if (owner == null || owner == Faction.OfPlayerSilentFail) return;
            FullCust3.Push(null, owner);
            __state = true;
        }

        private static void PopBoolFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }

        // B8: Keep owner push and record Faction.OfPlayer.loadID inside the simulation call before StripTitles/RecalculateAll.
        private static void JoinDesertersPre(Quest fromQuest, out bool __state)
        {
            __state = false;
            if (Track2SMF.IsMultifactionMp() && !Track2SMF.IsRealPlayerFaction(Faction.OfPlayerSilentFail))
            {
                var owner = ResolveQuestOwner(fromQuest) ?? FullCust3.LowestRealPlayer();
                if (owner != null && owner != Faction.OfPlayerSilentFail)
                {
                    FullCust3.Push(null, owner);
                    __state = true;
                }
            }

            var cur = Faction.OfPlayerSilentFail;
            if (Track2SMF.IsRealPlayerFaction(cur))
                deserterFactionIds.Add(cur.loadID);
        }

        private static void JoinDesertersFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }

        private static void BetrayDesertersPost(object __instance)
        {
            if (__instance != null && fWcActive != null && !(bool)fWcActive.GetValue(__instance))
                deserterFactionIds.Clear();
        }

        // B7: Scope Empire permanent-enemy goodwill lock strictly to deserter factions in multifaction MP.
        private static bool IsEnemyBecauseDeserterPre(Faction a, Faction b, ref bool __result)
        {
            if (!Track2SMF.IsMultifactionMp()) return true;
            var inst = fWcInstance?.GetValue(null);
            bool active = inst != null && fWcActive != null && (bool)fWcActive.GetValue(inst);
            __result = active && (
                (a?.def == FactionDefOf.Empire && IsDeserterFaction(b))
                || (b?.def == FactionDefOf.Empire && IsDeserterFaction(a)));
            return false;
        }

        // B6: Scope StripTitles strictly to deserterFactionIds (ascending loadID).
        private static bool StripTitlesPre(Quest fromQuest)
        {
            if (inStripLoop || !Track2SMF.IsMultifactionMp()) return true;
            var factions = DeserterFactionsSorted();
            if (factions.Count == 0) return false;
            var stripM = AccessTools.Method("VFED.Utilities:StripTitles");
            if (stripM == null) return true;

            inStripLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    FullCust3.Push(null, factions[i]);
                    try { stripM.Invoke(null, new object[] { fromQuest }); }
                    finally { FullCust3.Pop(null); }
                }
            }
            finally { inStripLoop = false; }
            return false;
        }

        // B6: Scope VisibilityEffect_Goodwill.TickDay strictly to deserterFactionIds (ascending loadID).
        private static bool GoodwillTickDayPre(object __instance)
        {
            if (inGoodwillLoop || !Track2SMF.IsMultifactionMp()) return true;
            var factions = DeserterFactionsSorted();
            if (factions.Count == 0) return false;
            var tickM = AccessTools.DeclaredMethod(__instance.GetType(), "TickDay");
            if (tickM == null) return true;

            inGoodwillLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    FullCust3.Push(null, factions[i]);
                    try { tickM.Invoke(__instance, null); }
                    finally { FullCust3.Pop(null); }
                }
            }
            finally { inGoodwillLoop = false; }
            return false;
        }

        // B6: Shared per-deserter-map strike loop (used by both VFED 1.7 AerodroneBombardment.Trigger and legacy VisibilityEffect_AerodroneBombardment.Trigger).
        private static void StrikeDeserterMaps()
        {
            if (Find.Maps == null || mDoAerodroneStrike == null) return;
            for (int mi = 0; mi < Find.Maps.Count; mi++)
            {
                var map = Find.Maps[mi];
                if (map == null || !IsDeserterFaction(map.ParentFaction)) continue;
                if (!(map.Parent is Settlement)) continue;

                FullCust3.Push(map, map.ParentFaction);
                try
                {
                    var targets = new List<Thing>();
                    targets.AddRange(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building_Turret>().Where(t => t.Faction.IsPlayerSafe()));
                    targets.AddRange(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building_Battery>().Where(t => t.Faction.IsPlayerSafe()));
                    targets.AddRange(map.mapPawns.FreeColonists);
                    targets.AddRange(map.listerThings.ThingsInGroup(ThingRequestGroup.PowerTrader).Where(t => t.Faction.IsPlayerSafe()));

                    var wealthItems = new List<Thing>();
                    ThingOwnerUtility.GetAllThingsRecursively(map, ThingRequest.ForGroup(ThingRequestGroup.HaulableEver), wealthItems, false, WealthWatcher.WealthItemsFilter, true);
                    if (wealthItems.Where(t => t.SpawnedOrAnyParentSpawned && !t.PositionHeld.Fogged(map) && (t.IsInAnyStorage() || map.areaManager.Home[t.PositionHeld]))
                        .TryMaxBy(t => t.MarketValue * t.stackCount, out var topItem))
                    {
                        targets.Add(topItem);
                    }

                    for (int n = 0; n < 5; n++)
                    {
                        if (targets.TryRandomElement(out var chosen))
                        {
                            targets.Remove(chosen);
                            mDoAerodroneStrike.Invoke(null, new object[] { chosen.Position, map });
                        }
                    }
                }
                finally { FullCust3.Pop(map); }
            }
        }

        // VFED 1.7+: AerodroneBombardment.Tick() manages Start()/rescheduling itself; Trigger() only executes the strike.
        private static bool AeroBombardmentTriggerPre()
        {
            if (!Track2SMF.IsMultifactionMp() || mDoAerodroneStrike == null) return true;
            StrikeDeserterMaps();
            return false;
        }

        // Legacy VFED (<1.7): VisibilityEffect_AerodroneBombardment.Trigger checks static active and reschedules itself.
        private static bool AeroTriggerPre()
        {
            if (!Track2SMF.IsMultifactionMp() || fAeroActive == null || mDoAerodroneStrike == null) return true;
            if (!(bool)fAeroActive.GetValue(null)) return false;

            StrikeDeserterMaps();

            if (mSchedule != null && mAeroSchedule != null)
            {
                var del = (Action)Delegate.CreateDelegate(typeof(Action), mAeroSchedule);
                mSchedule.Invoke(null, new object[] { del, Find.TickManager.TicksGame + Rand.Range(120000, 180000) });
            }
            return false;
        }
    }

    // ===========================================================================================================
    // 12c. forti.rimjoust (RimJoust.dll)
    //      - ResolveBet / RefundBet deterministic bettor-faction home map (never Find.CurrentMap)
    //      - Sync CompTournamentBoard gizmos, Dialog_SelectKnights, Dialog_Spectators, TryPlaceBet
    // ===========================================================================================================
    [MpCompatFor("forti.rimjoust")]
    internal class Track2RimJoust
    {
        private static PropertyInfo pTmInstance, pMelee, pArchery, pGrand;
        private static FieldInfo fBetFighter;
        private static MethodInfo mToggleGuests, mCancelTournament, mMeleeCancel, mArcheryCancel, mGrandCancel;
        private static MethodInfo mSetSquire, mSetJouster, mSetGuestEnrolled, mSetExcused, mTryPlaceBet;
        private static MethodInfo mStartTournamentWith, mStartGrandWith, mMeleeStart, mArcheryStart;
        private static MethodInfo mMeleeFindCenter, mArcheryFindTarget;

        private static FieldInfo fDlgMap, fDlgKind, fDlgAt, fDlgSquires, fDlgColonists, fDlgGuests, fDlgPicks, fDlgLoaners;
        private static FieldInfo fEntryPawn, fEntryOn, fEntryReason;

        public Track2RimJoust(ModContentPack mod)
        {
            try
            {
                var me = typeof(Track2RimJoust);
                var tmT = AccessTools.TypeByName("RimJoust.Tournament.TournamentManager");
                var meleeT = AccessTools.TypeByName("RimJoust.Tournament.MeleeBrawl");
                var archeryT = AccessTools.TypeByName("RimJoust.Tournament.ArcheryContest");
                var grandT = AccessTools.TypeByName("RimJoust.Tournament.GrandTournament");
                var dlgKnightsT = AccessTools.TypeByName("RimJoust.UI.Dialog_SelectKnights");
                if (tmT == null) { Log.Warning(Track2SMF.Tag + "forti.rimjoust: TournamentManager not found"); return; }

                pTmInstance = AccessTools.Property(tmT, "Instance");
                pMelee = AccessTools.Property(tmT, "Melee");
                pArchery = AccessTools.Property(tmT, "Archery");
                pGrand = AccessTools.Property(tmT, "Grand");
                fBetFighter = AccessTools.Field(tmT, "_betFighter");

                // 1) ResolveBet / RefundBet deterministic map (no Find.CurrentMap)
                Track2SMF.Patch(AccessTools.DeclaredMethod(tmT, "ResolveBet"), me, transpiler: nameof(TranspileBetMap), label: "RimJoust ResolveBet");
                Track2SMF.Patch(AccessTools.DeclaredMethod(tmT, "RefundBet"), me, transpiler: nameof(TranspileBetMap), label: "RimJoust RefundBet");

                // 2) CompTournamentBoard toggles & cancels
                mToggleGuests = AccessTools.DeclaredMethod(tmT, "ToggleGuestArrivals");
                mCancelTournament = AccessTools.DeclaredMethod(tmT, "CancelTournament");
                mMeleeCancel = meleeT == null ? null : AccessTools.DeclaredMethod(meleeT, "Cancel");
                mArcheryCancel = archeryT == null ? null : AccessTools.DeclaredMethod(archeryT, "Cancel");
                mGrandCancel = grandT == null ? null : AccessTools.DeclaredMethod(grandT, "Cancel");

                Track2SMF.Patch(mToggleGuests, me, prefix: nameof(ToggleGuestsPre), prefixPriority: Priority.First, label: "RimJoust ToggleGuestArrivals");
                Track2SMF.Patch(mCancelTournament, me, prefix: nameof(CancelTournamentPre), prefixPriority: Priority.First, label: "RimJoust CancelTournament");
                Track2SMF.Patch(mMeleeCancel, me, prefix: nameof(MeleeCancelPre), prefixPriority: Priority.First, label: "RimJoust Melee.Cancel");
                Track2SMF.Patch(mArcheryCancel, me, prefix: nameof(ArcheryCancelPre), prefixPriority: Priority.First, label: "RimJoust Archery.Cancel");
                Track2SMF.Patch(mGrandCancel, me, prefix: nameof(GrandCancelPre), prefixPriority: Priority.First, label: "RimJoust Grand.Cancel");
                MP.RegisterSyncMethod(me, nameof(SyncedBoardAction));

                // 3) Dialog_Spectators (SetExcused) + Window_TournamentBracket (TryPlaceBet)
                mSetExcused = AccessTools.DeclaredMethod(tmT, "SetExcused");
                mTryPlaceBet = AccessTools.DeclaredMethod(tmT, "TryPlaceBet");
                Track2SMF.Patch(mSetExcused, me, prefix: nameof(SetExcusedPre), prefixPriority: Priority.First, label: "RimJoust SetExcused");
                Track2SMF.Patch(mTryPlaceBet, me, prefix: nameof(TryPlaceBetPre), prefixPriority: Priority.First, label: "RimJoust TryPlaceBet");
                MP.RegisterSyncMethod(me, nameof(SyncedSetExcused));
                MP.RegisterSyncMethod(me, nameof(SyncedPlaceBet));

                // 4) Dialog_SelectKnights.TryStart
                mSetSquire = AccessTools.DeclaredMethod(tmT, "SetSquire");
                mSetJouster = AccessTools.DeclaredMethod(tmT, "SetJouster");
                mSetGuestEnrolled = AccessTools.DeclaredMethod(tmT, "SetGuestEnrolled");
                mStartTournamentWith = AccessTools.DeclaredMethod(tmT, "TryStartTournamentWith");
                mStartGrandWith = AccessTools.DeclaredMethod(tmT, "TryStartGrandWith");
                mMeleeStart = meleeT == null ? null : AccessTools.DeclaredMethod(meleeT, "TryStart");
                mArcheryStart = archeryT == null ? null : AccessTools.DeclaredMethod(archeryT, "TryStart");
                mMeleeFindCenter = meleeT == null ? null : AccessTools.DeclaredMethod(meleeT, "FindCenter");
                mArcheryFindTarget = archeryT == null ? null : AccessTools.DeclaredMethod(archeryT, "FindTarget", new[] { typeof(Map), typeof(IntVec3) });

                if (dlgKnightsT != null)
                {
                    fDlgMap = AccessTools.Field(dlgKnightsT, "_map");
                    fDlgKind = AccessTools.Field(dlgKnightsT, "_kind");
                    fDlgAt = AccessTools.Field(dlgKnightsT, "_at");
                    fDlgSquires = AccessTools.Field(dlgKnightsT, "_squires");
                    fDlgColonists = AccessTools.Field(dlgKnightsT, "_colonists");
                    fDlgGuests = AccessTools.Field(dlgKnightsT, "_guests");
                    fDlgPicks = AccessTools.Field(dlgKnightsT, "_picks");
                    fDlgLoaners = AccessTools.Field(dlgKnightsT, "_loanerPicks");
                    var entryT = dlgKnightsT.GetNestedType("Entry", AccessTools.all);
                    if (entryT != null)
                    {
                        fEntryPawn = AccessTools.Field(entryT, "pawn");
                        fEntryOn = AccessTools.Field(entryT, "on");
                        fEntryReason = AccessTools.Field(entryT, "reason");
                    }
                    Track2SMF.Patch(AccessTools.DeclaredMethod(dlgKnightsT, "TryStart"), me, prefix: nameof(DialogStartPre), prefixPriority: Priority.First, label: "RimJoust Dialog_SelectKnights.TryStart");
                    MP.RegisterSyncMethod(me, nameof(SyncedStartEvent));
                }

                Log.Message(Track2SMF.Tag + "forti.rimjoust: ResolveBet/RefundBet deterministic map + board/dialogs/betting synced");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "forti.rimjoust init failed: " + e);
            }
        }

        public static Map ResolveBetMap(object tm)
        {
            if (!MP.IsInMultiplayer) return Find.AnyPlayerHomeMap ?? Find.CurrentMap;
            var fighter = fBetFighter?.GetValue(tm) as Pawn;
            return Track2SMF.DeterministicPlayerHomeMap(fighter?.Faction);
        }

        private static IEnumerable<CodeInstruction> TranspileBetMap(IEnumerable<CodeInstruction> instr)
        {
            var curMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var anyHome = AccessTools.PropertyGetter(typeof(Find), nameof(Find.AnyPlayerHomeMap));
            var helper = AccessTools.Method(typeof(Track2RimJoust), nameof(ResolveBetMap));
            foreach (var ci in instr)
            {
                if (ci.Calls(curMap) || ci.Calls(anyHome))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0) { labels = ci.labels, blocks = ci.blocks };
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, helper);
                }
                else yield return ci;
            }
        }

        private static bool ToggleGuestsPre() { if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true; SyncedBoardAction(0); return false; }
        private static bool CancelTournamentPre() { if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true; SyncedBoardAction(1); return false; }
        private static bool MeleeCancelPre() { if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true; SyncedBoardAction(2); return false; }
        private static bool ArcheryCancelPre() { if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true; SyncedBoardAction(3); return false; }
        private static bool GrandCancelPre() { if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true; SyncedBoardAction(4); return false; }

        private static void SyncedBoardAction(int actionId)
        {
            var tm = pTmInstance?.GetValue(null);
            if (tm == null) return;
            switch (actionId)
            {
                case 0: mToggleGuests?.Invoke(tm, null); break;
                case 1: mCancelTournament?.Invoke(tm, null); break;
                case 2: var m = pMelee?.GetValue(tm); if (m != null) mMeleeCancel?.Invoke(m, null); break;
                case 3: var a = pArchery?.GetValue(tm); if (a != null) mArcheryCancel?.Invoke(a, null); break;
                case 4: var g = pGrand?.GetValue(tm); if (g != null) mGrandCancel?.Invoke(g, new[] { tm }); break;
            }
        }

        private static bool SetExcusedPre(Pawn p, bool on)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true;
            if (p == null) return true;
            SyncedSetExcused(p, on);
            return false;
        }

        private static void SyncedSetExcused(Pawn p, bool on)
        {
            var tm = pTmInstance?.GetValue(null);
            if (tm != null && p != null) mSetExcused?.Invoke(tm, new object[] { p, on });
        }

        private static bool TryPlaceBetPre(Pawn on, int stake, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !FullCust3.InInterface()) return true;
            if (on == null) return true;
            SyncedPlaceBet(on, stake);
            __result = true;
            return false;
        }

        private static void SyncedPlaceBet(Pawn on, int stake)
        {
            var tm = pTmInstance?.GetValue(null);
            if (tm != null && on != null) mTryPlaceBet?.Invoke(tm, new object[] { on, stake });
        }

        private static bool DialogStartPre(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var map = fDlgMap?.GetValue(__instance) as Map;
            if (map == null || fDlgKind == null || fDlgAt == null || fEntryPawn == null || fEntryOn == null) return true;

            int kind = Convert.ToInt32(fDlgKind.GetValue(__instance));
            var at = (IntVec3)fDlgAt.GetValue(__instance);

            var pawns = new List<Pawn>();
            var flags = new List<int>();
            int PackEntries(IList entries, List<int> bools)
            {
                int count = 0;
                if (entries == null) return 0;
                foreach (var e in entries)
                {
                    if (e == null || fEntryReason?.GetValue(e) != null) continue;
                    var p = fEntryPawn.GetValue(e) as Pawn;
                    if (p == null) continue;
                    pawns.Add(p);
                    bools.Add((bool)fEntryOn.GetValue(e) ? 1 : 0);
                    count++;
                }
                return count;
            }

            var bSquire = new List<int>();
            var bCol = new List<int>();
            var bGuest = new List<int>();
            int nSquire = PackEntries(fDlgSquires?.GetValue(__instance) as IList, bSquire);
            int nCol = PackEntries(fDlgColonists?.GetValue(__instance) as IList, bCol);
            int nGuest = PackEntries(fDlgGuests?.GetValue(__instance) as IList, bGuest);

            int nPick = 0;
            if (fDlgPicks?.GetValue(__instance) is Dictionary<Pawn, Pawn> picks)
            {
                foreach (var kv in picks)
                {
                    if (kv.Key == null || kv.Value == null) continue;
                    pawns.Add(kv.Key);
                    pawns.Add(kv.Value);
                    nPick++;
                }
            }

            int nLoaner = 0;
            if (fDlgLoaners?.GetValue(__instance) is HashSet<Pawn> loaners)
            {
                foreach (var p in loaners)
                {
                    if (p == null) continue;
                    pawns.Add(p);
                    nLoaner++;
                }
            }

            flags.Add(nSquire); flags.Add(nCol); flags.Add(nGuest); flags.Add(nPick); flags.Add(nLoaner);
            flags.AddRange(bSquire); flags.AddRange(bCol); flags.AddRange(bGuest);

            SyncedStartEvent(map, kind, at, pawns, flags);
            __instance.Close(true);
            return false;
        }

        private static void SyncedStartEvent(Map map, int kind, IntVec3 at, List<Pawn> pawns, List<int> flags)
        {
            var tm = pTmInstance?.GetValue(null);
            if (tm == null || map == null || pawns == null || flags == null || flags.Count < 5) return;

            int nSquire = flags[0], nCol = flags[1], nGuest = flags[2], nPick = flags[3], nLoaner = flags[4];
            int pIdx = 0, fIdx = 5;

            for (int i = 0; i < nSquire && pIdx < pawns.Count && fIdx < flags.Count; i++, pIdx++, fIdx++)
                mSetSquire?.Invoke(tm, new object[] { pawns[pIdx], flags[fIdx] != 0 });

            var activeCols = new List<Pawn>();
            for (int i = 0; i < nCol && pIdx < pawns.Count && fIdx < flags.Count; i++, pIdx++, fIdx++)
            {
                bool on = flags[fIdx] != 0;
                mSetJouster?.Invoke(tm, new object[] { pawns[pIdx], on });
                if (on) activeCols.Add(pawns[pIdx]);
            }

            var activeGuests = new List<Pawn>();
            for (int i = 0; i < nGuest && pIdx < pawns.Count && fIdx < flags.Count; i++, pIdx++, fIdx++)
            {
                bool on = flags[fIdx] != 0;
                mSetGuestEnrolled?.Invoke(tm, new object[] { pawns[pIdx], on });
                if (on) activeGuests.Add(pawns[pIdx]);
            }

            var picks = new Dictionary<Pawn, Pawn>();
            for (int i = 0; i < nPick && pIdx + 1 < pawns.Count; i++, pIdx += 2)
                picks[pawns[pIdx]] = pawns[pIdx + 1];

            var loaners = new HashSet<Pawn>();
            for (int i = 0; i < nLoaner && pIdx < pawns.Count; i++, pIdx++)
                loaners.Add(pawns[pIdx]);

            // KnightEvent enum: 0=Tournament, 1=Melee, 2=Archery, 3=Grand (verify dynamically via enum name)
            var kindName = fDlgKind != null ? Enum.GetName(fDlgKind.FieldType, kind) : null;
            if (kindName == "Grand")
                mStartGrandWith?.Invoke(tm, new object[] { map, activeCols, activeGuests, picks, loaners });
            else if (kindName == "Melee")
            {
                var melee = pMelee?.GetValue(tm);
                if (melee != null && mMeleeFindCenter != null && mMeleeStart != null)
                {
                    var center = (IntVec3)mMeleeFindCenter.Invoke(null, new object[] { map, activeCols });
                    mMeleeStart.Invoke(melee, new object[] { activeCols, center, map });
                }
            }
            else if (kindName == "Archery")
            {
                var archery = pArchery?.GetValue(tm);
                if (archery != null && mArcheryFindTarget != null && mArcheryStart != null)
                {
                    var target = mArcheryFindTarget.Invoke(null, new object[] { map, at }) as Thing;
                    if (target != null)
                        mArcheryStart.Invoke(archery, new object[] { activeCols, at, target, map });
                }
            }
            else
            {
                mStartTournamentWith?.Invoke(tm, new object[] { map, activeCols, activeGuests, picks, loaners });
            }
        }
    }

    // ===========================================================================================================
    // 12d. mortstrudel.mortideology (MortsIdeologies.dll) — MI_WorldComponentTickImpressivenessUpdater
    // ===========================================================================================================
    [MpCompatFor("mortstrudel.mortideology")]
    internal class Track2MortsIdeology
    {
        public Track2MortsIdeology(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MortsIdeologies.MI_WorldComponentTickImpressivenessUpdater");
                bool ok = Track2SMF.Patch(
                    t == null ? null : AccessTools.DeclaredMethod(t, "WorldComponentTick"),
                    typeof(Track2MortsIdeology),
                    prefix: nameof(TickPre),
                    finalizer: nameof(TickFin),
                    label: "MortsIdeologies ImpressivenessUpdater.WorldComponentTick");
                Log.Message(Track2SMF.Tag + "mortstrudel.mortideology: ImpressivenessUpdater multifaction push " + (ok ? "active" : "FAILED"));
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "mortstrudel.mortideology init failed: " + e);
            }
        }

        private static void TickPre(out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp()) return;
            var f = FullSemiRandomResearch.TechFaction();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void TickFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }
    }

    // ===========================================================================================================
    // 12e. ve.vanillachristmasexpanded (VanillaChristmasExpanded.dll) — FestiveFavorManager
    // ===========================================================================================================
    [MpCompatFor("ve.vanillachristmasexpanded")]
    internal class Track2ChristmasExpanded
    {
        public Track2ChristmasExpanded(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VanillaChristmasExpanded.FestiveFavorManager");
                var me = typeof(Track2ChristmasExpanded);
                bool okTick = Track2SMF.Patch(t == null ? null : AccessTools.DeclaredMethod(t, "GameComponentTick"), me, prefix: nameof(TickPre), finalizer: nameof(TickFin), label: "Christmas FestiveFavorManager.GameComponentTick");
                bool okSpawn = Track2SMF.Patch(t == null ? null : AccessTools.DeclaredMethod(t, "SpawnPresent"), me, prefix: nameof(SpawnPre), finalizer: nameof(SpawnFin), label: "Christmas FestiveFavorManager.SpawnPresent");
                Log.Message(Track2SMF.Tag + "ve.vanillachristmasexpanded: FestiveFavorManager multifaction push tick=" + okTick + ", spawn=" + okSpawn);
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "ve.vanillachristmasexpanded init failed: " + e);
            }
        }

        private static void TickPre(out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp()) return;
            var f = FullCust3.LowestRealPlayer();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void TickFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }

        private static void SpawnPre(Map map, out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp()) return;
            var f = Track2SMF.IsRealPlayerFaction(map?.ParentFaction) ? map.ParentFaction : FullCust3.LowestRealPlayer();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(map, f);
            __state = true;
        }

        private static void SpawnFin(Map map, bool __state)
        {
            if (__state) FullCust3.Pop(map);
        }
    }

    // ===========================================================================================================
    // 12f. albion.goexplore (LetsGoExplore.dll) — PrisonerRescueQuestComp + WorldObject_ResearchRequestLGE
    // ===========================================================================================================
    [MpCompatFor("albion.goexplore")]
    internal class Track2LetsGoExplore
    {
        private static FieldInfo fDisCaravan, fDisResearcher;

        public Track2LetsGoExplore(ModContentPack mod)
        {
            try
            {
                var me = typeof(Track2LetsGoExplore);
                var prT = AccessTools.TypeByName("LetsGoExplore.PrisonerRescueQuestComp");
                bool okPr = Track2SMF.Patch(
                    prT == null ? null : AccessTools.DeclaredMethod(prT, "GiveRewardsAndSendLetter"),
                    me,
                    prefix: nameof(PrisonerPre),
                    finalizer: nameof(PopFin),
                    label: "LetsGoExplore PrisonerRescueQuestComp.GiveRewardsAndSendLetter");

                var rrT = AccessTools.TypeByName("LetsGoExplore.WorldObject_ResearchRequestLGE");
                bool okRr = Track2SMF.Patch(
                    rrT == null ? null : AccessTools.DeclaredMethod(rrT, "Resolve"),
                    me,
                    prefix: nameof(ResolvePre),
                    finalizer: nameof(PopFin),
                    label: "LetsGoExplore ResearchRequestLGE.Resolve");

                bool okDisaster = false;
                if (rrT != null)
                {
                    foreach (var nt in rrT.GetNestedTypes(AccessTools.all))
                    {
                        var cf = AccessTools.Field(nt, "caravan");
                        var rf = AccessTools.Field(nt, "researcher");
                        if (cf == null || rf == null) continue;
                        var m = nt.GetMethods(AccessTools.allDeclared).FirstOrDefault(x => !x.IsStatic && x.ReturnType == typeof(void) && x.GetParameters().Length == 0 && x.Name.Contains("Outcome_Disaster"));
                        if (m == null) continue;
                        fDisCaravan = cf;
                        fDisResearcher = rf;
                        okDisaster = Track2SMF.Patch(m, me, prefix: nameof(DisasterLongEventPre), finalizer: nameof(DisasterLongEventFin), label: "LetsGoExplore Outcome_Disaster long-event");
                        break;
                    }
                }

                Log.Message(Track2SMF.Tag + "albion.goexplore: PrisonerRescue=" + okPr + ", ResearchRequest.Resolve=" + okRr + ", Outcome_Disaster LongEvent=" + okDisaster);
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "albion.goexplore init failed: " + e);
            }
        }

        private static void PrisonerPre(WorldObjectComp __instance, out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp()) return;
            var map = (__instance?.parent as MapParent)?.Map;
            var f = FullVisitRaidCu3.VisitorFaction(map) ?? FullCust10.TileOwner(map) ?? FullCust3.LowestRealPlayer();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void ResolvePre(Pawn pawn, Caravan caravan, Map landingMap, out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp()) return;
            Faction f = null;
            if (Track2SMF.IsRealPlayerFaction(caravan?.Faction)) f = caravan.Faction;
            else if (Track2SMF.IsRealPlayerFaction(pawn?.Faction)) f = pawn.Faction;
            else if (Track2SMF.IsRealPlayerFaction(landingMap?.ParentFaction)) f = landingMap.ParentFaction;
            else f = FullCust3.LowestRealPlayer();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void PopFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }

        private struct DisasterState { public bool pushedFaction; public bool pushedRand; }

        private static void DisasterLongEventPre(object __instance, out DisasterState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;
            var caravan = fDisCaravan?.GetValue(__instance) as Caravan;
            var researcher = fDisResearcher?.GetValue(__instance) as Pawn;

            int seed = ((caravan?.ID ?? 0) * 31) ^ (researcher?.thingIDNumber ?? 17);
            Rand.PushState(seed);
            __state.pushedRand = true;

            if (Track2SMF.IsMultifactionMp())
            {
                var f = Track2SMF.IsRealPlayerFaction(caravan?.Faction) ? caravan.Faction
                    : Track2SMF.IsRealPlayerFaction(researcher?.Faction) ? researcher.Faction
                    : FullCust3.LowestRealPlayer();
                if (f != null && f != Faction.OfPlayer)
                {
                    FullCust3.Push(null, f);
                    __state.pushedFaction = true;
                }
            }
        }

        private static void DisasterLongEventFin(DisasterState __state)
        {
            if (__state.pushedRand) Rand.PopState();
            if (__state.pushedFaction) FullCust3.Pop(null);
        }
    }

    // ===========================================================================================================
    // 12g. leo.eventsexpanded (Leo.Events.dll) — HasActiveThreat(Map) OfPlayer -> PlayerFactionForTick.ForMap
    // ===========================================================================================================
    [MpCompatFor("leo.eventsexpanded")]
    internal class Track2LeoEvents
    {
        public Track2LeoEvents(ModContentPack mod)
        {
            try
            {
                var me = typeof(Track2LeoEvents);
                var m1 = AccessTools.Method("Leo.Events.GameCondition_FireSupportBase:HasActiveThreat", new[] { typeof(Map) });
                var m2 = AccessTools.Method("Leo.Events.SitePartWorker_ConditionCauser_Site:HasActiveThreat", new[] { typeof(Map) });
                bool ok1 = Track2SMF.Patch(m1, me, transpiler: nameof(TranspileHasThreat), label: "Leo.Events FireSupportBase.HasActiveThreat");
                bool ok2 = Track2SMF.Patch(m2, me, transpiler: nameof(TranspileHasThreat), label: "Leo.Events ConditionCauser.HasActiveThreat");
                Log.Message(Track2SMF.Tag + "leo.eventsexpanded: HasActiveThreat multifaction transpilers FireSupportBase=" + ok1 + ", ConditionCauser=" + ok2);
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "leo.eventsexpanded init failed: " + e);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileHasThreat(IEnumerable<CodeInstruction> instr, MethodBase __originalMethod)
        {
            var parms = __originalMethod?.GetParameters();
            int mapParamIdx = -1;
            if (parms != null)
            {
                for (int i = 0; i < parms.Length; i++)
                {
                    if (parms[i].ParameterType == typeof(Map))
                    {
                        mapParamIdx = i;
                        break;
                    }
                }
            }
            if (mapParamIdx < 0)
            {
                Log.Error(Track2SMF.Tag + "Leo.Events " + __originalMethod?.DeclaringType?.Name + ": Map parameter not found in HasActiveThreat, skipping transpiler");
                return instr;
            }
            int argSlot = (__originalMethod.IsStatic ? 0 : 1) + mapParamIdx;
            return PlayerFactionForTick.SwapOfPlayer(
                instr,
                () => argSlot switch
                {
                    0 => new CodeInstruction(OpCodes.Ldarg_0),
                    1 => new CodeInstruction(OpCodes.Ldarg_1),
                    2 => new CodeInstruction(OpCodes.Ldarg_2),
                    3 => new CodeInstruction(OpCodes.Ldarg_3),
                    _ => new CodeInstruction(OpCodes.Ldarg_S, (byte)argSlot)
                },
                2,
                "Leo.Events " + __originalMethod?.DeclaringType?.Name);
        }
    }

    // ===========================================================================================================
    // 12h. rer.gravshiploanscenario (LoanMod.dll) — ScenPart_Loan.Tick multifaction push
    // ===========================================================================================================
    [MpCompatFor("rer.gravshiploanscenario")]
    internal class Track2GravshipLoan
    {
        public Track2GravshipLoan(ModContentPack mod)
        {
            try
            {
                var m = AccessTools.Method("LoanMod.ScenPart_Loan:Tick");
                bool ok = Track2SMF.Patch(m, typeof(Track2GravshipLoan), prefix: nameof(TickPre), finalizer: nameof(TickFin), label: "LoanMod ScenPart_Loan.Tick");
                Log.Message(Track2SMF.Tag + "rer.gravshiploanscenario: ScenPart_Loan.Tick multifaction push " + (ok ? "active" : "FAILED"));
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "rer.gravshiploanscenario init failed: " + e);
            }
        }

        private static void TickPre(out bool __state)
        {
            __state = false;
            if (!Track2SMF.IsMultifactionMp()) return;
            var f = FullCust3.LowestRealPlayer();
            if (f == null || f == Faction.OfPlayer) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        private static void TickFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }
    }

    // ===========================================================================================================
    // 12i. edelweisspirate.traumateammissions (TraumaTeam.dll) — MirrorPlayerRelations deterministic on load
    // ===========================================================================================================
    [MpCompatFor("edelweisspirate.traumateammissions")]
    internal class Track2TraumaTeam
    {
        private static FieldInfo fSupportFaction;

        public Track2TraumaTeam(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("TraumaTeam.TraumaTeamFactionComponent");
                if (t == null) { Log.Warning(Track2SMF.Tag + "edelweisspirate.traumateammissions: TraumaTeamFactionComponent not found"); return; }

                fSupportFaction = AccessTools.Field(t, "supportFaction");
                bool ok = Track2SMF.Patch(
                    AccessTools.DeclaredMethod(t, "MirrorPlayerRelations"),
                    typeof(Track2TraumaTeam),
                    prefix: nameof(MirrorPre),
                    label: "TraumaTeam MirrorPlayerRelations");
                Log.Message(Track2SMF.Tag + "edelweisspirate.traumateammissions: MirrorPlayerRelations deterministic multifaction fix " + (ok ? "active" : "FAILED"));
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "edelweisspirate.traumateammissions init failed: " + e);
            }
        }

        private static bool MirrorPre(object __instance)
        {
            if (!Track2SMF.IsMultifactionMp() || fSupportFaction == null) return true;
            var support = fSupportFaction.GetValue(__instance) as Faction;
            if (support == null) return false;
            var basePlayer = FullCust3.LowestRealPlayer();
            if (basePlayer == null) return false;

            var all = Find.FactionManager.AllFactions.ToList();
            for (int i = 0; i < all.Count; i++)
            {
                var item = all[i];
                if (item == null || item == support) continue;
                if (Track2SMF.IsRealPlayerFaction(item))
                    support.SetRelationDirect(item, FactionRelationKind.Neutral, false, null, null);
                else if (!FullCust3.IsSpectator(item))
                    support.SetRelationDirect(item, basePlayer.RelationKindWith(item), false, null, null);
            }
            return false;
        }
    }

    // ===========================================================================================================
    // 12j. lazyfridaystudio.uirethemed.wildlife (UIRethemedWildlife.dll) — WildlifeWho.Prune multifaction check
    // ===========================================================================================================
    [MpCompatFor("lazyfridaystudio.uirethemed.wildlife")]
    internal class Track2UIRethemedWildlife
    {
        public Track2UIRethemedWildlife(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("UIRethemed.Wildlife.WildlifeWho");
                int patched = 0;
                if (t != null)
                {
                    foreach (var nt in t.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in nt.GetMethods(AccessTools.allDeclared))
                        {
                            if (m.ReturnType != typeof(bool) || m.GetParameters().Length != 1) continue;
                            if (!PatchProcessor.GetCurrentInstructions(m).Any(ci => ci.Calls(FullCust3.OfPlayerGetter))) continue;
                            if (Track2SMF.Patch(m, typeof(Track2UIRethemedWildlife), transpiler: nameof(TranspilePrune), label: "UIRethemedWildlife Prune lambda " + m.Name))
                                patched++;
                        }
                    }
                }
                Log.Message(Track2SMF.Tag + "lazyfridaystudio.uirethemed.wildlife: WildlifeWho.Prune multifaction fix (" + patched + " lambda patched)");
            }
            catch (Exception e)
            {
                Log.Error(Track2SMF.Tag + "lazyfridaystudio.uirethemed.wildlife init failed: " + e);
            }
        }

        private static IEnumerable<CodeInstruction> TranspilePrune(IEnumerable<CodeInstruction> instr)
            => Track2SMF.TranspileResolveAfterGetter(instr, FullCust3.ThingFactionGetter, out _);
    }
}
