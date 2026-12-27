using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>FULL1127 CU10 (FIXES row 542 custom rows). Reads of Faction.OfPlayer in world/game component ticks, where it is the spectator (faction 69).
    /// Tech-level and leader rows use the one real player faction both PCs choose the same way (FullSemiRandomResearch.TechFaction: OfPlayer when real, else the
    /// lowest-loadID non-spectator player faction). Map rows use the map's own player faction (PlayerFactionForTick.ForMap).</summary>
    internal static class FullCust10
    {
        public const string Log10 = "[MPCompat - FULL1127 CU10] ";
        static readonly MethodInfo techFactionM = AccessTools.Method(typeof(FullSemiRandomResearch), nameof(FullSemiRandomResearch.TechFaction));

        /// <summary>Replace every Faction.get_OfPlayer call in the method by TechFaction().</summary>
        public static void PatchTech(string spec, string what)
        {
            var m = AccessTools.Method(spec);
            if (m == null) { Log.Error(Log10 + what + ": " + spec + " not found"); return; }
            MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(FullCust10), nameof(TrTech)));
            Log.Message(Log10 + what + ": OfPlayer reads -> TechFaction registered");
        }

        static IEnumerable<CodeInstruction> TrTech(IEnumerable<CodeInstruction> instr, MethodBase __originalMethod)
        {
            var list = instr.ToList();
            int n = 0;
            foreach (var ci in list)
                if (ci.Calls(FullCust3.OfPlayerGetter)) { ci.opcode = OpCodes.Call; ci.operand = techFactionM; n++; }
            if (n == 0) Log.Error(Log10 + __originalMethod?.Name + ": no Faction.OfPlayer read found");
            return list;
        }

        static PropertyInfo threatMapP;

        /// <summary>Faction of a combat Threat's map (UI Rethemed History): the map's own player faction, else OfPlayer.</summary>
        public static Faction ForThreat(object threat)
        {
            if (threat == null) return Faction.OfPlayer;
            if (threatMapP == null) threatMapP = AccessTools.Property(threat.GetType(), "Map");
            return PlayerFactionForTick.ForMap(threatMapP?.GetValue(threat) as Map);
        }

        /// <summary>Faction for a pawn-bound test (Visit Settlements lambda): the player faction visiting the pawn's map, else lowest real player if Spectator, else OfPlayer.</summary>
        public static Faction ForPawnMap(Pawn p)
        {
            var f = Faction.OfPlayer;
            if (!FullCust3.NeedsRealPlayerOverride()) return f;
            var resolved = p?.Map != null ? (FullVisitRaidCu3.VisitorFaction(p.Map) ?? TileOwner(p.Map)) : null;
            return resolved ?? FullCust3.LowestRealPlayerIfSpectator(f) ?? f;
        }

        /// <summary>Fallback owner of a visited map with no player pawn spawned: lowest-loadID real player caravan on its tile, else null.</summary>
        public static Faction TileOwner(Map map)
        {
            if (map == null) return null;
            Faction best = null;
            foreach (var c in Find.WorldObjects.Caravans)
            {
                if (c.Tile != map.Tile) continue;
                var f = c.Faction;
                if (f == null || !f.IsPlayer || f.def == null || !f.def.isPlayer || FullCust3.IsSpectator(f)) continue;
                if (best == null || f.loadID < best.loadID) best = f;
            }
            return best;
        }
    }

    /// <summary>Morts Ideologies (mortstrudel.mortideology): MI_WorldComponent_LeaderTracker.WorldComponentTick reads Faction.OfPlayer 5 times (primary ideo, colonist tests).</summary>
    [MpCompatFor("mortstrudel.mortideology")]
    class FullMortLeader
    {
        public FullMortLeader(ModContentPack mod)
        {
            const string spec = "MortsIdeologies.MI_WorldComponent_LeaderTracker:WorldComponentTick";
            FullCust10.PatchTech(spec, "Morts Ideologies leader tracker");
            var m = AccessTools.Method(spec);
            if (m != null)
            {
                MpCompat.harmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(FullMortLeader), nameof(PreWorldComponentTick)) { priority = Priority.First });
                Log.Message(FullCust10.Log10 + "Morts Ideologies leader tracker: null/leaderless primary ideo guard registered");
            }
        }

        private static bool PreWorldComponentTick()
        {
            var f = MP.IsInMultiplayer ? FullSemiRandomResearch.TechFaction() : Faction.OfPlayer;
            var ideo = f?.ideos?.PrimaryIdeo;
            if (ideo == null || !(ideo.GetPrecept(PreceptDefOf.IdeoRole_Leader) is Precept_Role))
                return false;
            return true;
        }
    }

    /// <summary>Family Tree (rizryn.familytree): GameComponent_TechEraHistory.GameComponentTick reads the tech level of Faction.OfPlayer.def.</summary>
    [MpCompatFor("rizryn.familytree")]
    class FullFamilyTreeTech
    {
        public FullFamilyTreeTech(ModContentPack mod) => FullCust10.PatchTech("FamilyTreeMod.GameComponent_TechEraHistory:GameComponentTick", "Family Tree tech era");
    }

    /// <summary>UI Rethemed History (lazyfridaystudio.uirethemed.history): CombatRecord.{Join,Follow,FateOf,Snapshot,Begin,ColonyPeople,Colony},
    /// WorkRecord.Sample, RelationsRecord.CountInto, and IdeoligionRecord.CountInto multifaction Faction.OfPlayer fixes.</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.history")]
    class FullCombatRecordHostile
    {
        static readonly MethodInfo forThreatM = AccessTools.Method(typeof(FullCust10), nameof(FullCust10.ForThreat));
        static readonly MethodInfo forMapM = AccessTools.Method(typeof(PlayerFactionForTick), nameof(PlayerFactionForTick.ForMap));
        static readonly MethodInfo freeColonistsGetter = AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists));
        static readonly MethodInfo allRealFreeColonistsM = AccessTools.Method(typeof(FullCombatRecordHostile), nameof(AllRealPlayerAliveFreeColonists));
        static readonly MethodInfo isFreeColonistGetter = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsFreeColonist));
        static readonly MethodInfo isPrisonerGetter = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsPrisonerOfColony));
        static readonly MethodInfo isSlaveGetter = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsSlaveOfColony));
        static readonly MethodInfo isFreeColonistAnyM = AccessTools.Method(typeof(FullCombatRecordHostile), nameof(IsFreeColonistAnyPlayer));
        static readonly MethodInfo isPrisonerAnyM = AccessTools.Method(typeof(FullCombatRecordHostile), nameof(IsPrisonerOfAnyPlayer));
        static readonly MethodInfo isSlaveAnyM = AccessTools.Method(typeof(FullCombatRecordHostile), nameof(IsSlaveOfAnyPlayer));

        public FullCombatRecordHostile(ModContentPack mod)
        {
            Reg("Join", nameof(TrThreat));
            Reg("Follow", nameof(TrThreat));
            Reg("FateOf", nameof(TrMap));
            Reg("Snapshot", nameof(TrMapArg0));
            Reg("Begin", nameof(TrMapArg3));

            var me = typeof(FullCombatRecordHostile);
            var combatT = AccessTools.TypeByName("UIRethemed.History.CombatRecord");
            if (combatT != null)
            {
                var colonyPeopleM = AccessTools.DeclaredMethod(combatT, "ColonyPeople", new[] { typeof(Map) });
                if (colonyPeopleM != null)
                    MpCompat.harmony.Patch(colonyPeopleM, prefix: new HarmonyMethod(me, nameof(PreColonyPeople)));
                var colonyM = AccessTools.DeclaredMethod(combatT, "Colony", new[] { typeof(Pawn) });
                if (colonyM != null)
                    MpCompat.harmony.Patch(colonyM, prefix: new HarmonyMethod(me, nameof(PreColony)));
            }

            var workSampleM = AccessTools.DeclaredMethod("UIRethemed.History.WorkRecord:Sample", Type.EmptyTypes);
            if (workSampleM != null)
                MpCompat.harmony.Patch(workSampleM, transpiler: new HarmonyMethod(me, nameof(TrWorkSample)));
            else
                Log.Error(FullCust10.Log10 + "UI Rethemed History: WorkRecord.Sample not found");

            var relCountM = AccessTools.DeclaredMethod("UIRethemed.History.RelationsRecord:CountInto", new[] { typeof(int) });
            if (relCountM != null)
                MpCompat.harmony.Patch(relCountM,
                    prefix: new HarmonyMethod(me, nameof(PreRelationsCountInto)),
                    finalizer: new HarmonyMethod(me, nameof(FinRelationsCountInto)));
            else
                Log.Error(FullCust10.Log10 + "UI Rethemed History: RelationsRecord.CountInto not found");

            var ideoCountM = AccessTools.DeclaredMethod("UIRethemed.History.IdeoligionRecord:CountInto", new[] { typeof(int) });
            if (ideoCountM != null)
                MpCompat.harmony.Patch(ideoCountM, transpiler: new HarmonyMethod(me, nameof(TrIdeoCountInto)));
            else
                Log.Error(FullCust10.Log10 + "UI Rethemed History: IdeoligionRecord.CountInto not found");
        }

        static void Reg(string name, string tr)
        {
            var m = AccessTools.Method("UIRethemed.History.CombatRecord:" + name);
            if (m == null) { Log.Error(FullCust10.Log10 + "UI Rethemed History: CombatRecord." + name + " not found"); return; }
            MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(FullCombatRecordHostile), tr));
            Log.Message(FullCust10.Log10 + "UI Rethemed History: CombatRecord." + name + " OfPlayer reads -> owner of the map registered");
        }

        static IEnumerable<CodeInstruction> TrThreat(IEnumerable<CodeInstruction> instr) => Swap(instr, OpCodes.Ldarg_1, forThreatM, "Join/Follow");
        static IEnumerable<CodeInstruction> TrMap(IEnumerable<CodeInstruction> instr) => Swap(instr, OpCodes.Ldarg_1, forMapM, "FateOf");
        static IEnumerable<CodeInstruction> TrMapArg0(IEnumerable<CodeInstruction> instr) => Swap(instr, OpCodes.Ldarg_0, forMapM, "Snapshot");
        static IEnumerable<CodeInstruction> TrMapArg3(IEnumerable<CodeInstruction> instr) => Swap(instr, OpCodes.Ldarg_3, forMapM, "Begin");

        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> instr, OpCode loadArg, MethodInfo target, string what)
        {
            var result = new List<CodeInstruction>();
            int n = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(FullCust3.OfPlayerGetter))
                {
                    var load = new CodeInstruction(loadArg);
                    load.labels.AddRange(ci.labels); ci.labels.Clear();
                    result.Add(load);
                    result.Add(new CodeInstruction(OpCodes.Call, target));
                    n++;
                }
                else result.Add(ci);
            }
            if (n == 0) Log.Error(FullCust10.Log10 + "CombatRecord." + what + ": no Faction.OfPlayer read found");
            return result;
        }

        static bool PreColonyPeople(Map map, ref IEnumerable<Pawn> __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = ColonyPeopleForMap(map);
            return false;
        }

        static IEnumerable<Pawn> ColonyPeopleForMap(Map map)
        {
            if (map == null) yield break;
            var owner = PlayerFactionForTick.ForMap(map);
            if (owner == null) yield break;
            foreach (var p in map.mapPawns.PawnsInFaction(owner))
            {
                if (p != null && p.RaceProps != null && p.RaceProps.Humanlike && !p.Dead && p.health?.hediffSet != null)
                    yield return p;
            }
        }

        static bool PreColony(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = pawn != null && Track2SMF.IsRealPlayerFaction(pawn.Faction);
            return false;
        }

        static List<Pawn> AllRealPlayerAliveFreeColonists()
        {
            if (!MP.IsInMultiplayer)
                return PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists;
            var res = new List<Pawn>();
            var all = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive;
            for (int i = 0; i < all.Count; i++)
            {
                var p = all[i];
                if (IsFreeColonistAnyPlayer(p))
                    res.Add(p);
            }
            return res;
        }

        static IEnumerable<CodeInstruction> TrWorkSample(IEnumerable<CodeInstruction> instr)
        {
            int n = 0;
            foreach (var ci in instr)
            {
                if (freeColonistsGetter != null && ci.Calls(freeColonistsGetter))
                {
                    var repl = new CodeInstruction(OpCodes.Call, allRealFreeColonistsM);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    n++;
                }
                else yield return ci;
            }
            if (n == 0) Log.Error(FullCust10.Log10 + "WorkRecord.Sample: no FreeColonists read found");
        }

        static void PreRelationsCountInto(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !FullCust3.NeedsRealPlayerOverride())
                return;
            var tf = FullSemiRandomResearch.TechFaction();
            if (tf != null)
            {
                FullCust3.Push(null, tf);
                __state = true;
            }
        }

        static void FinRelationsCountInto(bool __state)
        {
            if (__state)
                FullCust3.Pop(null);
        }

        static bool IsFreeColonistAnyPlayer(Pawn p)
        {
            if (p == null) return false;
            if (!MP.IsInMultiplayer) return p.IsFreeColonist;
            return Track2SMF.IsRealPlayerFaction(p.Faction) && p.RaceProps != null && p.RaceProps.Humanlike
                && !p.IsSubhuman && !p.IsSlave && p.HostFaction == null;
        }

        static bool IsPrisonerOfAnyPlayer(Pawn p)
        {
            if (p == null) return false;
            if (!MP.IsInMultiplayer) return p.IsPrisonerOfColony;
            return p.IsPrisoner && Track2SMF.IsRealPlayerFaction(p.HostFaction);
        }

        static bool IsSlaveOfAnyPlayer(Pawn p)
        {
            if (p == null) return false;
            if (!MP.IsInMultiplayer) return p.IsSlaveOfColony;
            return p.IsSlave && Track2SMF.IsRealPlayerFaction(p.Faction);
        }

        static IEnumerable<CodeInstruction> TrIdeoCountInto(IEnumerable<CodeInstruction> instr)
        {
            int n = 0;
            foreach (var ci in instr)
            {
                MethodInfo repl = null;
                if (isFreeColonistGetter != null && ci.Calls(isFreeColonistGetter)) repl = isFreeColonistAnyM;
                else if (isPrisonerGetter != null && ci.Calls(isPrisonerGetter)) repl = isPrisonerAnyM;
                else if (isSlaveGetter != null && ci.Calls(isSlaveGetter)) repl = isSlaveAnyM;

                if (repl != null)
                {
                    var call = new CodeInstruction(OpCodes.Call, repl);
                    call.labels.AddRange(ci.labels);
                    call.blocks.AddRange(ci.blocks);
                    yield return call;
                    n++;
                }
                else yield return ci;
            }
            if (n == 0) Log.Error(FullCust10.Log10 + "IdeoligionRecord.CountInto: no colonist/prisoner/slave property reads found");
        }
    }

    /// <summary>Visit Settlements (ninagoblin.visitsettlements): DropFoodPodsForSettlements filters pawns with a lambda p => ... !HostileTo(p.Faction, Faction.OfPlayer) run from the
    /// world component tick (spectator). No Map in the closure: its Pawn argument is spawned on the settlement map, so the read becomes the player faction visiting p.Map
    /// (FullVisitRaidCu3.VisitorFaction, else a player caravan on the tile, else OfPlayer). TriggerRaidEvent keeps the push of FullVisitRaidCu3 (which now also
    /// falls back to the caravan owner).</summary>
    [MpCompatFor("ninagoblin.visitsettlements")]
    class FullVisitDropFoodLambda
    {
        static readonly MethodInfo forPawnM = AccessTools.Method(typeof(FullCust10), nameof(FullCust10.ForPawnMap));

        public FullVisitDropFoodLambda(ModContentPack mod)
        {
            var host = AccessTools.TypeByName("VS_WorldComponent_SettlementEvents");
            if (host == null) { Log.Error(FullCust10.Log10 + "Visit Settlements: VS_WorldComponent_SettlementEvents not found"); return; }
            int n = 0;
            foreach (var nt in host.GetNestedTypes(AccessTools.all))
                foreach (var m in nt.GetMethods(AccessTools.allDeclared))
                {
                    var ps = m.GetParameters();
                    if (m.IsStatic || ps.Length != 1 || ps[0].ParameterType != typeof(Pawn) || m.ReturnType != typeof(bool)) continue;
                    if (!PatchProcessor.GetCurrentInstructions(m).Any(i => i.Calls(FullCust3.OfPlayerGetter))) continue;
                    MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(FullVisitDropFoodLambda), nameof(Tr)));
                    n++;
                }
            if (n == 0) Log.Error(FullCust10.Log10 + "Visit Settlements: no Pawn lambda reading Faction.OfPlayer found");
            else Log.Message(FullCust10.Log10 + "Visit Settlements: " + n + " pawn lambda OfPlayer read -> map visitor registered");
        }

        static IEnumerable<CodeInstruction> Tr(IEnumerable<CodeInstruction> instr)
        {
            foreach (var ci in instr)
            {
                if (ci.Calls(FullCust3.OfPlayerGetter))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_1);
                    load.labels.AddRange(ci.labels); ci.labels.Clear();
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, forPawnM);
                }
                else yield return ci;
            }
        }
    }
}
