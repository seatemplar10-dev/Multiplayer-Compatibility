using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>FULL1127 class KE (K: view-gated writes, E: real time/input in the sim). Shared helpers for the KE tables.
    /// Rows for mods that already have a module (AlphaMemes, BiomesCore) are added inside those modules and use <see cref="PatchCurrentMap"/>.</summary>
    internal static class FullKE
    {
        private static readonly MethodInfo RealtimeGetter = AccessTools.PropertyGetter(typeof(UnityEngine.Time), nameof(UnityEngine.Time.realtimeSinceStartup));
        private static readonly MethodInfo DateTimeTicksGetter = AccessTools.PropertyGetter(typeof(DateTime), nameof(DateTime.Ticks));

        /// <summary>ReplaceCurrentMapUsage for each table row. Returns how many methods were found.</summary>
        public static int PatchCurrentMap(string mod, string[] methods)
        {
            var found = 0;
            foreach (var name in methods)
            {
                var m = AccessTools.DeclaredMethod(name) ?? AccessTools.Method(name);
                if (m == null) { Log.Error($"[MPCompat - FULL1127 KE] {mod}: method {name} not found"); continue; }
                PatchingUtilities.ReplaceCurrentMapUsage(m);
                found++;
            }
            Log.Message($"[MPCompat - FULL1127 KE] {mod}: {found} of {methods.Length} methods patched");
            return found;
        }

        /// <summary>Patches each method with the named transpiler of this class. Returns how many methods were found.</summary>
        public static int PatchTranspiler(string mod, string[] methods, string transpilerName)
        {
            var found = 0;
            foreach (var name in methods)
            {
                var m = AccessTools.DeclaredMethod(name) ?? AccessTools.Method(name);
                if (m == null) { Log.Error($"[MPCompat - FULL1127 KE] {mod}: method {name} not found"); continue; }
                MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(FullKE), transpilerName));
                found++;
            }
            Log.Message($"[MPCompat - FULL1127 KE] {mod}: {found} of {methods.Length} methods patched");
            return found;
        }

        // CashRegister: Time.realtimeSinceStartup (0.7 s cache) -> TicksGame / 60f
        public static float SimSeconds() => Current.Game != null && Find.TickManager != null ? Find.TickManager.TicksGame / 60f : UnityEngine.Time.realtimeSinceStartup;

        public static IEnumerable<CodeInstruction> RealtimeToTicksTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var simSeconds = AccessTools.Method(typeof(FullKE), nameof(SimSeconds));
            foreach (var ci in instr)
            {
                if (ci.Calls(RealtimeGetter)) { ci.opcode = OpCodes.Call; ci.operand = simSeconds; }
                yield return ci;
            }
        }

        // ForceDoJob: DateTime.Now.Ticks (1 s throttle, 5 s self-tend timer) -> TicksGame in 100 ns units (10,000,000 per 60 ticks)
        public static long SimTicks(ref DateTime now) => Current.Game != null && Find.TickManager != null ? Find.TickManager.TicksGame * (10000000L / 60L) : now.Ticks;

        public static IEnumerable<CodeInstruction> DateTimeTicksTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var simTicks = AccessTools.Method(typeof(FullKE), nameof(SimTicks));
            foreach (var ci in instr)
            {
                if (ci.Calls(DateTimeTicksGetter)) { ci.opcode = OpCodes.Call; ci.operand = simTicks; }
                yield return ci;
            }
        }

        // MojaveMask: Find.WindowStack.Windows.Any(x => x.absorbInputAroundWindow) -> false (no deferral on local windows)
        public static bool NoWindowBlock(IEnumerable<Window> windows, Func<Window, bool> predicate) => false;

        public static IEnumerable<CodeInstruction> DropWindowDeferralTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var anyWindow = typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(Enumerable.Any) && m.GetParameters().Length == 2).MakeGenericMethod(typeof(Window));
            var noBlock = AccessTools.Method(typeof(FullKE), nameof(NoWindowBlock));
            foreach (var ci in instr)
            {
                if (ci.Calls(anyWindow)) { ci.opcode = OpCodes.Call; ci.operand = noBlock; }
                yield return ci;
            }
        }
    }

    /// <summary>Mechanoid Upgrades by gogatio</summary>
    [MpCompatFor("gogatio.mechanoidupgrades")]
    class FullMechanoidUpgrades
    {
        private static readonly string[] CurrentMapMethods = { "MU.Patch_CommandRange:Postfix" };
        public FullMechanoidUpgrades(ModContentPack mod) => FullKE.PatchCurrentMap("Mechanoid Upgrades", CurrentMapMethods);
    }

    /// <summary>BioReactor by MLie</summary>
    [MpCompatFor("mlie.bioreactor")]
    class FullBioReactor
    {
        private static readonly string[] CurrentMapMethods = { "BioReactor.Building_BioReactor:makeFuel" };
        public FullBioReactor(ModContentPack mod) => FullKE.PatchCurrentMap("BioReactor", CurrentMapMethods);
    }

    /// <summary>Visit Settlements: Frame.CompleteConstruction destroys the Frame before postfixes run, so __instance.Map is null in VS_PenalizeForBuilding:Postfix. Capture the frame/worker map in a Prefix and substitute Find.CurrentMap safely.</summary>
    [MpCompatFor("ninagoblin.visitsettlements")]
    class FullVisitSettlements
    {
        private static readonly MethodInfo CurrentMapGetter = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo SafeMapGetter = AccessTools.DeclaredMethod(typeof(FullVisitSettlements), nameof(GetCompletedFrameMap));

        [ThreadStatic]
        private static Map capturedFrameMap;

        private static FieldInfo fBedExpirations;
        private static Type settlementDataType;
        private static FieldInfo fSettlementStructures;

        public FullVisitSettlements(ModContentPack mod)
        {
            var postfix = AccessTools.DeclaredMethod("VS_PenalizeForBuilding:Postfix") ?? AccessTools.Method("VS_PenalizeForBuilding:Postfix");
            var completeConstruction = AccessTools.Method(typeof(RimWorld.Frame), nameof(RimWorld.Frame.CompleteConstruction), new[] { typeof(Pawn) });
            if (postfix != null && completeConstruction != null)
            {
                MpCompat.harmony.Patch(
                    completeConstruction,
                    prefix: new HarmonyMethod(typeof(FullVisitSettlements), nameof(CaptureFrameMapPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FullVisitSettlements), nameof(RestoreFrameMapFinalizer)) { priority = Priority.Last });
                MpCompat.harmony.Patch(
                    postfix,
                    prefix: new HarmonyMethod(typeof(FullVisitSettlements), nameof(GuardCompletedFrameMapPrefix)) { priority = Priority.First },
                    transpiler: new HarmonyMethod(typeof(FullVisitSettlements), nameof(SafeCurrentMapTranspiler)));
                Log.Message("[MPCompat - FULL1127 KE] Visit Settlements: VS_PenalizeForBuilding:Postfix wired to pre-destroy Frame.Map (0 NRE)");
            }
            else
            {
                Log.Warning("[MPCompat - FULL1127 KE] Visit Settlements: VS_PenalizeForBuilding:Postfix or Frame.CompleteConstruction not found");
            }

            // MPC-6: Prevent vacuous .All() Spectator map wipes in VS_Pawn_Downed_Patch / VS_MapDeiniter_Deinit,
            // and fix multifaction + deterministic order in VS_BedOwnershipTracker.CheckAndRevertBedOwnership.
            var downedPostfix = AccessTools.DeclaredMethod("VS_PenalizeForOpening+VS_Pawn_Downed_Patch:Postfix");
            if (downedPostfix != null)
            {
                MpCompat.harmony.Patch(downedPostfix, prefix: new HarmonyMethod(typeof(FullVisitSettlements), nameof(PrePawnDownedPatch)));
                Log.Message("[MPCompat - FIELD1p] Visit Settlements: VS_Pawn_Downed_Patch.Postfix guarded against Spectator vacuous .All() wipe");
            }
            else
            {
                Log.Warning("[MPCompat - FIELD1p] Visit Settlements: VS_PenalizeForOpening+VS_Pawn_Downed_Patch:Postfix not found");
            }

            var deinitPrefix = AccessTools.DeclaredMethod("VS_PenalizeForOpening+VS_MapDeiniter_Deinit:Prefix");
            if (deinitPrefix != null)
            {
                MpCompat.harmony.Patch(deinitPrefix, prefix: new HarmonyMethod(typeof(FullVisitSettlements), nameof(PreMapDeiniterDeinit)));
                Log.Message("[MPCompat - FIELD1p] Visit Settlements: VS_MapDeiniter_Deinit.Prefix guarded for real non-Spectator player colonists");
            }
            else
            {
                Log.Warning("[MPCompat - FIELD1p] Visit Settlements: VS_PenalizeForOpening+VS_MapDeiniter_Deinit:Prefix not found");
            }

            var bedTrackerType = AccessTools.TypeByName("VS_BedOwnershipTracker");
            settlementDataType = AccessTools.TypeByName("VisitSettlements.WorldComponent_SettlementData");
            fBedExpirations = bedTrackerType == null ? null : AccessTools.Field(bedTrackerType, "bedExpirations");
            fSettlementStructures = settlementDataType == null ? null : AccessTools.Field(settlementDataType, "settlementStructures");
            var checkRevertBeds = bedTrackerType == null ? null : AccessTools.DeclaredMethod(bedTrackerType, "CheckAndRevertBedOwnership");
            if (checkRevertBeds != null && fBedExpirations != null)
            {
                MpCompat.harmony.Patch(checkRevertBeds, prefix: new HarmonyMethod(typeof(FullVisitSettlements), nameof(PreCheckAndRevertBedOwnership)));
                Log.Message("[MPCompat - FIELD1p] Visit Settlements: VS_BedOwnershipTracker.CheckAndRevertBedOwnership patched for multifaction + deterministic sort");
            }
            else
            {
                Log.Warning("[MPCompat - FIELD1p] Visit Settlements: VS_BedOwnershipTracker.CheckAndRevertBedOwnership or bedExpirations not found");
            }

            FullVisitRaidCu3.Init();
        }

        private static bool IsRealPlayerColonist(Pawn p)
            => p != null && p.IsFreeColonist && p.Faction is { IsPlayer: true } && !TribalsEraStore.IsSpectator(p.Faction, null);

        private static bool PrePawnDownedPatch(Pawn_HealthTracker __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            var pawn = __instance?.pawn;
            var map = pawn?.Map;
            if (pawn == null || map == null) return false;
            var spawned = map.mapPawns?.AllPawnsSpawned;
            if (spawned == null) return false;

            int count = 0;
            for (int i = 0; i < spawned.Count; i++)
            {
                var p = spawned[i];
                if (IsRealPlayerColonist(p))
                {
                    count++;
                    if (!p.Downed)
                        return false;
                }
            }
            return count > 0;
        }

        private static bool PreMapDeiniterDeinit(Map map)
        {
            if (!MP.IsInMultiplayer) return true;
            var all = map?.mapPawns?.AllPawns;
            if (all == null) return false;

            for (int i = 0; i < all.Count; i++)
            {
                var p = all[i];
                if (IsRealPlayerColonist(p) && !p.Downed)
                    return false;
            }
            // If no standing real player colonists remain on the deinited map, allow cleanup.
            return true;
        }

        private static bool PreCheckAndRevertBedOwnership(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__instance == null || Find.TickManager == null) return false;
            if (!(fBedExpirations?.GetValue(__instance) is Dictionary<Building_Bed, int> bedExpirations) || bedExpirations.Count == 0)
                return false;

            int currentTick = Find.TickManager.TicksGame;
            var expired = new List<Building_Bed>();
            foreach (var kv in bedExpirations)
            {
                if (kv.Key != null && kv.Value <= currentTick)
                    expired.Add(kv.Key);
            }
            if (expired.Count == 0) return false;

            expired.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));

            var settlementComp = settlementDataType == null ? null : Find.World?.GetComponent(settlementDataType);
            var structures = settlementComp != null ? fSettlementStructures?.GetValue(settlementComp) as List<Building> : null;

            for (int i = 0; i < expired.Count; i++)
            {
                var bed = expired[i];
                if (bed.Faction == null || !bed.Faction.IsPlayer || TribalsEraStore.IsSpectator(bed.Faction, null))
                    continue;

                var map = bed.Map;
                if (map != null && map.ParentFaction != null)
                {
                    if (bed.OwnersForReading.Any())
                        bed.OwnersForReading.Clear();
                    bed.SetFactionDirect(map.ParentFaction);
                    structures?.Remove(bed);
                }
                bedExpirations.Remove(bed);
                Messages.Message("VS_BedsExpired".Translate(), MessageTypeDefOf.NegativeEvent, true);
            }
            return false;
        }

        private static void CaptureFrameMapPrefix(RimWorld.Frame __instance, Pawn worker, out Map __state)
        {
            __state = capturedFrameMap;
            capturedFrameMap = __instance?.Map ?? worker?.Map;
        }

        private static void RestoreFrameMapFinalizer(Map __state)
        {
            capturedFrameMap = __state;
        }

        private static Map GetCompletedFrameMap() => capturedFrameMap ?? Find.CurrentMap;

        private static bool GuardCompletedFrameMapPrefix() => GetCompletedFrameMap() != null;

        private static IEnumerable<CodeInstruction> SafeCurrentMapTranspiler(IEnumerable<CodeInstruction> instr)
        {
            foreach (var ci in instr)
            {
                if (ci.Calls(CurrentMapGetter))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = SafeMapGetter;
                }
                yield return ci;
            }
        }
    }

    /// <summary>Invader Mechanoids (EL_IM): time-seeded System.Random field used to pick the cast target.</summary>
    [MpCompatFor("el.invmech")]
    class FullInvaderMechanoids
    {
        // The 'new Random()' is the field initializer, so it lives in the constructor; GetTarget only calls rand.Next, which the RandRedirector then routes to Rand.Range.
        private static readonly string[] RandCtorTypes = { "EL_IM.JobGiver_AICastAbilityOnFactionMembers" };

        public FullInvaderMechanoids(ModContentPack mod)
        {
            var found = 0;
            foreach (var name in RandCtorTypes)
            {
                var type = AccessTools.TypeByName(name);
                var ctor = type == null ? null : AccessTools.DeclaredConstructor(type) ?? AccessTools.Constructor(type);
                if (ctor == null) { Log.Error($"[MPCompat - FULL1127 KE] Invader Mechanoids: constructor of {name} not found"); continue; }
                PatchingUtilities.PatchSystemRand(ctor, false);
                found++;
            }
            Log.Message($"[MPCompat - FULL1127 KE] Invader Mechanoids: {found} of {RandCtorTypes.Length} methods patched");
        }
    }

    /// <summary>Force Do Job: the self-tend timer used DateTime.Now; now TicksGame. The timer is written in the float menu prefix, so both ends are patched.</summary>
    [MpCompatFor("forcedojob.kv.rw")]
    class FullForceDoJob
    {
        private static readonly string[] Methods =
        {
            "ForceDoJob.WorldComp:WorldComponentTick",
            "ForceDoJob.Patch_FloatMenuMakerMap_ChoicesAtFor:Prefix",
        };
        public FullForceDoJob(ModContentPack mod)
        {
            FullKE.PatchTranspiler("Force Do Job", Methods, nameof(FullKE.DateTimeTicksTranspiler));
            FullCust2.PatchForceDoJob(); // P3CUST: ChoicesForPawn static + synced self-tend write
        }
    }

    /// <summary>Cash Register by Orion: IsActive and HasToWork cached on Time.realtimeSinceStartup.</summary>
    [MpCompatFor("orion.cashregister")]
    class FullCashRegister
    {
        private static readonly string[] Methods =
        {
            "CashRegister.Building_CashRegister:get_IsActive",
            "CashRegister.Building_CashRegister:HasToWork",
        };
        public FullCashRegister(ModContentPack mod) => FullKE.PatchTranspiler("Cash Register", Methods, nameof(FullKE.RealtimeToTicksTranspiler));
    }

    /// <summary>Mojave Mask: State.DoSwap deferred the storyteller swap while any local window absorbed input.</summary>
    [MpCompatFor("ferny.mojavemask")]
    class FullMojaveMask
    {
        private static readonly string[] Methods = { "MojaveMask.State:DoSwap" };
        public FullMojaveMask(ModContentPack mod) => FullKE.PatchTranspiler("Mojave Mask", Methods, nameof(FullKE.DropWindowDeferralTranspiler));
    }
}

namespace Multiplayer.Compat
{
    /// <summary>Worksites Expanded (godsfathermixtape.worksitesexpanded): see FullMiningOutpostCu3.</summary>
    [MpCompatFor("godsfathermixtape.worksitesexpanded")]
    class FullMiningOutpost
    {
        public FullMiningOutpost(ModContentPack mod) => FullMiningOutpostCu3.Init();
    }
}
