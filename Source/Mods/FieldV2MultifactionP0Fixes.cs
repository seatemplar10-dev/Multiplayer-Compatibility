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

namespace Multiplayer.Compat
{
    // =========================================================================
    // Wave C1 — Class 3 Multifaction P0 (12 root bugs / 13 files) + Class 3 P1
    // (36 rows) + ImperialKnights DrawPos/Ideo + MedicWarcasket + WarcasketHangar
    // =========================================================================
    internal static class FieldV2MfUtil
    {
        internal const string Tag = "[MPCompat - FieldV2MF] ";

        internal static readonly MethodInfo MOfPlayerGetter =
            AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        internal static readonly MethodInfo MIsPlayerFactionMp =
            AccessTools.Method(typeof(FieldV2MfUtil), nameof(IsPlayerFactionMp));
        internal static readonly MethodInfo MThingDrawPosGetter =
            AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        internal static readonly MethodInfo MDeterministicPos =
            AccessTools.Method(typeof(FieldV2MfUtil), nameof(DeterministicPos));
        internal static readonly MethodInfo MFreeColonistsGetter =
            AccessTools.PropertyGetter(typeof(MapPawns), nameof(MapPawns.FreeColonists));

        internal static bool IsPlayerFactionMp(Faction f)
        {
            if (!MP.IsInMultiplayer)
                return f == Faction.OfPlayer;
            return FieldV2NewModsUtil.IsRealPlayer(f);
        }

        internal static Vector3 DeterministicPos(Thing t)
        {
            if (t == null) return Vector3.zero;
            if (!MP.IsInMultiplayer) return t.DrawPos;
            return t.Position.ToVector3Shifted();
        }

        internal static Faction ResolveMapOrVisitorPlayer(Map map)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            if (map != null && FieldV2NewModsUtil.IsRealPlayer(map.ParentFaction))
                return map.ParentFaction;
            if (map != null)
            {
                var vis = FullVisitRaidCu3.VisitorFaction(map);
                if (FieldV2NewModsUtil.IsRealPlayer(vis)) return vis;
                var tile = FullCust10.TileOwner(map);
                if (FieldV2NewModsUtil.IsRealPlayer(tile)) return tile;
            }
            var cur = Faction.OfPlayerSilentFail;
            if (FieldV2NewModsUtil.IsRealPlayer(cur)) return cur;
            return FullCust3.LowestRealPlayer();
        }

        internal static Faction ResolveVisitorFirstPlayer(Map map)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            if (map != null)
            {
                var vis = FullVisitRaidCu3.VisitorFaction(map);
                if (FieldV2NewModsUtil.IsRealPlayer(vis)) return vis;
                var tile = FullCust10.TileOwner(map);
                if (FieldV2NewModsUtil.IsRealPlayer(tile)) return tile;
                if (FieldV2NewModsUtil.IsRealPlayer(map.ParentFaction))
                    return map.ParentFaction;
            }
            return FullCust3.LowestRealPlayer();
        }

        internal static List<Faction> RealPlayerFactionsOnMap(Map map, Type filterPawnType = null)
        {
            var result = new List<Faction>();
            if (map?.mapPawns == null) return result;
            var spawned = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < spawned.Count; i++)
            {
                var p = spawned[i];
                if (p == null || p.Dead) continue;
                if (filterPawnType != null && !filterPawnType.IsInstanceOfType(p)) continue;
                var f = p.Faction;
                if (FieldV2NewModsUtil.IsRealPlayer(f) && !result.Contains(f))
                    result.Add(f);
            }
            result.Sort((a, b) => a.loadID.CompareTo(b.loadID));
            return result;
        }

        internal static bool HasCallTo(MethodBase method, MethodInfo target)
        {
            if (method == null || target == null || method.IsAbstract || method.ContainsGenericParameters)
                return false;
            try
            {
                var instrs = PatchProcessor.GetOriginalInstructions(method);
                for (int i = 0; i < instrs.Count; i++)
                    if (instrs[i].Calls(target))
                        return true;
            }
            catch { }
            return false;
        }

        internal static bool HasDrawPosCall(MethodBase method)
        {
            if (method == null || method.IsAbstract || method.ContainsGenericParameters)
                return false;
            try
            {
                var instrs = PatchProcessor.GetOriginalInstructions(method);
                for (int i = 0; i < instrs.Count; i++)
                    if (IsDrawPosCall(instrs[i]))
                        return true;
            }
            catch { }
            return false;
        }

        internal static bool IsDrawPosCall(CodeInstruction ci)
        {
            if (ci.Calls(MThingDrawPosGetter)) return true;
            if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt)
                && ci.operand is MethodInfo mi
                && mi.Name == "get_DrawPos"
                && mi.GetParameters().Length == 0
                && mi.DeclaringType != null
                && typeof(Thing).IsAssignableFrom(mi.DeclaringType))
                return true;
            return false;
        }

        internal static IEnumerable<CodeInstruction> TranspileOfPlayerEqualityMp(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var list = new List<CodeInstruction>(instructions);
            int matched = 0;
            for (int i = 0; i + 1 < list.Count; i++)
            {
                if (!list[i].Calls(MOfPlayerGetter)) continue;
                var next = list[i + 1];
                if (next.opcode == OpCodes.Ceq)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MIsPlayerFactionMp;
                    next.opcode = OpCodes.Nop;
                    next.operand = null;
                    matched++;
                }
                else if (next.opcode == OpCodes.Beq || next.opcode == OpCodes.Beq_S)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MIsPlayerFactionMp;
                    next.opcode = next.opcode == OpCodes.Beq ? OpCodes.Brtrue : OpCodes.Brtrue_S;
                    matched++;
                }
                else if (next.opcode == OpCodes.Bne_Un || next.opcode == OpCodes.Bne_Un_S)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MIsPlayerFactionMp;
                    next.opcode = next.opcode == OpCodes.Bne_Un ? OpCodes.Brfalse : OpCodes.Brfalse_S;
                    matched++;
                }
            }
            if (matched == 0)
                Log.Warning($"{Tag}TranspileOfPlayerEqualityMp matched 0 sites in {__originalMethod?.DeclaringType?.FullName}:{__originalMethod?.Name}");
            return list;
        }

        internal static IEnumerable<CodeInstruction> TranspileDrawPosMp(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var list = new List<CodeInstruction>(instructions);
            int matched = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (!IsDrawPosCall(list[i])) continue;
                list[i].opcode = OpCodes.Call;
                list[i].operand = MDeterministicPos;
                matched++;
            }
            if (matched == 0)
                Log.Warning($"{Tag}TranspileDrawPosMp matched 0 sites in {__originalMethod?.DeclaringType?.FullName}:{__originalMethod?.Name}");
            return list;
        }

        internal static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }

        internal static void PrePushMapComponentMapOwner(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            var owner = ResolveMapOrVisitorPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        internal static void PrePushMapComponentVisitorOwner(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            var owner = ResolveVisitorFirstPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        internal static void PrePushJobDriverPawnOwner(JobDriver __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.pawn == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__instance.pawn.Faction, __instance.pawn.MapHeld, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        internal static void PrePushThingCompParentOwner(ThingComp __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.parent == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__instance.parent.Faction, __instance.parent.MapHeld, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        internal static int PatchJobDriverMakeNewToilsLambdas(Type driverType, string label)
        {
            if (driverType == null) return 0;
            int patched = 0;
            var fin = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FinPopOwner));

            foreach (var m in AccessTools.GetDeclaredMethods(driverType))
            {
                if (!m.Name.Contains("MakeNewToils") || !HasCallTo(m, MOfPlayerGetter)) continue;
                MpCompat.harmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(FieldV2MfUtil), nameof(PrePushJobDriverPawnOwner)),
                    finalizer: fin);
                patched++;
            }

            foreach (var nt in driverType.GetNestedTypes(AccessTools.all))
            {
                FieldInfo thisField = null;
                foreach (var f in nt.GetFields(AccessTools.all))
                    if (!f.IsStatic && driverType.IsAssignableFrom(f.FieldType)) { thisField = f; break; }
                if (thisField == null) continue;
                foreach (var m in AccessTools.GetDeclaredMethods(nt))
                {
                    if (!m.Name.Contains("MakeNewToils") || !HasCallTo(m, MOfPlayerGetter)) continue;
                    ClosureThisFields[m] = thisField;
                    MpCompat.harmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(FieldV2MfUtil), nameof(PrePushClosureJobDriverOwner)),
                        finalizer: fin);
                    patched++;
                }
            }

            if (patched == 0)
                Log.Warning($"{Tag}{label}: no MakeNewToils lambda calling Faction.OfPlayer found on {driverType.FullName}");
            return patched;
        }

        private static readonly Dictionary<MethodBase, FieldInfo> ClosureThisFields = new Dictionary<MethodBase, FieldInfo>();

        private static void PrePushClosureJobDriverOwner(object __instance, MethodBase __originalMethod, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null || __originalMethod == null) return;
            if (!ClosureThisFields.TryGetValue(__originalMethod, out var fThis)) return;
            if (fThis.GetValue(__instance) is JobDriver drv && drv.pawn != null)
            {
                bool pushed = FieldV2NewModsUtil.TryPushOwner(drv.pawn.Faction, drv.pawn.MapHeld, out var pushedMap);
                __state = (pushed, pushedMap);
            }
        }
    }

    // =========================================================================
    // 1. lee4733.tyranid (P0-1)
    //    Harmony_PawnGroupMaker_MinWealthGate:GetMap — never read Find.CurrentMap
    // =========================================================================
    [MpCompatFor("lee4733.tyranid")]
    public class FieldV2MfTyranid
    {
        private const string Tag = "[MPCompat - FieldV2MF Tyranid] ";

        public FieldV2MfTyranid(ModContentPack mod)
        {
            try
            {
                var gateType = AccessTools.TypeByName("TyranidMod.Harmony_PawnGroupMaker_MinWealthGate");
                var mGetMap = gateType == null ? null : AccessTools.DeclaredMethod(gateType, "GetMap", new[] { typeof(PawnGroupMakerParms) });
                if (Track2SMF.Patch(mGetMap, typeof(FieldV2MfTyranid), prefix: nameof(PreGetMap), label: "Tyranid MinWealthGate:GetMap"))
                    Log.Message(Tag + "patched Harmony_PawnGroupMaker_MinWealthGate:GetMap (1 target).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreGetMap(PawnGroupMakerParms __0, ref Map __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = null;
            if (__0 != null && Find.Maps != null && (int)__0.tile >= 0)
            {
                for (int i = 0; i < Find.Maps.Count; i++)
                {
                    var m = Find.Maps[i];
                    if (m != null && m.Tile == __0.tile)
                    {
                        __result = m;
                        break;
                    }
                }
            }
            return false;
        }
    }

    // =========================================================================
    // 2. vanillaexpanded.gravship (P0-2, P0-3, P1-10)
    //    - TakeoffEnded_Patch: Prefix owner push + ShouldHaveKeepMapUI & AbandonTile transpilers
    //    - LandingEnded_Patch: AbortEnemyTurretFiringStates owner push
    //    - MaintenanceAndDeterioration_MapComponent: AverageMaintenanceForEngine owner push
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship")]
    public class FieldV2MfVanillaGravship
    {
        private const string Tag = "[MPCompat - FieldV2MF VGE] ";
        private static FieldInfo fTakeoffClosureMap;

        public FieldV2MfVanillaGravship(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfVanillaGravship);
                var fin = new HarmonyMethod(me, nameof(FinPopOwner));
                var trEq = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp));
                int patched = 0;

                // P0-2: WorldComponent_GravshipController_TakeoffEnded_Patch
                var takeoffType = AccessTools.TypeByName("VanillaGravshipExpanded.WorldComponent_GravshipController_TakeoffEnded_Patch");
                if (takeoffType != null)
                {
                    var mPrefix = AccessTools.DeclaredMethod(takeoffType, "Prefix", new[] { typeof(WorldComponent_GravshipController) });
                    if (mPrefix != null)
                    {
                        h.Patch(mPrefix,
                            prefix: new HarmonyMethod(me, nameof(PreTakeoffEndedPatch)) { priority = Priority.First },
                            finalizer: fin);
                        patched++;
                    }
                    else Log.Warning(Tag + "TakeoffEnded_Patch:Prefix not found");

                    var mShouldKeep = AccessTools.DeclaredMethod(takeoffType, "ShouldHaveKeepMapUI", new[] { typeof(MapParent) });
                    if (mShouldKeep != null)
                    {
                        h.Patch(mShouldKeep, transpiler: trEq);
                        patched++;
                    }
                    else Log.Warning(Tag + "TakeoffEnded_Patch:ShouldHaveKeepMapUI not found");

                    MethodInfo mAbandonTile = null;
                    foreach (var nested in takeoffType.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(nested))
                        {
                            if (!m.IsStatic && m.ReturnType == typeof(void) && m.GetParameters().Length == 0 && m.Name.Contains("g__AbandonTile"))
                            {
                                mAbandonTile = m;
                                break;
                            }
                        }
                        if (mAbandonTile != null) break;
                    }
                    if (mAbandonTile != null)
                    {
                        foreach (var f in mAbandonTile.DeclaringType.GetFields(AccessTools.all))
                            if (!f.IsStatic && f.FieldType == typeof(Map)) { fTakeoffClosureMap = f; break; }
                        h.Patch(mAbandonTile,
                            prefix: fTakeoffClosureMap != null ? new HarmonyMethod(me, nameof(PreAbandonTileOwner)) { priority = Priority.First } : null,
                            transpiler: trEq,
                            finalizer: fTakeoffClosureMap != null ? fin : null);
                        patched++;
                    }
                    else Log.Warning(Tag + "TakeoffEnded_Patch AbandonTile local function not found");
                }

                // P0-3: WorldComponent_GravshipController_LandingEnded_Patch:AbortEnemyTurretFiringStates
                var landingType = AccessTools.TypeByName("VanillaGravshipExpanded.WorldComponent_GravshipController_LandingEnded_Patch");
                var mAbort = landingType == null ? null : AccessTools.DeclaredMethod(landingType, "AbortEnemyTurretFiringStates", new[] { typeof(Gravship) });
                if (mAbort != null)
                {
                    h.Patch(mAbort,
                        prefix: new HarmonyMethod(me, nameof(PreAbortEnemyTurrets)),
                        finalizer: fin);
                    patched++;
                }
                else Log.Warning(Tag + "LandingEnded_Patch:AbortEnemyTurretFiringStates not found");

                // P1-10: MaintenanceAndDeterioration_MapComponent:AverageMaintenanceForEngine
                var maintType = AccessTools.TypeByName("VanillaGravshipExpanded.MaintenanceAndDeterioration_MapComponent");
                var mAvg = maintType == null ? null : AccessTools.DeclaredMethod(maintType, "AverageMaintenanceForEngine", new[] { typeof(Building_GravEngine) });
                if (mAvg != null)
                {
                    h.Patch(mAvg,
                        prefix: new HarmonyMethod(me, nameof(PreAverageMaintenance)),
                        finalizer: fin);
                    patched++;
                }
                else Log.Warning(Tag + "MaintenanceAndDeterioration_MapComponent:AverageMaintenanceForEngine not found");

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreTakeoffEndedPatch(WorldComponent_GravshipController __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null) return;
            Map map = __0.map;
            Faction owner = null;
            if (map != null && FieldV2NewModsUtil.IsRealPlayer(map.ParentFaction))
                owner = map.ParentFaction;
            if (owner == null && __0.gravship?.Engine != null && FieldV2NewModsUtil.IsRealPlayer(__0.gravship.Engine.Faction))
                owner = __0.gravship.Engine.Faction;
            if (owner == null)
                owner = FieldV2MfUtil.ResolveVisitorFirstPlayer(map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreAbandonTileOwner(object __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null || fTakeoffClosureMap == null) return;
            var map = fTakeoffClosureMap.GetValue(__instance) as Map;
            if (map == null || !FieldV2NewModsUtil.IsRealPlayer(map.ParentFaction)) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(map.ParentFaction, map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreAbortEnemyTurrets(Gravship __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0?.Engine == null) return;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(__0.Engine.Faction)
                ? __0.Engine.Faction
                : FieldV2MfUtil.ResolveMapOrVisitorPlayer(__0.Engine.Map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __0.Engine.Map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreAverageMaintenance(MapComponent __instance, Building_GravEngine __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null) return;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(__0.Faction)
                ? __0.Faction
                : FieldV2MfUtil.ResolveMapOrVisitorPlayer(__instance?.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance?.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 3. vanillaexpanded.vaeroy (P0-4)
    //    ThoughtWorker_CraneThought reads per-map ownedCranesInMap_backup in MP;
    //    clear StaticCollectionsClass.ownedCranesInMap on load/reset.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vaeroy")]
    public class FieldV2MfVaeRoyal
    {
        private const string Tag = "[MPCompat - FieldV2MF VAERoy] ";
        private static Type tMapCompCranes;
        private static FieldInfo fOwnedCranesBackup;
        private static FieldInfo fStaticOwnedCranes;

        public FieldV2MfVaeRoyal(ModContentPack mod)
        {
            try
            {
                tMapCompCranes = AccessTools.TypeByName("VanillaAnimalsExpandedRoyal.MapComponent_Cranes");
                var tThought = AccessTools.TypeByName("VanillaAnimalsExpandedRoyal.ThoughtWorker_CraneThought");
                var tStatic = AccessTools.TypeByName("VanillaAnimalsExpandedRoyal.StaticCollectionsClass");
                fOwnedCranesBackup = tMapCompCranes == null ? null : AccessTools.Field(tMapCompCranes, "ownedCranesInMap_backup");
                fStaticOwnedCranes = tStatic == null ? null : AccessTools.Field(tStatic, "ownedCranesInMap");

                int patched = 0;
                var mThought = tThought == null ? null : AccessTools.DeclaredMethod(tThought, "CurrentStateInternal", new[] { typeof(Pawn) });
                if (mThought != null && tMapCompCranes != null && fOwnedCranesBackup != null)
                {
                    if (Track2SMF.Patch(mThought, typeof(FieldV2MfVaeRoyal), prefix: nameof(PreCraneThought), label: "VAERoy ThoughtWorker_CraneThought"))
                        patched++;
                }
                if (fStaticOwnedCranes != null)
                {
                    Track2SMF.RegisterReset(() => fStaticOwnedCranes.SetValue(null, 0));
                    patched++;
                }
                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreCraneThought(Pawn __0, ref ThoughtState __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0?.royalty == null || !__0.royalty.HasAnyTitleIn(Faction.OfEmpire))
            {
                __result = ThoughtState.Inactive;
                return false;
            }
            int cranes = 0;
            var map = __0.MapHeld;
            if (map != null && tMapCompCranes != null && fOwnedCranesBackup != null)
            {
                var comp = map.GetComponent(tMapCompCranes);
                if (comp != null)
                    cranes = (int)fOwnedCranesBackup.GetValue(comp);
            }
            __result = cranes >= 5 ? ThoughtState.ActiveDefault : ThoughtState.Inactive;
            return false;
        }
    }

    // =========================================================================
    // 4. gguake.grazingarea (P0-5)
    //    MapComponent_GrazingArea: prevent UI mutation of strayCache/huntedCache
    //    & expire ticks, resolve owner via PlayerFactionForTick.ForMap(map),
    //    reset expire ticks on load/FinalizeInit.
    // =========================================================================
    [MpCompatFor("gguake.grazingarea")]
    public class FieldV2MfGrazingArea
    {
        private const string Tag = "[MPCompat - FieldV2MF GrazingArea] ";
        private static Type tGrazing;
        private static FieldInfo fStrayCache, fStrayExpire, fHuntedCache, fHuntedExpire;

        private struct CacheGuardState
        {
            public bool pushed;
            public Map pushedMap;
            public bool uiSnap;
            public int origExpire;
            public IList origItems;
        }

        public FieldV2MfGrazingArea(ModContentPack mod)
        {
            try
            {
                tGrazing = AccessTools.TypeByName("GrazingArea.MapComponent_GrazingArea");
                if (tGrazing == null) { Log.Warning(Tag + "MapComponent_GrazingArea not found"); return; }

                fStrayCache = AccessTools.Field(tGrazing, "strayCache");
                fStrayExpire = AccessTools.Field(tGrazing, "strayCacheExpireTick");
                fHuntedCache = AccessTools.Field(tGrazing, "huntedCache");
                fHuntedExpire = AccessTools.Field(tGrazing, "huntedCacheExpireTick");

                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfGrazingArea);
                int patched = 0;

                var mStray = AccessTools.DeclaredMethod(tGrazing, "GetStrayAnimals", Type.EmptyTypes);
                if (mStray != null && fStrayCache != null && fStrayExpire != null)
                {
                    h.Patch(mStray,
                        prefix: new HarmonyMethod(me, nameof(PreGetStray)),
                        postfix: new HarmonyMethod(me, nameof(PostCloneStrayUi)),
                        finalizer: new HarmonyMethod(me, nameof(FinRestoreStray)));
                    patched++;
                }

                var mHunted = AccessTools.DeclaredMethod(tGrazing, "GetHuntedPairs", Type.EmptyTypes);
                if (mHunted != null && fHuntedCache != null && fHuntedExpire != null)
                {
                    h.Patch(mHunted,
                        prefix: new HarmonyMethod(me, nameof(PreGetHunted)),
                        postfix: new HarmonyMethod(me, nameof(PostCloneHuntedUi)),
                        finalizer: new HarmonyMethod(me, nameof(FinRestoreHunted)));
                    patched++;
                }

                var mFinalize = AccessTools.DeclaredMethod(tGrazing, "FinalizeInit", Type.EmptyTypes);
                if (mFinalize != null)
                {
                    h.Patch(mFinalize, postfix: new HarmonyMethod(me, nameof(PostResetCaches)));
                    patched++;
                }

                var mExpose = AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.ExposeData), Type.EmptyTypes);
                if (mExpose != null)
                {
                    h.Patch(mExpose, postfix: new HarmonyMethod(me, nameof(PostExposeResetCaches)));
                    patched++;
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static IList CloneList(IList src, Type listType)
        {
            var copy = (IList)Activator.CreateInstance(listType);
            if (src != null)
            {
                for (int i = 0; i < src.Count; i++)
                    copy.Add(src[i]);
            }
            return copy;
        }

        private static void PreGetStray(MapComponent __instance, out CacheGuardState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            var owner = PlayerFactionForTick.ForMap(__instance.map);
            __state.pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out __state.pushedMap);
            if (MP.InInterface)
            {
                __state.uiSnap = true;
                __state.origExpire = (int)fStrayExpire.GetValue(__instance);
                __state.origItems = CloneList(fStrayCache.GetValue(__instance) as IList, fStrayCache.FieldType);
                fStrayExpire.SetValue(__instance, -1);
            }
        }

        private static void PostCloneStrayUi(ref List<Pawn> __result, CacheGuardState __state)
        {
            if (__state.uiSnap && __result != null)
                __result = new List<Pawn>(__result);
        }

        private static Exception FinRestoreStray(MapComponent __instance, CacheGuardState __state, Exception __exception)
        {
            if (__state.uiSnap && __instance != null)
            {
                if (fStrayCache.GetValue(__instance) is IList cur)
                {
                    cur.Clear();
                    if (__state.origItems != null)
                        for (int i = 0; i < __state.origItems.Count; i++) cur.Add(__state.origItems[i]);
                }
                fStrayExpire.SetValue(__instance, __state.origExpire);
            }
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.pushedMap);
            return __exception;
        }

        private static void PreGetHunted(MapComponent __instance, out CacheGuardState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            var owner = PlayerFactionForTick.ForMap(__instance.map);
            __state.pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out __state.pushedMap);
            if (MP.InInterface)
            {
                __state.uiSnap = true;
                __state.origExpire = (int)fHuntedExpire.GetValue(__instance);
                __state.origItems = CloneList(fHuntedCache.GetValue(__instance) as IList, fHuntedCache.FieldType);
                fHuntedExpire.SetValue(__instance, -1);
            }
        }

        private static void PostCloneHuntedUi(ref object __result, CacheGuardState __state)
        {
            if (__state.uiSnap && __result is IList list)
                __result = CloneList(list, fHuntedCache.FieldType);
        }

        private static Exception FinRestoreHunted(MapComponent __instance, CacheGuardState __state, Exception __exception)
        {
            if (__state.uiSnap && __instance != null)
            {
                if (fHuntedCache.GetValue(__instance) is IList cur)
                {
                    cur.Clear();
                    if (__state.origItems != null)
                        for (int i = 0; i < __state.origItems.Count; i++) cur.Add(__state.origItems[i]);
                }
                fHuntedExpire.SetValue(__instance, __state.origExpire);
            }
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.pushedMap);
            return __exception;
        }

        private static void ResetInstance(MapComponent comp)
        {
            if (comp == null) return;
            fStrayExpire?.SetValue(comp, -1);
            fHuntedExpire?.SetValue(comp, -1);
            if (fStrayCache?.GetValue(comp) is IList sc) sc.Clear();
            if (fHuntedCache?.GetValue(comp) is IList hc) hc.Clear();
        }

        private static void PostResetCaches(MapComponent __instance)
        {
            if (MP.IsInMultiplayer)
                ResetInstance(__instance);
        }

        private static void PostExposeResetCaches(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __instance.GetType() != tGrazing) return;
            if (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.PostLoadInit)
                ResetInstance(__instance);
        }
    }

    // =========================================================================
    // 5. mortstrudel.mortideology (P0-6)
    //    MI_LeaderAnarchyThoughtWorker & MI_Thought_ElectionsRequiredWorker:
    //    guard p.Ideo + IsRealPlayer(p.Faction), block UI StageOutput mutation,
    //    reset statics on load.
    // =========================================================================
    [MpCompatFor("mortstrudel.mortideology")]
    public class FieldV2MfMortsIdeology
    {
        private const string Tag = "[MPCompat - FieldV2MF MortsIdeologies] ";
        private static FieldInfo fStageOutput, fLeaderElectedness;
        private static MethodInfo mGetLastElectionTime, mGetHasLeader, mElectedLeader, mGetLeaderRankNumber;
        private static FieldInfo fDefElectionsReq, fDefLeaderMonarchy, fDefLeaderDictatorship;

        public FieldV2MfMortsIdeology(ModContentPack mod)
        {
            try
            {
                var tAnarchy = AccessTools.TypeByName("MortsIdeologies.MI_LeaderAnarchyThoughtWorker");
                var tElections = AccessTools.TypeByName("MortsIdeologies.MI_Thought_ElectionsRequiredWorker");
                var tLeaderTracker = AccessTools.TypeByName("MortsIdeologies.MI_WorldComponent_LeaderTracker");
                var tElectionWorker = AccessTools.TypeByName("RimWorld.MI_RitualOutcomeEffectWorker_Election");
                var tDefOf = AccessTools.TypeByName("MortsIdeologies.InternalDefOf");

                fStageOutput = tElections == null ? null : AccessTools.Field(tElections, "StageOutput");
                fLeaderElectedness = tAnarchy == null ? null : AccessTools.Field(tAnarchy, "LeaderElectedness");
                mGetLastElectionTime = tElectionWorker == null ? null : AccessTools.DeclaredMethod(tElectionWorker, "GetLastElectionTime", Type.EmptyTypes);
                mGetHasLeader = tLeaderTracker == null ? null : AccessTools.DeclaredMethod(tLeaderTracker, "GetHasLeader", Type.EmptyTypes);
                mElectedLeader = tLeaderTracker == null ? null : AccessTools.DeclaredMethod(tLeaderTracker, "ElectedLeader", Type.EmptyTypes);
                mGetLeaderRankNumber = tLeaderTracker == null ? null : AccessTools.DeclaredMethod(tLeaderTracker, "GetLeaderRankNumber", Type.EmptyTypes);
                fDefElectionsReq = tDefOf == null ? null : AccessTools.Field(tDefOf, "MI_Elections_Required");
                fDefLeaderMonarchy = tDefOf == null ? null : AccessTools.Field(tDefOf, "MI_LeaderMonarchy");
                fDefLeaderDictatorship = tDefOf == null ? null : AccessTools.Field(tDefOf, "MI_LeaderDictatorship");

                int patched = 0;
                var me = typeof(FieldV2MfMortsIdeology);

                var mAnarchy = tAnarchy == null ? null : AccessTools.DeclaredMethod(tAnarchy, "ShouldHaveThought", new[] { typeof(Pawn) });
                if (mAnarchy != null && mGetHasLeader != null && mElectedLeader != null && mGetLastElectionTime != null && mGetLeaderRankNumber != null)
                {
                    if (Track2SMF.Patch(mAnarchy, me, prefix: nameof(PreAnarchyThought), label: "MortsIdeologies MI_LeaderAnarchyThoughtWorker"))
                        patched++;
                }

                var mElections = tElections == null ? null : AccessTools.DeclaredMethod(tElections, "ShouldHaveThought", new[] { typeof(Pawn) });
                if (mElections != null && mGetHasLeader != null && mElectedLeader != null && mGetLastElectionTime != null)
                {
                    if (Track2SMF.Patch(mElections, me, prefix: nameof(PreElectionsThought), label: "MortsIdeologies MI_Thought_ElectionsRequiredWorker"))
                        patched++;
                }

                Track2SMF.RegisterReset(() =>
                {
                    fStageOutput?.SetValue(null, 0);
                    fLeaderElectedness?.SetValue(null, 0);
                });
                patched++;

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static int ComputeElectionStage()
        {
            int lastElection = (int)mGetLastElectionTime.Invoke(null, null);
            bool elected = (bool)mElectedLeader.Invoke(null, null);
            int ticks = Find.TickManager?.TicksGame ?? 0;
            bool within60d = ticks - lastElection < 3600000;
            bool within90d = ticks - lastElection < 5400000;
            if (elected && within90d)
                return within60d ? 0 : 1;
            return 2;
        }

        private static bool PreElectionsThought(Pawn __0, ref ThoughtState __result)
        {
            if (!MP.IsInMultiplayer) return true;
            bool hasLeader = (bool)mGetHasLeader.Invoke(null, null);
            bool isRealPlayerColonist = __0 != null
                && FieldV2NewModsUtil.IsRealPlayer(__0.Faction)
                && __0.RaceProps != null
                && __0.RaceProps.Humanlike
                && (!__0.IsSlave || (__0.guest != null && __0.guest.SlaveIsSecure))
                && !__0.IsSubhuman;
            if (!isRealPlayerColonist || !hasLeader)
            {
                if (!MP.InInterface) fStageOutput?.SetValue(null, -1);
                __result = ThoughtState.Inactive;
                return false;
            }
            int stage = ComputeElectionStage();
            if (!MP.InInterface) fStageOutput?.SetValue(null, stage);
            __result = ThoughtState.ActiveAtStage(stage);
            return false;
        }

        private static bool PreAnarchyThought(Pawn __0, ref ThoughtState __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || __0.Ideo == null || !FieldV2NewModsUtil.IsRealPlayer(__0.Faction))
            {
                __result = ThoughtState.Inactive;
                return false;
            }
            Ideo ideo = __0.Ideo;
            bool hasLeader = (bool)mGetHasLeader.Invoke(null, null);
            int stage;
            if (!hasLeader)
            {
                stage = 0;
            }
            else
            {
                var defElec = fDefElectionsReq?.GetValue(null) as PreceptDef;
                var defMon = fDefLeaderMonarchy?.GetValue(null) as PreceptDef;
                var defDict = fDefLeaderDictatorship?.GetValue(null) as PreceptDef;
                if (defElec != null && ideo.HasPrecept(defElec))
                {
                    stage = ComputeElectionStage() == 0 ? 1 : 2;
                }
                else if ((defMon != null && ideo.HasPrecept(defMon) && (int)mGetLeaderRankNumber.Invoke(null, null) > 0)
                    || (defDict != null && ideo.HasPrecept(defDict)))
                {
                    stage = 3;
                }
                else
                {
                    stage = 2;
                }
            }
            __result = ThoughtState.ActiveAtStage(stage);
            return false;
        }
    }

    // =========================================================================
    // 6. toxicbuckle565.imperialknightsoftherim (P0-7, P0-8, P0-9, Class 1D
    //    KnightSeek/KnightHangar/KnightModules/SpiritUtil, Class 3 P1-18..21)
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    public class FieldV2MfImperialKnights
    {
        private const string Tag = "[MPCompat - FieldV2MF ImperialKnights] ";

        private static Type tVehiclePawn, tHangar;
        private static PropertyInfo pVehicleDef, pVehicleDrafted, pStowedKnight, pHangarGeoAllDefs;
        private static MethodInfo mClassFor, mColonyHasKnight, mPawnsFirst;
        private static FieldInfo fIdeoAt, fIdeoHas, fDropWarActiveWaves, fDropWarFaction, fDropWarNextTick;

        [ThreadStatic] private static bool inPawnsFirstLoop;
        [ThreadStatic] private static bool inHeliosLoop;

        public FieldV2MfImperialKnights(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfImperialKnights);
                var finLocal = new HarmonyMethod(me, nameof(FinPopOwner));
                var finUtil = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.FinPopOwner));
                var trEq = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp));
                var trDraw = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileDrawPosMp));
                int patched = 0;

                tVehiclePawn = AccessTools.TypeByName("Vehicles.VehiclePawn");
                pVehicleDef = tVehiclePawn == null ? null : AccessTools.Property(tVehiclePawn, "VehicleDef");
                pVehicleDrafted = tVehiclePawn == null ? null : AccessTools.Property(tVehiclePawn, "Drafted");

                var tLoadout = AccessTools.TypeByName("LIK.KnightLoadout");
                mClassFor = tLoadout == null ? null : AccessTools.DeclaredMethod(tLoadout, "ClassFor");

                tHangar = AccessTools.TypeByName("LIK.Building_KnightHangar");
                pStowedKnight = tHangar == null ? null : AccessTools.Property(tHangar, "StowedKnight");

                var tHangarGeo = AccessTools.TypeByName("LIK.HangarGeo");
                pHangarGeoAllDefs = tHangarGeo == null ? null : AccessTools.Property(tHangarGeo, "AllDefs");

                // 6a) P0-7 & P0-8: IdeoKnights:ColonyHasKnight + ThoughtWorker_Precept_HouseKnights*
                var tIdeoKnights = AccessTools.TypeByName("LIK.IdeoKnights");
                if (tIdeoKnights != null)
                {
                    fIdeoAt = AccessTools.Field(tIdeoKnights, "at");
                    fIdeoHas = AccessTools.Field(tIdeoKnights, "has");
                    mColonyHasKnight = AccessTools.DeclaredMethod(tIdeoKnights, "ColonyHasKnight", Type.EmptyTypes);
                    if (mColonyHasKnight != null)
                    {
                        h.Patch(mColonyHasKnight, prefix: new HarmonyMethod(me, nameof(PreColonyHasKnight)));
                        patched++;
                    }
                    Track2SMF.RegisterReset(() =>
                    {
                        fIdeoAt?.SetValue(null, -99999);
                        fIdeoHas?.SetValue(null, false);
                    });
                    patched++;
                }

                var tTwHouse = AccessTools.TypeByName("LIK.ThoughtWorker_Precept_HouseKnights");
                var mTwHouse = tTwHouse == null ? null : AccessTools.DeclaredMethod(tTwHouse, "ShouldHaveThought", new[] { typeof(Pawn) });
                if (mTwHouse != null && mColonyHasKnight != null)
                {
                    h.Patch(mTwHouse, prefix: new HarmonyMethod(me, nameof(PreHouseKnightsThought)));
                    patched++;
                }

                var tTwHouseOnly = AccessTools.TypeByName("LIK.ThoughtWorker_Precept_HouseKnightsOnly");
                var mTwHouseOnly = tTwHouseOnly == null ? null : AccessTools.DeclaredMethod(tTwHouseOnly, "ShouldHaveThought", new[] { typeof(Pawn) });
                if (mTwHouseOnly != null && mColonyHasKnight != null)
                {
                    h.Patch(mTwHouseOnly, prefix: new HarmonyMethod(me, nameof(PreHouseKnightsOnlyThought)));
                    patched++;
                }

                // 6b) P0-9 & Class 1D Row 117: MapComponent_KnightSeek (DrawPos + Multifaction)
                var tSeek = AccessTools.TypeByName("LIK.MapComponent_KnightSeek");
                if (tSeek != null)
                {
                    int drawPatched = 0;
                    foreach (var m in AccessTools.GetDeclaredMethods(tSeek))
                    {
                        if (!FieldV2MfUtil.HasDrawPosCall(m)) continue;
                        h.Patch(m, transpiler: trDraw);
                        drawPatched++;
                        patched++;
                    }
                    foreach (var nt in tSeek.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(nt))
                        {
                            if (!FieldV2MfUtil.HasDrawPosCall(m)) continue;
                            h.Patch(m, transpiler: trDraw);
                            drawPatched++;
                            patched++;
                        }
                    }
                    if (drawPatched == 0)
                        Log.Warning(Tag + "MapComponent_KnightSeek: 0 DrawPos methods found!");

                    foreach (var mn in new[] { "IsAIKnight", "HoldForShot", "MapComponentTick", "Run", "FindTarget", "InFormation", "FriendInLine" })
                    {
                        var m = AccessTools.DeclaredMethod(tSeek, mn);
                        if (m != null)
                        {
                            h.Patch(m, transpiler: trEq);
                            patched++;
                        }
                        else Log.Warning($"{Tag}MapComponent_KnightSeek:{mn} not found");
                    }

                    var mRun = AccessTools.DeclaredMethod(tSeek, "Run");
                    if (mRun != null)
                    {
                        h.Patch(mRun, prefix: new HarmonyMethod(me, nameof(PreKnightSeekRun)), finalizer: finLocal);
                        patched++;
                    }
                    var mNote = AccessTools.DeclaredMethod(tSeek, "NoteKnights");
                    if (mNote != null)
                    {
                        h.Patch(mNote, prefix: new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.PrePushMapComponentVisitorOwner)), finalizer: finUtil);
                        patched++;
                    }
                    var mFollow = AccessTools.DeclaredMethod(tSeek, "FollowSquad");
                    if (mFollow != null)
                    {
                        h.Patch(mFollow, prefix: new HarmonyMethod(me, nameof(PreKnightSeekFollowSquad)), finalizer: finLocal);
                        patched++;
                    }
                    mPawnsFirst = AccessTools.DeclaredMethod(tSeek, "PawnsFirst", Type.EmptyTypes);
                    if (mPawnsFirst != null)
                    {
                        h.Patch(mPawnsFirst, prefix: new HarmonyMethod(me, nameof(PrePawnsFirst)));
                        patched++;
                    }
                    var mPlanForm = AccessTools.DeclaredMethod(tSeek, "PlanFormation");
                    if (mPlanForm != null)
                    {
                        h.Patch(mPlanForm, prefix: new HarmonyMethod(me, nameof(PrePlanFormation)), finalizer: finLocal);
                        patched++;
                    }
                }

                // 6c) Class 1D Row 114: Building_KnightHangar (FindDockedKnight & Complete)
                if (tHangar != null)
                {
                    var mFindDocked = AccessTools.DeclaredMethod(tHangar, "FindDockedKnight", Type.EmptyTypes);
                    if (mFindDocked != null)
                    {
                        h.Patch(mFindDocked, prefix: new HarmonyMethod(me, nameof(PrePushThingOwner)), finalizer: finLocal);
                        patched++;
                    }
                    var mComplete = AccessTools.DeclaredMethod(tHangar, "Complete", new[] { typeof(Pawn), typeof(bool) });
                    if (mComplete != null)
                    {
                        h.Patch(mComplete, prefix: new HarmonyMethod(me, nameof(PreHangarComplete)), finalizer: finLocal);
                        patched++;
                    }
                }

                // 6d) Class 1D Row 116: KnightModules:Intercept DrawPos
                var tModules = AccessTools.TypeByName("LIK.KnightModules");
                var mIntercept = tModules == null ? null : AccessTools.DeclaredMethod(tModules, "Intercept");
                if (mIntercept != null)
                {
                    h.Patch(mIntercept, transpiler: trDraw);
                    patched++;
                }

                // 6e) Class 1D Row 118: SpiritUtil (NoHangarYet, Sullen, LostMitigation, Feedback)
                var tSpirit = AccessTools.TypeByName("LIK.SpiritUtil");
                if (tSpirit != null)
                {
                    var pNoHangar = AccessTools.PropertyGetter(tSpirit, "NoHangarYet");
                    if (pNoHangar != null)
                    {
                        h.Patch(pNoHangar, prefix: new HarmonyMethod(me, nameof(PreSpiritNoHangarYet)) { priority = Priority.First });
                        patched++;
                    }
                    var mSullen = AccessTools.DeclaredMethod(tSpirit, "Sullen");
                    if (mSullen != null)
                    {
                        h.Patch(mSullen, prefix: new HarmonyMethod(me, nameof(PreSpiritSullen)) { priority = Priority.First }, finalizer: finLocal);
                        patched++;
                    }
                    var mLost = AccessTools.DeclaredMethod(tSpirit, "LostMitigation");
                    if (mLost != null)
                    {
                        h.Patch(mLost, prefix: new HarmonyMethod(me, nameof(PreSpiritLostMitigation)), finalizer: finLocal);
                        patched++;
                    }
                    var mFeedback = AccessTools.DeclaredMethod(tSpirit, "Feedback");
                    if (mFeedback != null)
                    {
                        h.Patch(mFeedback, transpiler: trEq);
                        patched++;
                    }
                }

                // 6f) Class 3 P1-18: MapComponent_DropZoneWar
                var tDropWar = AccessTools.TypeByName("LIK.MapComponent_DropZoneWar");
                if (tDropWar != null)
                {
                    fDropWarFaction = AccessTools.Field(tDropWar, "faction");
                    fDropWarActiveWaves = AccessTools.Field(tDropWar, "wavesLeft");
                    fDropWarNextTick = AccessTools.Field(tDropWar, "nextTick");

                    var mStart = AccessTools.DeclaredMethod(tDropWar, "Start");
                    if (mStart != null)
                    {
                        h.Patch(mStart, prefix: new HarmonyMethod(me, nameof(PreDropZoneWarStart)), finalizer: finLocal);
                        patched++;
                    }
                    var mTick = AccessTools.DeclaredMethod(tDropWar, "MapComponentTick", Type.EmptyTypes);
                    if (mTick != null)
                    {
                        h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(PreDropZoneWarTick)), finalizer: finLocal);
                        patched++;
                    }
                }

                // 6g) Class 3 P1-19: MapComponent_DropHorn:EnemyBase
                var tDropHorn = AccessTools.TypeByName("LIK.MapComponent_DropHorn");
                var mEnemyBase = tDropHorn == null ? null : AccessTools.DeclaredMethod(tDropHorn, "EnemyBase", new[] { typeof(Map) });
                if (mEnemyBase != null)
                {
                    h.Patch(mEnemyBase, prefix: new HarmonyMethod(me, nameof(PreDropHornEnemyBase)), finalizer: finLocal);
                    patched++;
                }

                // 6h) Class 3 P1-20: MapComponent_HeliosIntercept (runs BEFORE Field1wHeliosIntercept Priority.First!)
                var tHelios = AccessTools.TypeByName("LIK.MapComponent_HeliosIntercept");
                if (tHelios != null)
                {
                    var mTick = AccessTools.DeclaredMethod(tHelios, "MapComponentTick", Type.EmptyTypes);
                    if (mTick != null)
                    {
                        h.Patch(mTick,
                            prefix: new HarmonyMethod(me, nameof(PreHeliosTickMultifaction)) { priority = Priority.First + 50 },
                            finalizer: finLocal);
                        patched++;
                    }
                    foreach (var nt in tHelios.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(nt))
                        {
                            if (!FieldV2MfUtil.HasDrawPosCall(m)) continue;
                            h.Patch(m, transpiler: trDraw);
                            patched++;
                        }
                    }
                }

                // 6i) Class 3 P1-21: MapComponent_KnightVanguard:MapComponentTick
                var tVanguard = AccessTools.TypeByName("LIK.MapComponent_KnightVanguard");
                var mVanTick = tVanguard == null ? null : AccessTools.DeclaredMethod(tVanguard, "MapComponentTick", Type.EmptyTypes);
                if (mVanTick != null)
                {
                    h.Patch(mVanTick, prefix: new HarmonyMethod(me, nameof(PreKnightVanguardTick)), finalizer: finLocal);
                    patched++;
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool ComputeColonyHasKnight(Faction f)
        {
            if (!FieldV2NewModsUtil.IsRealPlayer(f)) return false;

            if (tVehiclePawn != null && pVehicleDef != null && mClassFor != null)
            {
                var alive = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive;
                for (int i = 0; i < alive.Count; i++)
                {
                    var p = alive[i];
                    if (p == null || p.Faction != f || !tVehiclePawn.IsInstanceOfType(p)) continue;
                    var vdef = pVehicleDef.GetValue(p);
                    if (vdef != null && mClassFor.Invoke(null, new[] { vdef }) != null)
                        return true;
                }
            }

            if (Find.Maps != null && tHangar != null && pStowedKnight != null && pHangarGeoAllDefs != null)
            {
                if (pHangarGeoAllDefs.GetValue(null) is IList defs)
                {
                    for (int m = 0; m < Find.Maps.Count; m++)
                    {
                        var lister = Find.Maps[m]?.listerThings;
                        if (lister == null) continue;
                        for (int d = 0; d < defs.Count; d++)
                        {
                            if (defs[d] is not ThingDef td) continue;
                            var things = lister.ThingsOfDef(td);
                            for (int i = 0; i < things.Count; i++)
                            {
                                var t = things[i];
                                if (t != null && t.Faction == f && tHangar.IsInstanceOfType(t) && pStowedKnight.GetValue(t) != null)
                                    return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        private static bool PreColonyHasKnight(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            var f = Faction.OfPlayerSilentFail;
            if (!FieldV2NewModsUtil.IsRealPlayer(f))
            {
                __result = false;
                return false;
            }
            __result = ComputeColonyHasKnight(f);
            return false;
        }

        private static bool PreHouseKnightsThought(Pawn __0, ref ThoughtState __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || !FieldV2NewModsUtil.IsRealPlayer(__0.Faction))
            {
                __result = ThoughtState.Inactive;
                return false;
            }
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__0.Faction, __0.MapHeld, out var pushedMap);
            try
            {
                bool has = (bool)mColonyHasKnight.Invoke(null, null);
                __result = ThoughtState.ActiveAtStage(has ? 1 : 0);
            }
            finally
            {
                FieldV2NewModsUtil.SafePop(pushed, pushedMap);
            }
            return false;
        }

        private static bool PreHouseKnightsOnlyThought(Pawn __0, ref ThoughtState __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || !FieldV2NewModsUtil.IsRealPlayer(__0.Faction))
            {
                __result = ThoughtState.Inactive;
                return false;
            }
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__0.Faction, __0.MapHeld, out var pushedMap);
            try
            {
                bool has = (bool)mColonyHasKnight.Invoke(null, null);
                __result = has ? ThoughtState.ActiveAtStage(0) : ThoughtState.Inactive;
            }
            finally
            {
                FieldV2NewModsUtil.SafePop(pushed, pushedMap);
            }
            return false;
        }

        private static void PreKnightSeekRun(MapComponent __instance, Thing __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            Faction owner = (__0 != null && FieldV2NewModsUtil.IsRealPlayer(__0.Faction))
                ? __0.Faction
                : FieldV2MfUtil.ResolveVisitorFirstPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreKnightSeekFollowSquad(MapComponent __instance, Thing __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null || !FieldV2NewModsUtil.IsRealPlayer(__0.Faction)) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__0.Faction, __instance?.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static bool PrePawnsFirst(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || inPawnsFirstLoop || __instance?.map == null || mPawnsFirst == null) return true;
            var factions = FieldV2MfUtil.RealPlayerFactionsOnMap(__instance.map, tVehiclePawn);
            if (factions.Count == 0) return false;

            inPawnsFirstLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(factions[i], __instance.map, out var pushedMap);
                    try { mPawnsFirst.Invoke(__instance, null); }
                    finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
                }
            }
            finally { inPawnsFirstLoop = false; }
            return false;
        }

        private static void PrePlanFormation(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            Faction chosen = null;
            if (tVehiclePawn != null && pVehicleDrafted != null)
            {
                var factions = FieldV2MfUtil.RealPlayerFactionsOnMap(__instance.map, tVehiclePawn);
                for (int i = 0; i < factions.Count; i++)
                {
                    int draftedCount = 0;
                    var list = __instance.map.mapPawns.SpawnedPawnsInFaction(factions[i]);
                    for (int j = 0; j < list.Count; j++)
                    {
                        var p = list[j];
                        if (tVehiclePawn.IsInstanceOfType(p) && !p.Dead && !p.Downed && (bool)pVehicleDrafted.GetValue(p))
                            draftedCount++;
                    }
                    if (draftedCount >= 2) { chosen = factions[i]; break; }
                }
            }
            chosen ??= FieldV2MfUtil.ResolveMapOrVisitorPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(chosen, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PrePushThingOwner(Thing __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__instance.Faction, __instance.MapHeld, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreHangarComplete(Thing __instance, Pawn __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null) return;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(__0?.Faction) ? __0.Faction : __instance.Faction;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.MapHeld, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static bool PreSpiritNoHangarYet(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            var pf = Faction.OfPlayerSilentFail;
            if (!FieldV2NewModsUtil.IsRealPlayer(pf))
            {
                __result = true;
                return false;
            }
            bool hasHangar = false;
            var maps = Find.Maps;
            var defs = pHangarGeoAllDefs?.GetValue(null) as IList;
            if (maps != null && defs != null)
            {
                for (int m = 0; m < maps.Count && !hasHangar; m++)
                {
                    var lister = maps[m]?.listerThings;
                    if (lister == null) continue;
                    for (int d = 0; d < defs.Count && !hasHangar; d++)
                    {
                        if (defs[d] is not ThingDef td) continue;
                        var things = lister.ThingsOfDef(td);
                        for (int t = 0; t < things.Count; t++)
                        {
                            if (things[t]?.Faction == pf) { hasHangar = true; break; }
                        }
                    }
                }
            }
            __result = !hasHangar;
            return false;
        }

        private static void PreSpiritSullen(Thing __1, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __1 == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__1.Faction, __1.MapHeld, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreSpiritLostMitigation(Pawn __0, Thing __1, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(__0?.Faction) ? __0.Faction : __1?.Faction;
            Map map = __1?.Map ?? __0?.MapHeld;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreDropZoneWarStart(Map __0, Thing __1, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(__1?.Faction)
                ? __1.Faction
                : FieldV2MfUtil.ResolveVisitorFirstPlayer(__0);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __0, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreDropZoneWarTick(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null || Find.TickManager == null) return;
            if (fDropWarFaction == null || fDropWarActiveWaves == null || fDropWarNextTick == null) return;
            if (fDropWarFaction.GetValue(__instance) == null
                || (int)fDropWarActiveWaves.GetValue(__instance) <= 0
                || Find.TickManager.TicksGame < (int)fDropWarNextTick.GetValue(__instance))
                return;
            var owner = FieldV2MfUtil.ResolveVisitorFirstPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreDropHornEnemyBase(Map __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null) return;
            var owner = FieldV2MfUtil.ResolveVisitorFirstPlayer(__0);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __0, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static bool PreHeliosTickMultifaction(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || inHeliosLoop || __instance?.map == null || Find.TickManager == null) return true;
            if (Find.TickManager.TicksGame % 30 != 0) return true;

            var factions = FieldV2MfUtil.RealPlayerFactionsOnMap(__instance.map, tVehiclePawn);
            if (factions.Count == 0) return true;
            if (factions.Count == 1)
            {
                bool pushed = FieldV2NewModsUtil.TryPushOwner(factions[0], __instance.map, out var pushedMap);
                __state = (pushed, pushedMap);
                return true;
            }

            inHeliosLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(factions[i], __instance.map, out var pushedMap);
                    try { __instance.MapComponentTick(); }
                    finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
                }
            }
            finally { inHeliosLoop = false; }
            return false;
        }

        private static void PreKnightVanguardTick(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null || Find.TickManager == null) return;
            if (Find.TickManager.TicksGame % 120 != 0) return;
            var owner = FieldV2MfUtil.ResolveMapOrVisitorPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 7. forti.rimfeast (P0-10)
    //    GameComponent_FeastState: push case/map/caravan owner faction around
    //    all FeastCase/tick/pending helpers + ResolveAwayFeast + ambush lambda.
    // =========================================================================
    [MpCompatFor("forti.rimfeast")]
    public class FieldV2MfRimFeast
    {
        private const string Tag = "[MPCompat - FieldV2MF RimFeast] ";

        private static FieldInfo fCaseMap, fCurrent, fColony, fMisfortuneMap;
        private static FieldInfo fCaravans, fRaids, fReveals, fWards, fWeddings;
        private static FieldInfo fCaravanMap, fCaravanFireTick;
        private static FieldInfo fRaidMap, fRaidFireTick;
        private static FieldInfo fRevealMap, fRevealFireTick;
        private static FieldInfo fWardWard, fWardHouse, fWardMap, fWardReturnTick;
        private static FieldInfo fWedColonist, fWedSpot;
        private static FieldInfo fAmbushCaravan;
        private static MethodInfo mTickCaravans, mTickRaids, mTickReveals, mTickWards, mTickWeddings;
        [ThreadStatic] private static bool inPerItemTick;

        private static readonly string[] FeastCaseArg0Methods =
        {
            "HostileHouse", "SpawnCortege", "SpawnGrandCortege", "Blame",
            "ApplyGrandOutcome", "ResolveGrandBetrayal", "TurnOnHost", "LaunchAttackWave",
            "TryPoison", "CheckPoisonSymptoms", "Expose", "ResolveBetrayal",
            "StartColonistLord", "SummonColonists", "TryProposal", "TryWed",
            "PickRequest", "ResolveBedRequest", "ApplyOutcome", "CoupleStillOn",
            "SeatHall", "TryWeddingExtras", "StartSpeech", "Toss",
            "DiedInSocialFight", "BestGiftArt", "CloseFeast"
        };

        private static readonly string[] CurrentCaseMethods =
        {
            "AcceptRequest", "RefuseRequest", "AcceptProposal",
            "ProposalPending", "RequestPending", "OrderSlaughter"
        };

        private static readonly string[] MapArg0Methods =
        {
            "GiftStoreCell", "ColonistsWithFoodPoisoning", "BouquetHeldOn"
        };

        public FieldV2MfRimFeast(ModContentPack mod)
        {
            try
            {
                var tState = AccessTools.TypeByName("RimFeast.GameComponent_FeastState");
                var tCase = AccessTools.TypeByName("RimFeast.FeastCase");
                if (tState == null || tCase == null)
                {
                    Log.Warning(Tag + "GameComponent_FeastState or FeastCase not found");
                    return;
                }

                fCaseMap = AccessTools.Field(tCase, "map");
                fCurrent = AccessTools.Field(tState, "current");
                fColony = AccessTools.Field(tState, "colony");
                fMisfortuneMap = AccessTools.Field(tState, "misfortuneMap");
                fCaravans = AccessTools.Field(tState, "caravans");
                fRaids = AccessTools.Field(tState, "raids");
                fReveals = AccessTools.Field(tState, "reveals");
                fWards = AccessTools.Field(tState, "wards");
                fWeddings = AccessTools.Field(tState, "weddings");

                var tCar = AccessTools.TypeByName("RimFeast.PendingCaravan");
                fCaravanMap = tCar == null ? null : AccessTools.Field(tCar, "map");
                fCaravanFireTick = tCar == null ? null : AccessTools.Field(tCar, "fireTick");

                var tRaid = AccessTools.TypeByName("RimFeast.PendingRaid");
                fRaidMap = tRaid == null ? null : AccessTools.Field(tRaid, "map");
                fRaidFireTick = tRaid == null ? null : AccessTools.Field(tRaid, "fireTick");

                var tRev = AccessTools.TypeByName("RimFeast.PendingReveal");
                fRevealMap = tRev == null ? null : AccessTools.Field(tRev, "map");
                fRevealFireTick = tRev == null ? null : AccessTools.Field(tRev, "fireTick");

                var tWard = AccessTools.TypeByName("RimFeast.PendingWard");
                fWardWard = tWard == null ? null : AccessTools.Field(tWard, "ward");
                fWardHouse = tWard == null ? null : AccessTools.Field(tWard, "house");
                fWardMap = tWard == null ? null : AccessTools.Field(tWard, "map");
                fWardReturnTick = tWard == null ? null : AccessTools.Field(tWard, "returnTick");

                var tWed = AccessTools.TypeByName("RimFeast.PendingWedding");
                fWedColonist = tWed == null ? null : AccessTools.Field(tWed, "colonist");
                fWedSpot = tWed == null ? null : AccessTools.Field(tWed, "spot");

                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfRimFeast);
                var fin = new HarmonyMethod(me, nameof(FinPopOwner));
                int patched = 0;

                // 1) All FeastCase arg-0 helpers
                var preCase = new HarmonyMethod(me, nameof(PreFeastCaseArg0));
                for (int i = 0; i < FeastCaseArg0Methods.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(tState, FeastCaseArg0Methods[i]);
                    if (m != null) { h.Patch(m, prefix: preCase, finalizer: fin); patched++; }
                    else Log.Warning($"{Tag}GameComponent_FeastState:{FeastCaseArg0Methods[i]} not found");
                }

                // 2) Current-case callbacks
                var preCur = new HarmonyMethod(me, nameof(PreCurrentCase));
                for (int i = 0; i < CurrentCaseMethods.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(tState, CurrentCaseMethods[i]);
                    if (m != null) { h.Patch(m, prefix: preCur, finalizer: fin); patched++; }
                }

                // 3) Map arg-0 helpers
                var preMap = new HarmonyMethod(me, nameof(PreMapArg0));
                for (int i = 0; i < MapArg0Methods.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(tState, MapArg0Methods[i]);
                    if (m != null) { h.Patch(m, prefix: preMap, finalizer: fin); patched++; }
                }

                // 4) StartColonyFeast(Thing spot, ...)
                var mStartCol = AccessTools.DeclaredMethod(tState, "StartColonyFeast", new[] { typeof(Thing), typeof(int), typeof(Pawn) });
                if (mStartCol != null)
                {
                    h.Patch(mStartCol, prefix: new HarmonyMethod(me, nameof(PreThingArg0Map)), finalizer: fin);
                    patched++;
                }

                // 5) Tick* helpers + ReturnWard
                var tickPairs = new (string name, string prefix)[]
                {
                    ("TickColony", nameof(PreTickColony)),
                    ("TickMisfortunes", nameof(PreTickMisfortunes)),
                    ("ReturnWard", nameof(PreReturnWard)),
                    ("TickAwayInvites", nameof(PreTickAwayInvites)),
                };
                for (int i = 0; i < tickPairs.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(tState, tickPairs[i].name);
                    if (m != null)
                    {
                        h.Patch(m, prefix: new HarmonyMethod(me, tickPairs[i].prefix), finalizer: fin);
                        patched++;
                    }
                    else Log.Warning($"{Tag}GameComponent_FeastState:{tickPairs[i].name} not found");
                }

                // 5b) Per-item owner-pushed list ticks (each pending item runs under its own owner faction)
                mTickCaravans = AccessTools.DeclaredMethod(tState, "TickCaravans", Type.EmptyTypes);
                if (mTickCaravans != null && fCaravans != null)
                {
                    h.Patch(mTickCaravans, prefix: new HarmonyMethod(me, nameof(PreTickCaravans)));
                    patched++;
                }
                else Log.Warning(Tag + "GameComponent_FeastState:TickCaravans not found");

                mTickRaids = AccessTools.DeclaredMethod(tState, "TickRaids", Type.EmptyTypes);
                if (mTickRaids != null && fRaids != null)
                {
                    h.Patch(mTickRaids, prefix: new HarmonyMethod(me, nameof(PreTickRaids)));
                    patched++;
                }
                else Log.Warning(Tag + "GameComponent_FeastState:TickRaids not found");

                mTickReveals = AccessTools.DeclaredMethod(tState, "TickReveals", Type.EmptyTypes);
                if (mTickReveals != null && fReveals != null)
                {
                    h.Patch(mTickReveals, prefix: new HarmonyMethod(me, nameof(PreTickReveals)));
                    patched++;
                }
                else Log.Warning(Tag + "GameComponent_FeastState:TickReveals not found");

                mTickWards = AccessTools.DeclaredMethod(tState, "TickWards", Type.EmptyTypes);
                if (mTickWards != null && fWards != null)
                {
                    h.Patch(mTickWards, prefix: new HarmonyMethod(me, nameof(PreTickWards)));
                    patched++;
                }
                else Log.Warning(Tag + "GameComponent_FeastState:TickWards not found");

                mTickWeddings = AccessTools.DeclaredMethod(tState, "TickWeddings", Type.EmptyTypes);
                if (mTickWeddings != null && fWeddings != null)
                {
                    h.Patch(mTickWeddings, prefix: new HarmonyMethod(me, nameof(PreTickWeddings)));
                    patched++;
                }
                else Log.Warning(Tag + "GameComponent_FeastState:TickWeddings not found");

                // 6) ResolveAwayFeast(Caravan, Settlement) + AwayOutcome_Ambush long-event lambda
                var mAway = AccessTools.DeclaredMethod(tState, "ResolveAwayFeast", new[] { typeof(Caravan), typeof(Settlement) });
                if (mAway != null)
                {
                    h.Patch(mAway, prefix: new HarmonyMethod(me, nameof(PreResolveAwayFeast)), finalizer: fin);
                    patched++;
                }

                foreach (var nt in tState.GetNestedTypes(AccessTools.all))
                {
                    FieldInfo carField = null;
                    foreach (var f in nt.GetFields(AccessTools.all))
                        if (!f.IsStatic && f.FieldType == typeof(Caravan)) { carField = f; break; }
                    if (carField == null) continue;
                    foreach (var m in AccessTools.GetDeclaredMethods(nt))
                    {
                        if (!m.IsStatic && m.Name.Contains("AwayOutcome_Ambush") && m.ReturnType == typeof(void) && m.GetParameters().Length == 0)
                        {
                            fAmbushCaravan = carField;
                            h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreAmbushLambda)), finalizer: fin);
                            patched++;
                            break;
                        }
                    }
                    if (fAmbushCaravan != null) break;
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PushMapOwner(Map map, out (bool pushed, Map map) state)
        {
            state = default;
            if (!MP.IsInMultiplayer) return;
            var owner = FieldV2MfUtil.ResolveMapOrVisitorPlayer(map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pushedMap);
            state = (pushed, pushedMap);
        }

        private static void PreFeastCaseArg0(object __0, out (bool pushed, Map map) __state)
        {
            var map = (__0 != null && fCaseMap != null) ? fCaseMap.GetValue(__0) as Map : null;
            PushMapOwner(map, out __state);
        }

        private static void PreCurrentCase(object __instance, out (bool pushed, Map map) __state)
        {
            var c = (__instance != null && fCurrent != null) ? fCurrent.GetValue(__instance) : null;
            var map = (c != null && fCaseMap != null) ? fCaseMap.GetValue(c) as Map : null;
            PushMapOwner(map, out __state);
        }

        private static void PreMapArg0(Map __0, out (bool pushed, Map map) __state)
            => PushMapOwner(__0, out __state);

        private static void PreThingArg0Map(Thing __0, out (bool pushed, Map map) __state)
            => PushMapOwner(__0?.Map, out __state);

        private static void PreTickColony(object __instance, out (bool pushed, Map map) __state)
        {
            var c = (__instance != null && fColony != null) ? fColony.GetValue(__instance) : null;
            var map = (c != null && fCaseMap != null) ? fCaseMap.GetValue(c) as Map : null;
            PushMapOwner(map, out __state);
        }

        private static void PreTickMisfortunes(object __instance, out (bool pushed, Map map) __state)
        {
            var map = (__instance != null && fMisfortuneMap != null) ? fMisfortuneMap.GetValue(__instance) as Map : null;
            PushMapOwner(map, out __state);
        }

        private static bool RunPerItemListTick(
            object inst,
            FieldInfo fList,
            MethodInfo mTick,
            Func<object, int, bool> shouldProcess,
            Func<object, (Faction owner, Map map)> resolveOwner,
            bool stopOnCurrentCreated = false)
        {
            if (!MP.IsInMultiplayer || inPerItemTick || inst == null || fList == null || mTick == null)
                return true;
            if (fList.GetValue(inst) is not IList origList || origList.Count == 0)
                return false;

            int now = Find.TickManager?.TicksGame ?? 0;
            if (shouldProcess != null)
            {
                bool any = false;
                for (int i = origList.Count - 1; i >= 0; i--)
                {
                    if (shouldProcess(origList[i], now))
                    {
                        any = true;
                        break;
                    }
                }
                if (!any) return false;
            }

            int n = origList.Count;
            var snapshot = new object[n];
            var kept = new bool[n];
            for (int i = 0; i < n; i++)
            {
                snapshot[i] = origList[i];
                kept[i] = true;
            }

            var added = new List<object>();
            var single = (IList)Activator.CreateInstance(origList.GetType());
            inPerItemTick = true;
            try
            {
                fList.SetValue(inst, single);
                for (int i = n - 1; i >= 0; i--)
                {
                    var item = snapshot[i];
                    if (shouldProcess != null && !shouldProcess(item, now))
                        continue;

                    single.Clear();
                    single.Add(item);

                    var (owner, map) = resolveOwner(item);
                    bool wasCurrentNull = stopOnCurrentCreated && fCurrent != null && fCurrent.GetValue(inst) == null;
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pushedMap);
                    try
                    {
                        mTick.Invoke(inst, null);
                    }
                    finally
                    {
                        FieldV2NewModsUtil.SafePop(pushed, pushedMap);
                        bool stillThere = false;
                        for (int j = 0; j < single.Count; j++)
                        {
                            var elem = single[j];
                            if (!stillThere && (ReferenceEquals(elem, item)
                                || (item != null && item.GetType().IsValueType && item.Equals(elem))))
                            {
                                stillThere = true;
                            }
                            else
                            {
                                added.Add(elem);
                            }
                        }
                        kept[i] = stillThere;
                    }

                    if (wasCurrentNull && fCurrent.GetValue(inst) != null)
                        break;
                }
            }
            finally
            {
                origList.Clear();
                for (int i = 0; i < n; i++)
                {
                    if (kept[i])
                        origList.Add(snapshot[i]);
                }
                for (int i = 0; i < added.Count; i++)
                {
                    origList.Add(added[i]);
                }
                fList.SetValue(inst, origList);
                inPerItemTick = false;
            }
            return false;
        }

        private static bool IsItemTickDue(object item, FieldInfo fTick, int now)
            => item == null || fTick == null || now >= (int)fTick.GetValue(item);

        private static bool ShouldProcessWard(object item, int now)
        {
            if (item == null) return true;
            var ward = fWardWard?.GetValue(item) as Pawn;
            if (ward == null || ward.Dead) return true;
            var house = fWardHouse?.GetValue(item) as Faction;
            if (house == null || house.defeated) return true;
            return fWardReturnTick == null || now >= (int)fWardReturnTick.GetValue(item);
        }

        private static (Faction owner, Map map) ResolveMapItemOwner(object item, FieldInfo fMap)
        {
            var map = (item != null && fMap != null) ? fMap.GetValue(item) as Map : null;
            return (FieldV2MfUtil.ResolveMapOrVisitorPlayer(map), map);
        }

        private static (Faction owner, Map map) ResolveWeddingOwner(object item)
        {
            if (item == null) return (FullCust3.LowestRealPlayer(), null);
            var col = fWedColonist?.GetValue(item) as Pawn;
            var spot = fWedSpot?.GetValue(item) as Thing;
            var map = col?.MapHeld ?? spot?.Map;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(col?.Faction)
                ? col.Faction
                : FieldV2MfUtil.ResolveMapOrVisitorPlayer(map);
            return (owner, map);
        }

        private static bool PreTickCaravans(object __instance)
            => RunPerItemListTick(
                __instance,
                fCaravans,
                mTickCaravans,
                (item, now) => IsItemTickDue(item, fCaravanFireTick, now),
                item => ResolveMapItemOwner(item, fCaravanMap));

        private static bool PreTickRaids(object __instance)
            => RunPerItemListTick(
                __instance,
                fRaids,
                mTickRaids,
                (item, now) => IsItemTickDue(item, fRaidFireTick, now),
                item => ResolveMapItemOwner(item, fRaidMap));

        private static bool PreTickReveals(object __instance)
            => RunPerItemListTick(
                __instance,
                fReveals,
                mTickReveals,
                (item, now) => IsItemTickDue(item, fRevealFireTick, now),
                item => ResolveMapItemOwner(item, fRevealMap));

        private static bool PreTickWards(object __instance)
            => RunPerItemListTick(
                __instance,
                fWards,
                mTickWards,
                ShouldProcessWard,
                item => ResolveMapItemOwner(item, fWardMap));

        private static void PreReturnWard(object __0, out (bool pushed, Map map) __state)
        {
            var map = (__0 != null && fWardMap != null) ? fWardMap.GetValue(__0) as Map : null;
            PushMapOwner(map, out __state);
        }

        private static bool PreTickWeddings(object __instance)
            => RunPerItemListTick(
                __instance,
                fWeddings,
                mTickWeddings,
                null,
                ResolveWeddingOwner,
                stopOnCurrentCreated: true);

        private static void PreTickAwayInvites(out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;
            var owner = FullCust3.LowestRealPlayer();
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, null, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreResolveAwayFeast(Caravan __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null) return;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(__0.Faction) ? __0.Faction : FullCust3.LowestRealPlayer();
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, null, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreAmbushLambda(object __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null || fAmbushCaravan == null) return;
            var car = fAmbushCaravan.GetValue(__instance) as Caravan;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(car?.Faction) ? car.Faction : FullCust3.LowestRealPlayer();
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, null, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 8. emitbreaker.mim.wh40k.core (P0-11, P1-22..31)
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    public class FieldV2MfMim40kCore
    {
        private const string Tag = "[MPCompat - FieldV2MF MIM40kCore] ";

        // P0-11 AssaultPodDrops
        private static Type tAssaultDrops;
        private static PropertyInfo pAssaultInstance;
        private static FieldInfo fPendingList, fPendingMap, fPendingPods;
        private static MethodInfo mDrop, mTargetParams, mIsDropCell;
        private static Game cachedAssaultGame;
        private static object cachedAssaultComp;

        // P1-22 Advancement
        [ThreadStatic] private static bool inAdvancementLoop;

        // P1-23 CultLeadership
        private static MethodInfo mPatriarchOf;

        // P1-25 MachineSpirits
        private static FieldInfo fAsleepTicks;
        private static MethodInfo mMsFactionEnabled;

        // P1-26 Subtlety
        private static FieldInfo fSubEncounters;

        // P1-27 FragdrillNetwork
        private static FieldInfo fFragOccupants;

        public FieldV2MfMim40kCore(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfMim40kCore);
                var finLocal = new HarmonyMethod(me, nameof(FinPopOwner));
                var finUtil = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.FinPopOwner));
                var trEq = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp));
                int patched = 0;

                // P0-11: GameComponent_AssaultPodDrops
                tAssaultDrops = AccessTools.TypeByName("MIM40kFactions.GameComponent_AssaultPodDrops");
                if (tAssaultDrops != null)
                {
                    pAssaultInstance = AccessTools.Property(tAssaultDrops, "Instance");
                    fPendingList = AccessTools.Field(tAssaultDrops, "pending");
                    var tPendingDrop = AccessTools.Inner(tAssaultDrops, "PendingDrop");
                    fPendingMap = tPendingDrop == null ? null : AccessTools.Field(tPendingDrop, "map");
                    fPendingPods = tPendingDrop == null ? null : AccessTools.Field(tPendingDrop, "pods");
                    mDrop = tPendingDrop == null ? null : AccessTools.DeclaredMethod(tAssaultDrops, "Drop", new[] { tPendingDrop, typeof(IntVec3) });
                    mTargetParams = AccessTools.DeclaredMethod(tAssaultDrops, "TargetParameters", Type.EmptyTypes);
                    mIsDropCell = AccessTools.DeclaredMethod(tAssaultDrops, "IsDropCell", new[] { typeof(IntVec3), typeof(Map) });

                    var mUpdate = AccessTools.DeclaredMethod(tAssaultDrops, "GameComponentUpdate", Type.EmptyTypes);
                    var mGcTick = AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentTick), Type.EmptyTypes);
                    if (mUpdate != null && mDrop != null && fPendingList != null && fPendingMap != null && fPendingPods != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncedAssaultPodDrop)).CancelIfAnyArgNull();
                        h.Patch(mUpdate, prefix: new HarmonyMethod(me, nameof(PreAssaultPodUpdate)) { priority = Priority.First });
                        h.Patch(mDrop, prefix: new HarmonyMethod(me, nameof(PreAssaultPodDrop)) { priority = Priority.First });
                        patched += 3;
                        if (mGcTick != null)
                        {
                            h.Patch(mGcTick, postfix: new HarmonyMethod(me, nameof(PostAssaultPodPruneTick)));
                            Track2SMF.RegisterReset(() => { cachedAssaultGame = null; cachedAssaultComp = null; });
                            patched++;
                        }
                    }
                    else Log.Warning(Tag + "GameComponent_AssaultPodDrops members incomplete");
                }

                // P1-22: GameComponent_Advancement
                var tAdv = AccessTools.TypeByName("MIM40kFactions.Advancement.GameComponent_Advancement");
                var mAdvTick = tAdv == null ? null : AccessTools.DeclaredMethod(tAdv, "GameComponentTick", Type.EmptyTypes);
                if (mAdvTick != null)
                {
                    h.Patch(mAdvTick, prefix: new HarmonyMethod(me, nameof(PreAdvancementTick)));
                    patched++;
                }

                // P1-23: GameComponent_CultLeadership
                var tCultLead = AccessTools.TypeByName("MIM40kFactions.GenestealerCult.GameComponent_CultLeadership");
                var tCultBroodUtil = AccessTools.TypeByName("MIM40kFactions.GenestealerCult.CultBrood");
                mPatriarchOf = tCultBroodUtil == null ? null : AccessTools.DeclaredMethod(tCultBroodUtil, "PatriarchOf", new[] { typeof(Map), typeof(Faction), typeof(string) });
                if (tCultLead != null)
                {
                    var mDied = AccessTools.DeclaredMethod(tCultLead, "Notify_PatriarchDied", new[] { typeof(Pawn), typeof(Pawn) });
                    if (mDied != null) { h.Patch(mDied, transpiler: trEq); patched++; }
                    var mTick = AccessTools.DeclaredMethod(tCultLead, "GameComponentTick", Type.EmptyTypes);
                    if (mTick != null) { h.Patch(mTick, transpiler: trEq); patched++; }
                    var mLiv = AccessTools.DeclaredMethod(tCultLead, "LivingPatriarch", new[] { typeof(string) });
                    if (mLiv != null && mPatriarchOf != null)
                    {
                        h.Patch(mLiv, prefix: new HarmonyMethod(me, nameof(PreLivingPatriarch)));
                        patched++;
                    }
                }

                // P1-24: ThoughtWorker_CultLeaderless
                var tTwCult = AccessTools.TypeByName("MIM40kFactions.GenestealerCult.ThoughtWorker_CultLeaderless");
                var mTwCult = tTwCult == null ? null : AccessTools.DeclaredMethod(tTwCult, "CurrentStateInternal", new[] { typeof(Pawn) });
                if (mTwCult != null) { h.Patch(mTwCult, transpiler: trEq); patched++; }

                // P1-25: GameComponent_MachineSpirits
                var tMs = AccessTools.TypeByName("MIM40kFactions.MachineSpirit.GameComponent_MachineSpirits");
                var tMsUtil = AccessTools.TypeByName("MIM40kFactions.MachineSpirit.MachineSpiritUtility");
                fAsleepTicks = tMs == null ? null : AccessTools.Field(tMs, "asleepTicks");
                mMsFactionEnabled = tMsUtil == null ? null : AccessTools.DeclaredMethod(tMsUtil, "FactionEnabled", new[] { typeof(Faction) });
                var mMsTick = tMs == null ? null : AccessTools.DeclaredMethod(tMs, "GameComponentTick", Type.EmptyTypes);
                if (mMsTick != null && fAsleepTicks != null && mMsFactionEnabled != null)
                {
                    h.Patch(mMsTick, prefix: new HarmonyMethod(me, nameof(PreMachineSpiritsTick)));
                    patched++;
                }

                // P1-26: GameComponent_Subtlety
                var tSub = AccessTools.TypeByName("MIM40kFactions.Subtlety.GameComponent_Subtlety");
                if (tSub != null)
                {
                    fSubEncounters = AccessTools.Field(tSub, "encounters");
                    var mHostile = AccessTools.DeclaredMethod(tSub, "Hostile", new[] { typeof(Pawn) });
                    if (mHostile != null)
                    {
                        h.Patch(mHostile, prefix: new HarmonyMethod(me, nameof(PreSubtletyHostile)));
                        patched++;
                    }
                    var mExposeEnc = AccessTools.DeclaredMethod(tSub, "ExposeEncounters", Type.EmptyTypes);
                    if (mExposeEnc != null && fSubEncounters != null)
                    {
                        h.Patch(mExposeEnc,
                            prefix: new HarmonyMethod(me, nameof(PreExposeEncounters)),
                            finalizer: new HarmonyMethod(me, nameof(FinExposeEncounters)));
                        patched++;
                    }
                }

                // P1-27: MapComponent_FragdrillNetwork
                var tFrag = AccessTools.TypeByName("MIM40kFactions.GenestealerCult.MapComponent_FragdrillNetwork");
                if (tFrag != null)
                {
                    fFragOccupants = AccessTools.Field(tFrag, "occupants");
                    var mUnload = AccessTools.DeclaredMethod(tFrag, "TryUnload");
                    if (mUnload != null) { h.Patch(mUnload, transpiler: trEq); patched++; }
                    var mEvac = AccessTools.DeclaredMethod(tFrag, "EvacuateBeforeMapRemoval", Type.EmptyTypes);
                    if (mEvac != null)
                    {
                        h.Patch(mEvac, prefix: new HarmonyMethod(me, nameof(PreFragdrillEvacuate)), finalizer: finLocal);
                        patched++;
                    }
                }

                // P1-28: MapComponent_CultBrood & IncidentWorker_CultUprising
                var tBrood = AccessTools.TypeByName("MIM40kFactions.GenestealerCult.MapComponent_CultBrood");
                if (tBrood != null)
                {
                    var preMap = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.PrePushMapComponentMapOwner));
                    var mHeld = AccessTools.DeclaredMethod(tBrood, "HeldCult");
                    if (mHeld != null) { h.Patch(mHeld, prefix: preMap, finalizer: finUtil); patched++; }
                    var mIsHeldBy = AccessTools.DeclaredMethod(tBrood, "IsHeldBy");
                    if (mIsHeldBy != null) { h.Patch(mIsHeldBy, prefix: preMap, finalizer: finUtil); patched++; }
                }
                var tUprising = AccessTools.TypeByName("MIM40kFactions.GenestealerCult.IncidentWorker_CultUprising");
                if (tUprising != null)
                {
                    var preParms = new HarmonyMethod(me, nameof(PreIncidentParmsMapOwner));
                    var mCanFire = AccessTools.DeclaredMethod(tUprising, "CanFireNowSub", new[] { typeof(IncidentParms) });
                    if (mCanFire != null) { h.Patch(mCanFire, prefix: preParms, finalizer: finLocal); patched++; }
                    var mExec = AccessTools.DeclaredMethod(tUprising, "TryExecuteWorker", new[] { typeof(IncidentParms) });
                    if (mExec != null) { h.Patch(mExec, prefix: preParms, finalizer: finLocal); patched++; }
                }

                // P1-29..31: JobGiver_AISelfDetonate, JobGiver_AIRemoteCharge, JobGiver_RemoteChargeDevice
                foreach (var tn in new[]
                {
                    "MIM40kFactions.JobGiver_AISelfDetonate",
                    "MIM40kFactions.RemoteCharge.JobGiver_AIRemoteCharge",
                    "MIM40kFactions.RemoteCharge.JobGiver_RemoteChargeDevice"
                })
                {
                    var t = AccessTools.TypeByName(tn);
                    var m = t == null ? null : AccessTools.DeclaredMethod(t, "TryGiveJob", new[] { typeof(Pawn) });
                    if (m != null) { h.Patch(m, transpiler: trEq); patched++; }
                    else Log.Warning($"{Tag}{tn}:TryGiveJob not found");
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static Faction ResolveAssaultPodOwner(object drop)
        {
            if (drop == null) return FullCust3.LowestRealPlayer();
            if (fPendingPods?.GetValue(drop) is List<ActiveTransporterInfo> pods)
            {
                for (int i = 0; i < pods.Count; i++)
                {
                    var container = pods[i]?.innerContainer;
                    if (container == null) continue;
                    for (int j = 0; j < container.Count; j++)
                    {
                        var t = container[j];
                        if (t != null && FieldV2NewModsUtil.IsRealPlayer(t.Faction))
                            return t.Faction;
                    }
                }
            }
            var map = fPendingMap?.GetValue(drop) as Map;
            return FieldV2MfUtil.ResolveMapOrVisitorPlayer(map);
        }

        private static object GetAssaultPodComp()
        {
            var game = Current.Game;
            if (game == null) return null;
            if (!ReferenceEquals(cachedAssaultGame, game) || cachedAssaultComp == null)
            {
                cachedAssaultGame = game;
                cachedAssaultComp = pAssaultInstance?.GetValue(null);
            }
            return cachedAssaultComp;
        }

        private static void PostAssaultPodPruneTick()
        {
            if (!MP.IsInMultiplayer || fPendingList == null || fPendingMap == null)
                return;
            var inst = GetAssaultPodComp();
            if (inst == null || fPendingList.GetValue(inst) is not IList pending || pending.Count == 0)
                return;

            var maps = Find.Maps;
            int i = 0;
            while (i < pending.Count)
            {
                object drop = pending[i];
                if (drop == null)
                {
                    pending.RemoveAt(i);
                    continue;
                }
                Map map = fPendingMap.GetValue(drop) as Map;
                if (map == null || maps == null || !maps.Contains(map))
                {
                    Log.Error("[MIM] Assault pods lost their target map before dropping; their contents are lost.");
                    Faction owner = ResolveAssaultPodOwner(drop);
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, null, out var pushedMap);
                    try
                    {
                        if (fPendingPods?.GetValue(drop) is List<ActiveTransporterInfo> pods)
                        {
                            for (int j = 0; j < pods.Count; j++)
                                pods[j]?.innerContainer?.ClearAndDestroyContentsOrPassToWorld();
                        }
                    }
                    finally
                    {
                        FieldV2NewModsUtil.SafePop(pushed, pushedMap);
                    }
                    pending.RemoveAt(i);
                    continue;
                }
                i++;
            }
        }

        private static bool PreAssaultPodUpdate(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__instance == null || fPendingList == null) return false;
            if (fPendingList.GetValue(__instance) is not IList pending || pending.Count == 0)
                return false;

            object drop = pending[0];
            if (drop == null)
                return false;
            Map map = fPendingMap?.GetValue(drop) as Map;
            if (map == null || Find.Maps == null || !Find.Maps.Contains(map))
                return false;

            Faction owner = ResolveAssaultPodOwner(drop);
            if (owner != null && Faction.OfPlayerSilentFail != owner)
                return false;

            // Skip Find.TickManager.Pause() in MP; only open targeting UI on owning player's PC
            if (!Find.Targeter.IsTargeting && mTargetParams != null && mIsDropCell != null && mDrop != null)
            {
                if (Find.CurrentMap != map)
                    Current.Game.CurrentMap = map;
                CameraJumper.TryHideWorld();
                var tParams = mTargetParams.Invoke(null, null) as TargetingParameters;
                Find.Targeter.BeginTargeting(
                    tParams,
                    (LocalTargetInfo target) => { mDrop.Invoke(__instance, new[] { drop, (object)target.Cell }); },
                    (LocalTargetInfo target) => { GenDraw.DrawRadiusRing(target.Cell, 16f); },
                    (LocalTargetInfo target) => (bool)mIsDropCell.Invoke(null, new object[] { target.Cell, map }),
                    null,
                    null,
                    CompLaunchable.TargeterMouseAttachment,
                    playSoundOnAction: true,
                    (LocalTargetInfo target) => { Widgets.MouseAttachedLabel("MIM_AssaultPod_DropHere".Translate()); });
            }
            return false;
        }

        private static bool PreAssaultPodDrop(object __instance, object __0, IntVec3 __1)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            if (__instance == null || __0 == null || fPendingList == null || fPendingMap == null) return false;
            if (fPendingList.GetValue(__instance) is not IList pending) return false;
            int idx = pending.IndexOf(__0);
            var map = fPendingMap.GetValue(__0) as Map;
            if (idx >= 0 && map != null)
                SyncedAssaultPodDrop(map, idx, __1);
            return false;
        }

        internal static void SyncedAssaultPodDrop(Map map, int dropIndex, IntVec3 center)
        {
            if (map == null || pAssaultInstance == null || fPendingList == null || fPendingMap == null || mDrop == null)
                return;
            var inst = pAssaultInstance.GetValue(null);
            if (inst == null || fPendingList.GetValue(inst) is not IList pending || pending.Count == 0)
                return;

            object drop = null;
            if (dropIndex >= 0 && dropIndex < pending.Count && ReferenceEquals(fPendingMap.GetValue(pending[dropIndex]), map))
                drop = pending[dropIndex];
            else
            {
                for (int i = 0; i < pending.Count; i++)
                {
                    if (ReferenceEquals(fPendingMap.GetValue(pending[i]), map))
                    {
                        drop = pending[i];
                        break;
                    }
                }
            }
            if (drop == null) return;

            Faction owner = ResolveAssaultPodOwner(drop);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pushedMap);
            try { mDrop.Invoke(inst, new[] { drop, (object)center }); }
            finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
        }

        private static bool PreAdvancementTick(GameComponent __instance)
        {
            if (!MP.IsInMultiplayer || inAdvancementLoop || Find.TickManager == null) return true;
            if (Find.TickManager.TicksGame % 60000 != 0) return true;

            var factions = Track2SMF.RealPlayerFactions();
            if (factions.Count == 0) return true;

            inAdvancementLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(factions[i], null, out var pushedMap);
                    try { __instance.GameComponentTick(); }
                    finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
                }
            }
            finally { inAdvancementLoop = false; }
            return false;
        }

        private static bool PreLivingPatriarch(string __0, ref Pawn __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = null;
            if (Find.Maps == null || mPatriarchOf == null) return false;
            var factions = Track2SMF.RealPlayerFactions();
            for (int f = 0; f < factions.Count; f++)
            {
                for (int m = 0; m < Find.Maps.Count; m++)
                {
                    if (mPatriarchOf.Invoke(null, new object[] { Find.Maps[m], factions[f], __0 }) is Pawn p)
                    {
                        __result = p;
                        return false;
                    }
                }
            }
            return false;
        }

        private static bool PreMachineSpiritsTick(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            if (Find.TickManager == null || Find.TickManager.TicksGame % 250 != 0) return false;
            var factions = Track2SMF.RealPlayerFactions();
            bool anyEnabled = false;
            for (int i = 0; i < factions.Count; i++)
            {
                if ((bool)mMsFactionEnabled.Invoke(null, new object[] { factions[i] }))
                {
                    anyEnabled = true;
                    break;
                }
            }
            if (!anyEnabled)
                fAsleepTicks.SetValue(__instance, (int)fAsleepTicks.GetValue(__instance) + 250);
            return false;
        }

        private static bool PreSubtletyHostile(Pawn __0, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 != null && __0.Spawned && !__0.Dead && !__0.IsPrisoner && __0.Faction != null)
            {
                var pf = FieldV2MfUtil.ResolveMapOrVisitorPlayer(__0.Map);
                __result = pf != null && __0.HostileTo(pf);
            }
            else
            {
                __result = false;
            }
            return false;
        }

        private static void PreExposeEncounters(object __instance, out Dictionary<int, bool> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fSubEncounters == null)
                return;
            if (fSubEncounters.GetValue(__instance) is Dictionary<int, bool> dict)
                __state = new Dictionary<int, bool>(dict);
        }

        private static Exception FinExposeEncounters(object __instance, Dictionary<int, bool> __state, Exception __exception)
        {
            if (__state != null && __instance != null && fSubEncounters?.GetValue(__instance) is Dictionary<int, bool> dict)
            {
                dict.Clear();
                foreach (var kv in __state)
                    dict[kv.Key] = kv.Value;
            }
            return __exception;
        }

        private static void PreFragdrillEvacuate(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            Faction owner = null;
            if (fFragOccupants?.GetValue(__instance) is IEnumerable occupants)
            {
                foreach (var obj in occupants)
                {
                    var t = obj as Thing;
                    var f = t?.Faction ?? (t as Corpse)?.InnerPawn?.Faction;
                    if (FieldV2NewModsUtil.IsRealPlayer(f)) { owner = f; break; }
                }
            }
            owner ??= FieldV2MfUtil.ResolveMapOrVisitorPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static void PreIncidentParmsMapOwner(IncidentParms __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;
            var map = __0?.target as Map;
            if (map == null) return;
            var owner = FieldV2MfUtil.ResolveMapOrVisitorPlayer(map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 9. AOBA.Framework (P0-12, P0-13, P1-32..36)
    // =========================================================================
    [MpCompatFor("AOBA.Framework")]
    public class FieldV2MfFortified
    {
        private const string Tag = "[MPCompat - FieldV2MF Fortified] ";

        // P0-13 WorkGiver_LoadMissileLauncher
        private static FieldInfo fSourceScratch, fSourceScratchMap, fSourceScratchTick;
        private static MethodInfo mMissileRacksFor, mIsLauncher;
        private static PropertyInfo pRacksList, pRackThing, pStoredCount;

        // P1-32 GameComponent_DMS
        private static FieldInfo fTimeToTrigger, fDmsWoken, fDmsOutgoing;
        private static Type tCompDms;

        // P1-34 MapComponent_FacilityLockdown
        private static PropertyInfo pSurfacePortal;
        private static MethodInfo mCanRescueInside, mCanRescueOutside;
        [ThreadStatic] private static bool inLockdownCheck;

        // P1-35 WorldComponent_FactionAirDefenseAlert
        private static PropertyInfo pTrackAttacker;

        public FieldV2MfFortified(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfFortified);
                var finLocal = new HarmonyMethod(me, nameof(FinPopOwner));
                var finUtil = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.FinPopOwner));
                var trEq = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp));
                int patched = 0;

                // P0-12: MapComponent_MissileBase:HasPlayerPawns
                var tMissileBase = AccessTools.TypeByName("Fortified.MapComponent_MissileBase");
                var mHasPawns = tMissileBase == null ? null : AccessTools.DeclaredMethod(tMissileBase, "HasPlayerPawns", new[] { typeof(Map) });
                if (mHasPawns != null)
                {
                    h.Patch(mHasPawns, transpiler: trEq);
                    patched++;
                }

                // P0-13: WorkGiver_LoadMissileLauncher:SourceRacks
                var tLoadWg = AccessTools.TypeByName("Fortified.WorkGiver_LoadMissileLauncher");
                var tRacksComp = AccessTools.TypeByName("Fortified.MapComponent_MissileRacks");
                var tIRack = AccessTools.TypeByName("Fortified.IMissileRack");
                if (tLoadWg != null)
                {
                    fSourceScratch = AccessTools.Field(tLoadWg, "sourceScratch");
                    fSourceScratchMap = AccessTools.Field(tLoadWg, "sourceScratchMap");
                    fSourceScratchTick = AccessTools.Field(tLoadWg, "sourceScratchTick");
                    mIsLauncher = AccessTools.DeclaredMethod(tLoadWg, "IsLauncher", new[] { typeof(Thing) });
                    mMissileRacksFor = tRacksComp == null ? null : AccessTools.DeclaredMethod(tRacksComp, "For", new[] { typeof(Map) });
                    pRacksList = tRacksComp == null ? null : AccessTools.Property(tRacksComp, "Racks");
                    pRackThing = tIRack == null ? null : AccessTools.Property(tIRack, "RackThing");
                    pStoredCount = tIRack == null ? null : AccessTools.Property(tIRack, "StoredCount");

                    var mSourceRacks = AccessTools.DeclaredMethod(tLoadWg, "SourceRacks", new[] { typeof(Map) });
                    if (mSourceRacks != null && fSourceScratch != null && mMissileRacksFor != null && pRacksList != null && pRackThing != null && pStoredCount != null && mIsLauncher != null)
                    {
                        h.Patch(mSourceRacks,
                            prefix: new HarmonyMethod(me, nameof(PreSourceRacks)),
                            finalizer: finLocal);
                        patched++;
                    }
                    Track2SMF.RegisterReset(() =>
                    {
                        Track2SMF.ClearFieldCollection(fSourceScratch);
                        fSourceScratchMap?.SetValue(null, null);
                        fSourceScratchTick?.SetValue(null, -1);
                    });
                    patched++;
                }

                // P1-32: GameComponent_DMS:GameComponentTick
                var tDmsGc = AccessTools.TypeByName("Fortified.GameComponent_DMS");
                tCompDms = AccessTools.TypeByName("Fortified.CompDeadManSwitch");
                if (tDmsGc != null && tCompDms != null)
                {
                    fTimeToTrigger = AccessTools.Field(tDmsGc, "timeToTriggerOutgoing");
                    fDmsWoken = AccessTools.Field(tCompDms, "woken");
                    fDmsOutgoing = AccessTools.Field(tCompDms, "outgoing");
                    var mDmsTick = AccessTools.DeclaredMethod(tDmsGc, "GameComponentTick", Type.EmptyTypes);
                    if (mDmsTick != null && fTimeToTrigger != null && fDmsWoken != null && fDmsOutgoing != null)
                    {
                        h.Patch(mDmsTick,
                            prefix: new HarmonyMethod(me, nameof(PreDmsTick)),
                            postfix: new HarmonyMethod(me, nameof(PostDmsTick)));
                        patched++;
                    }
                }

                // P1-33: MapComponent_EWControl
                var tEw = AccessTools.TypeByName("Fortified.MapComponent_EWControl");
                if (tEw != null)
                {
                    var preMap = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.PrePushMapComponentMapOwner));
                    var mRoeActive = AccessTools.PropertyGetter(tEw, "RoeActive");
                    if (mRoeActive != null) { h.Patch(mRoeActive, prefix: preMap, finalizer: finUtil); patched++; }

                    foreach (var mn in new[] { "AllowsEngagement", "AllowsMapTarget", "SetPower", "PruneSilenced", "SetThrottle", "Silence", "Restore" })
                    {
                        var m = AccessTools.DeclaredMethod(tEw, mn);
                        if (m != null) { h.Patch(m, prefix: preMap, finalizer: finUtil); patched++; }
                    }

                    foreach (var nt in tEw.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var m in AccessTools.GetDeclaredMethods(nt))
                        {
                            if (m.Name.Contains("Devices") && FieldV2MfUtil.HasCallTo(m, FieldV2MfUtil.MOfPlayerGetter))
                            {
                                h.Patch(m, transpiler: trEq);
                                patched++;
                            }
                        }
                    }
                }

                // P1-34: MapComponent_FacilityLockdown
                var tLock = AccessTools.TypeByName("Fortified.MapComponent_FacilityLockdown");
                if (tLock != null)
                {
                    pSurfacePortal = AccessTools.Property(tLock, "SurfacePortal");
                    var mAny = AccessTools.DeclaredMethod(tLock, "AnyPlayerPawnInside", Type.EmptyTypes);
                    if (mAny != null)
                    {
                        h.Patch(mAny, prefix: new HarmonyMethod(me, nameof(PreAnyPlayerPawnInside)));
                        patched++;
                    }
                    mCanRescueInside = AccessTools.DeclaredMethod(tLock, "CanRescueFromInside", Type.EmptyTypes);
                    if (mCanRescueInside != null)
                    {
                        h.Patch(mCanRescueInside, prefix: new HarmonyMethod(me, nameof(PreCanRescueInside)));
                        patched++;
                    }
                    mCanRescueOutside = AccessTools.DeclaredMethod(tLock, "CanRescueFromOutside", Type.EmptyTypes);
                    if (mCanRescueOutside != null)
                    {
                        h.Patch(mCanRescueOutside, prefix: new HarmonyMethod(me, nameof(PreCanRescueOutside)));
                        patched++;
                    }
                }

                // P1-35: WorldComponent_FactionAirDefenseAlert:NotifyEngagingPlayer
                var tAlert = AccessTools.TypeByName("Fortified.WorldComponent_FactionAirDefenseAlert");
                var tAirTrack = AccessTools.TypeByName("Fortified.IAirTrack");
                pTrackAttacker = tAirTrack == null ? null : AccessTools.Property(tAirTrack, "Attacker");
                var mNotifyEng = tAlert == null ? null : AccessTools.DeclaredMethod(tAlert, "NotifyEngagingPlayer");
                if (mNotifyEng != null && pTrackAttacker != null)
                {
                    h.Patch(mNotifyEng,
                        prefix: new HarmonyMethod(me, nameof(PreNotifyEngagingPlayer)),
                        finalizer: finLocal);
                    patched++;
                }

                // P1-36: MapComponent_PileNetwork:Validate
                var tPileNet = AccessTools.TypeByName("Fortified.MapComponent_PileNetwork");
                var mValidate = tPileNet == null ? null : AccessTools.DeclaredMethod(tPileNet, "Validate", Type.EmptyTypes);
                if (mValidate != null)
                {
                    h.Patch(mValidate, transpiler: trEq);
                    patched++;
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreSourceRacks(Map __0, ref object __result, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null) return true;

            Faction targetFac = PlayerFactionForTick.ForMap(__0);
            if (!FieldV2NewModsUtil.IsRealPlayer(targetFac))
                targetFac = FieldV2MfUtil.ResolveMapOrVisitorPlayer(__0);

            if (MP.InInterface)
            {
                var local = (IList)Activator.CreateInstance(fSourceScratch.FieldType);
                var comp = mMissileRacksFor.Invoke(null, new object[] { __0 });
                if (comp != null && pRacksList.GetValue(comp) is IList racks)
                {
                    for (int i = 0; i < racks.Count; i++)
                    {
                        var rack = racks[i];
                        if (rack == null) continue;
                        var rackThing = pRackThing.GetValue(rack) as Thing;
                        if (rackThing != null
                            && rackThing.Spawned
                            && rackThing.Faction == targetFac
                            && (int)pStoredCount.GetValue(rack) != 0
                            && !(bool)mIsLauncher.Invoke(null, new object[] { rackThing }))
                        {
                            local.Add(rack);
                        }
                    }
                }
                __result = local;
                return false;
            }

            bool pushed = FieldV2NewModsUtil.TryPushOwner(targetFac, __0, out var pushedMap);
            __state = (pushed, pushedMap);
            return true;
        }

        private static void PreDmsTick(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null || fTimeToTrigger == null) return;
            int cur = (int)fTimeToTrigger.GetValue(__instance);
            if (cur < 899999) return;
            fTimeToTrigger.SetValue(__instance, -1); // stock increments to 0 and skips its Spectator-69 block
            __state = true;
        }

        private static void PostDmsTick(bool __state)
        {
            if (!__state || !MP.IsInMultiplayer) return;
            var factions = Track2SMF.RealPlayerFactions();
            for (int f = 0; f < factions.Count; f++)
            {
                var home = Track2SMF.HomeMapOf(factions[f]);
                if (home == null) continue;
                bool pushed = FieldV2NewModsUtil.TryPushOwner(factions[f], home, out var pushedMap);
                try
                {
                    int colCount = home.mapPawns.ColonistCount;
                    if (colCount <= 0) continue;

                    Pawn wokenMech = null;
                    ThingComp wokenComp = null;
                    var mechs = home.mapPawns.SpawnedColonyMechs;
                    for (int i = 0; i < mechs.Count; i++)
                    {
                        var m = mechs[i];
                        var c = m?.AllComps?.Find(x => tCompDms.IsInstanceOfType(x));
                        if (c != null && (bool)fDmsWoken.GetValue(c))
                        {
                            wokenMech = m;
                            wokenComp = c;
                            break;
                        }
                    }
                    if (wokenMech == null || wokenComp == null) continue;

                    float moodSum = 0f;
                    var cols = home.mapPawns.FreeColonists;
                    for (int i = 0; i < cols.Count; i++)
                    {
                        if (cols[i].needs?.mood != null)
                            moodSum += cols[i].needs.mood.CurLevelPercentage;
                    }
                    float avg = moodSum / colCount;
                    if (((double)avg <= 0.1 || (double)avg >= 0.9) && Rand.Chance(0.25f))
                    {
                        string mechName = wokenMech.Name?.ToString() ?? wokenMech.LabelShort;
                        Find.LetterStack.ReceiveLetter(
                            "FFF.WokenMechLeave".Translate(mechName),
                            "FFF.WokenMechLeaveDesc".Translate(mechName),
                            LetterDefOf.PositiveEvent,
                            wokenMech);
                        fDmsOutgoing.SetValue(wokenComp, true);
                    }
                }
                finally
                {
                    FieldV2NewModsUtil.SafePop(pushed, pushedMap);
                }
            }
        }

        private static bool PreAnyPlayerPawnInside(MapComponent __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            var spawned = __instance?.map?.mapPawns?.AllPawnsSpawned;
            if (spawned != null)
            {
                for (int i = 0; i < spawned.Count; i++)
                {
                    if (FieldV2NewModsUtil.IsRealPlayer(spawned[i]?.Faction))
                    {
                        __result = true;
                        break;
                    }
                }
            }
            return false;
        }

        private static bool PreCanRescueInside(MapComponent __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || inLockdownCheck || __instance?.map == null || mCanRescueInside == null)
                return true;
            var factions = FieldV2MfUtil.RealPlayerFactionsOnMap(__instance.map);
            __result = false;
            inLockdownCheck = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(factions[i], __instance.map, out var pushedMap);
                    try
                    {
                        if ((bool)mCanRescueInside.Invoke(__instance, null))
                        {
                            __result = true;
                            break;
                        }
                    }
                    finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
                }
            }
            finally { inLockdownCheck = false; }
            return false;
        }

        private static bool PreCanRescueOutside(MapComponent __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || inLockdownCheck || __instance == null || mCanRescueOutside == null)
                return true;
            var portal = pSurfacePortal?.GetValue(__instance) as MapPortal;
            if (portal == null || !portal.Spawned || portal.Map == null)
            {
                __result = false;
                return false;
            }
            var factions = FieldV2MfUtil.RealPlayerFactionsOnMap(portal.Map);
            __result = false;
            inLockdownCheck = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(factions[i], portal.Map, out var pushedMap);
                    try
                    {
                        if ((bool)mCanRescueOutside.Invoke(__instance, null))
                        {
                            __result = true;
                            break;
                        }
                    }
                    finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
                }
            }
            finally { inLockdownCheck = false; }
            return false;
        }

        private static void PreNotifyEngagingPlayer(object __1, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __1 == null || pTrackAttacker == null) return;
            var attacker = pTrackAttacker.GetValue(__1) as Faction;
            if (!FieldV2NewModsUtil.IsRealPlayer(attacker)) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(attacker, null, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 10. rh2.cpers.arrest.here (P1-1)
    // =========================================================================
    [MpCompatFor("rh2.cpers.arrest.here")]
    public class FieldV2MfArrestHere
    {
        private const string Tag = "[MPCompat - FieldV2MF ArrestHere] ";

        public FieldV2MfArrestHere(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("CapturedPersons.JobDriver_ImprisonInPlace");
                if (t == null) { Log.Warning(Tag + "JobDriver_ImprisonInPlace not found"); return; }
                var pre = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.PrePushJobDriverPawnOwner));
                var fin = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.FinPopOwner));
                int patched = 0;
                foreach (var mn in new[] { "CheckMakeTakeePrisoner", "CheckMakeTakeeGuest" })
                {
                    var m = AccessTools.DeclaredMethod(t, mn, Type.EmptyTypes);
                    if (m != null) { MpCompat.harmony.Patch(m, prefix: pre, finalizer: fin); patched++; }
                }
                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 11. agentblac.makepawnsprisoners (P1-2)
    // =========================================================================
    [MpCompatFor("agentblac.makepawnsprisoners")]
    public class FieldV2MfMakePawnsPrisoners
    {
        private const string Tag = "[MPCompat - FieldV2MF MakePawnsPrisoners] ";

        public FieldV2MfMakePawnsPrisoners(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MakePawnsPrisoners.JobDriver_Imprison");
                int patched = FieldV2MfUtil.PatchJobDriverMakeNewToilsLambdas(t, "MakePawnsPrisoners");
                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 12. aRandomKiwi.HuntForMe (P1-8)
    // =========================================================================
    [MpCompatFor("aRandomKiwi.HuntForMe")]
    public class FieldV2MfHuntForMe
    {
        private const string Tag = "[MPCompat - FieldV2MF HuntForMe] ";

        public FieldV2MfHuntForMe(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("aRandomKiwi.HFM.JobGiver_AnimalHunt");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "BestPawnToHuntForPredator");
                if (m != null)
                {
                    MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp)));
                    Log.Message(Tag + "patched JobGiver_AnimalHunt:BestPawnToHuntForPredator.");
                }
                else Log.Warning(Tag + "JobGiver_AnimalHunt:BestPawnToHuntForPredator not found");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 13. oskarpotocki.vanillafactionsexpanded.core (P1-3, P1-4, P1-5)
    // =========================================================================
    [MpCompatFor("oskarpotocki.vanillafactionsexpanded.core")]
    public class FieldV2MfVefCore
    {
        private const string Tag = "[MPCompat - FieldV2MF VEF] ";

        public FieldV2MfVefCore(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var preMap = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.PrePushMapComponentMapOwner));
                var fin = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.FinPopOwner));
                var trEq = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp));
                int patched = 0;

                var tGene = AccessTools.TypeByName("VEF.Genes.MapComponent_GeneGoodies");
                var mGene = tGene == null ? null : AccessTools.DeclaredMethod(tGene, "FinalizeInit", Type.EmptyTypes);
                if (mGene != null) { h.Patch(mGene, prefix: preMap, finalizer: fin); patched++; }

                var tIdeo = AccessTools.TypeByName("VEF.Memes.MapComponent_IdeologicalGoodies");
                var mIdeo = tIdeo == null ? null : AccessTools.DeclaredMethod(tIdeo, "FinalizeInit", Type.EmptyTypes);
                if (mIdeo != null) { h.Patch(mIdeo, prefix: preMap, finalizer: fin); patched++; }

                var tRaid = AccessTools.TypeByName("VEF.Storyteller.ThoughtWorker_RaidRestlessness");
                var mRaid = tRaid == null ? null : AccessTools.DeclaredMethod(tRaid, "CurrentStateInternal", new[] { typeof(Pawn) });
                if (mRaid != null) { h.Patch(mRaid, transpiler: trEq); patched++; }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 14. sarg.alphamemes (P1-6, P1-7)
    // =========================================================================
    [MpCompatFor("sarg.alphamemes")]
    public class FieldV2MfAlphaMemes
    {
        private const string Tag = "[MPCompat - FieldV2MF AlphaMemes] ";
        private static FieldInfo fDryadTickCounter;
        [ThreadStatic] private static bool inDryadLoop;

        public FieldV2MfAlphaMemes(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfAlphaMemes);
                int patched = 0;

                var tTw = AccessTools.TypeByName("AlphaMemes.ThoughtWorker_Precept_AnimalAnalysis");
                var mTw = tTw == null ? null : AccessTools.DeclaredMethod(tTw, "ShouldHaveThought", new[] { typeof(Pawn) });
                if (mTw != null)
                {
                    h.Patch(mTw, transpiler: new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp)));
                    patched++;
                }

                var tDryad = AccessTools.TypeByName("AlphaMemes.MapComponent_DryadTracker");
                if (tDryad != null)
                {
                    fDryadTickCounter = AccessTools.Field(tDryad, "tickCounter");
                    var mTick = AccessTools.DeclaredMethod(tDryad, "MapComponentTick", Type.EmptyTypes);
                    if (mTick != null && fDryadTickCounter != null)
                    {
                        h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(PreDryadTrackerTick)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreDryadTrackerTick(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || inDryadLoop || __instance?.map == null || fDryadTickCounter == null)
                return true;
            int tc = (int)fDryadTickCounter.GetValue(__instance);
            if (tc < 10000) return true;

            var factions = Track2SMF.RealPlayerFactions();
            inDryadLoop = true;
            try
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (f?.ideos == null) continue;
                    var pawns = __instance.map.mapPawns.SpawnedPawnsInFaction(f);
                    if (pawns == null || pawns.Count == 0) continue;

                    fDryadTickCounter.SetValue(__instance, 10000);
                    bool pushed = FieldV2NewModsUtil.TryPushOwner(f, __instance.map, out var pushedMap);
                    try { __instance.MapComponentTick(); }
                    finally { FieldV2NewModsUtil.SafePop(pushed, pushedMap); }
                }
                fDryadTickCounter.SetValue(__instance, 0);
            }
            finally { inDryadLoop = false; }
            return false;
        }
    }

    // =========================================================================
    // 15. oskarpotocki.vfe.empire (P1-9)
    // =========================================================================
    [MpCompatFor("oskarpotocki.vfe.empire")]
    public class FieldV2MfVfeEmpire
    {
        private const string Tag = "[MPCompat - FieldV2MF VFEEmpire] ";

        public FieldV2MfVfeEmpire(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VFEEmpire.ThoughtWorker_LackingNobleCourt");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "CurrentStateInternal", new[] { typeof(Pawn) });
                if (m != null)
                {
                    MpCompat.harmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(FieldV2MfVfeEmpire), nameof(PreLackingCourt)),
                        finalizer: new HarmonyMethod(typeof(FieldV2MfVfeEmpire), nameof(FinPopOwner)));
                    Log.Message(Tag + "patched ThoughtWorker_LackingNobleCourt:CurrentStateInternal.");
                }
                else Log.Warning(Tag + "ThoughtWorker_LackingNobleCourt not found");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreLackingCourt(Pawn __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __0 == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__0.Faction, __0.MapHeld, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 16. asunib.gravshipfleet (P1-11)
    // =========================================================================
    [MpCompatFor("asunib.gravshipfleet")]
    public class FieldV2MfGravshipFleet
    {
        private const string Tag = "[MPCompat - FieldV2MF GravshipFleet] ";
        private static FieldInfo fEmitterDef;

        public FieldV2MfGravshipFleet(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("GravshipFleet.MapComponent_FleetHangarFields");
                var tDefOf = AccessTools.TypeByName("GravshipFleet.FleetFieldDefOf");
                fEmitterDef = tDefOf == null ? null : AccessTools.Field(tDefOf, "AsuNib_Fleet_HangarFieldEmitter");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "Recompute", Type.EmptyTypes);
                if (m != null)
                {
                    MpCompat.harmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(FieldV2MfGravshipFleet), nameof(PreRecompute)),
                        finalizer: new HarmonyMethod(typeof(FieldV2MfGravshipFleet), nameof(FinPopOwner)));
                    Log.Message(Tag + "patched MapComponent_FleetHangarFields:Recompute.");
                }
                else Log.Warning(Tag + "MapComponent_FleetHangarFields:Recompute not found");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreRecompute(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            Map map = __instance.map;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(map.ParentFaction) ? map.ParentFaction : null;
            if (owner == null && fEmitterDef?.GetValue(null) is ThingDef emitterDef)
            {
                var emitters = map.listerThings.ThingsOfDef(emitterDef);
                for (int i = 0; i < emitters.Count; i++)
                {
                    if (FieldV2NewModsUtil.IsRealPlayer(emitters[i]?.Faction))
                    {
                        owner = emitters[i].Faction;
                        break;
                    }
                }
            }
            owner ??= FieldV2MfUtil.ResolveVisitorFirstPlayer(map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 17. godsfathermixtape.worksitesexpanded (P1-12..17)
    // =========================================================================
    [MpCompatFor("godsfathermixtape.worksitesexpanded")]
    public class FieldV2MfWorksitesExpanded
    {
        private const string Tag = "[MPCompat - FieldV2MF WorksitesExpanded] ";
        private static FieldInfo fStandDownTickCounter;

        public FieldV2MfWorksitesExpanded(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(FieldV2MfWorksitesExpanded);
                var preVisitor = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.PrePushMapComponentVisitorOwner));
                var finLocal = new HarmonyMethod(me, nameof(FinPopOwner));
                var finUtil = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.FinPopOwner));
                int patched = 0;

                // P1-12: MapComponent_WorksiteGarrisonStandDown:MapComponentTick
                var tStand = AccessTools.TypeByName("MiningOutpost.MapComponent_WorksiteGarrisonStandDown");
                if (tStand != null)
                {
                    fStandDownTickCounter = AccessTools.Field(tStand, "tickCounter");
                    var mTick = AccessTools.DeclaredMethod(tStand, "MapComponentTick", Type.EmptyTypes);
                    if (mTick != null)
                    {
                        h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(PreStandDownTick)), finalizer: finLocal);
                        patched++;
                    }
                }

                // P1-13: MapComponent_TurretHotwire:ActivateAll
                var tHotwire = AccessTools.TypeByName("MiningOutpost.Defense.MapComponent_TurretHotwire");
                var mAct = tHotwire == null ? null : AccessTools.DeclaredMethod(tHotwire, "ActivateAll", Type.EmptyTypes);
                if (mAct != null) { h.Patch(mAct, prefix: preVisitor, finalizer: finUtil); patched++; }

                // P1-14: JobDriver_HotwireVehicle MakeNewToils lambda
                var tVehHotwire = AccessTools.TypeByName("MiningOutpost.Vehicles.JobDriver_HotwireVehicle");
                patched += FieldV2MfUtil.PatchJobDriverMakeNewToilsLambdas(tVehHotwire, "WorksitesExpanded HotwireVehicle");

                // P1-15: MapComponent_OrbitalHellpodStrike:TryFormRun
                var tHellpod = AccessTools.TypeByName("MiningOutpost.Orbital.MapComponent_OrbitalHellpodStrike");
                var mFormRun = tHellpod == null ? null : AccessTools.DeclaredMethod(tHellpod, "TryFormRun", new[] { typeof(int), typeof(bool) });
                if (mFormRun != null) { h.Patch(mFormRun, prefix: preVisitor, finalizer: finUtil); patched++; }

                // P1-16: JobGiver_CaptureDowned:AnyDownedPlayerPawn
                var tCap = AccessTools.TypeByName("MiningOutpost.Defense.JobGiver_CaptureDowned");
                var mAnyDowned = tCap == null ? null : AccessTools.DeclaredMethod(tCap, "AnyDownedPlayerPawn", new[] { typeof(Map) });
                if (mAnyDowned != null)
                {
                    h.Patch(mAnyDowned, prefix: new HarmonyMethod(me, nameof(PreAnyDownedPlayerPawn)));
                    patched++;
                }

                // P1-17: JobGiver_WorkerRouter:FindCowerCell (FreeColonists -> all real-player humanlike pawns on map)
                var tRouter = AccessTools.TypeByName("MiningOutpost.JobGiver_WorkerRouter");
                var mCower = tRouter == null ? null : AccessTools.DeclaredMethod(tRouter, "FindCowerCell", new[] { typeof(Pawn) });
                if (mCower != null)
                {
                    h.Patch(mCower, transpiler: new HarmonyMethod(me, nameof(TranspileFindCowerCell)));
                    patched++;
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreStandDownTick(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null) return;
            if (fStandDownTickCounter != null && (int)fStandDownTickCounter.GetValue(__instance) < 249)
                return;
            var owner = FieldV2MfUtil.ResolveVisitorFirstPlayer(__instance.map);
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var pushedMap);
            __state = (pushed, pushedMap);
        }

        private static Exception FinPopOwner((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }

        private static bool PreAnyDownedPlayerPawn(Map __0, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            var spawned = __0?.mapPawns?.AllPawnsSpawned;
            if (spawned != null)
            {
                for (int i = 0; i < spawned.Count; i++)
                {
                    var p = spawned[i];
                    if (p != null && p.Downed && p.RaceProps.Humanlike && FieldV2NewModsUtil.IsRealPlayer(p.Faction))
                    {
                        __result = true;
                        break;
                    }
                }
            }
            return false;
        }

        internal static List<Pawn> AllRealPlayerHumanlikeForCower(MapPawns mapPawns)
        {
            if (!MP.IsInMultiplayer)
                return mapPawns.FreeColonists;
            var result = new List<Pawn>();
            var spawned = mapPawns?.AllPawnsSpawned;
            if (spawned == null) return result;
            for (int i = 0; i < spawned.Count; i++)
            {
                var p = spawned[i];
                if (p != null && p.RaceProps.Humanlike && !p.Dead && FieldV2NewModsUtil.IsRealPlayer(p.Faction))
                    result.Add(p);
            }
            return result;
        }

        private static IEnumerable<CodeInstruction> TranspileFindCowerCell(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var helper = AccessTools.Method(typeof(FieldV2MfWorksitesExpanded), nameof(AllRealPlayerHumanlikeForCower));
            var list = new List<CodeInstruction>(instructions);
            int matched = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (!list[i].Calls(FieldV2MfUtil.MFreeColonistsGetter)) continue;
                list[i].opcode = OpCodes.Call;
                list[i].operand = helper;
                matched++;
            }
            if (matched == 0)
                Log.Warning($"{Tag}TranspileFindCowerCell matched 0 FreeColonists calls in {__originalMethod?.DeclaringType?.FullName}:{__originalMethod?.Name}");
            return list;
        }
    }

    // =========================================================================
    // 18. shunter.medicwarcasket (Class 1D Row 106)
    // =========================================================================
    [MpCompatFor("shunter.medicwarcasket")]
    public class FieldV2MfMedicWarcasket
    {
        private const string Tag = "[MPCompat - FieldV2MF MedicWarcasket] ";

        public FieldV2MfMedicWarcasket(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MedicWarcasket.Ability_MechaniteDressing");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "EndCastJob", Type.EmptyTypes);
                if (m != null)
                {
                    MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp)));
                    Log.Message(Tag + "patched Ability_MechaniteDressing:EndCastJob.");
                }
                else Log.Warning(Tag + "Ability_MechaniteDressing:EndCastJob not found");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 19. kim.warcasketrework (Class 1D Row 121)
    //     Verified method name: CanAcceptCarriedUnboarder (not CanAcceptDownedPawnForUnboard!)
    //     + IsValidWeaponToStore & CompTick parent.Faction push
    // =========================================================================
    [MpCompatFor("kim.warcasketrework")]
    public class FieldV2MfWarcasketHangar
    {
        private const string Tag = "[MPCompat - FieldV2MF WarcasketHangar] ";

        public FieldV2MfWarcasketHangar(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("WarcasketHangar.CompWarcasketHangar");
                if (t == null) { Log.Warning(Tag + "CompWarcasketHangar not found"); return; }

                var h = MpCompat.harmony;
                var preParent = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.PrePushThingCompParentOwner));
                var fin = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.FinPopOwner));
                var trEq = new HarmonyMethod(typeof(FieldV2MfUtil), nameof(FieldV2MfUtil.TranspileOfPlayerEqualityMp));
                int patched = 0;

                var mUnboard = AccessTools.DeclaredMethod(t, "CanAcceptCarriedUnboarder", new[] { typeof(Pawn), typeof(Pawn), typeof(bool) });
                if (mUnboard != null) { h.Patch(mUnboard, transpiler: trEq); patched++; }
                else Log.Warning(Tag + "CompWarcasketHangar:CanAcceptCarriedUnboarder not found");

                var mValidWep = AccessTools.DeclaredMethod(t, "IsValidWeaponToStore", new[] { typeof(Thing) });
                if (mValidWep != null) { h.Patch(mValidWep, prefix: preParent, finalizer: fin); patched++; }

                var mCompTick = AccessTools.DeclaredMethod(t, "CompTick", Type.EmptyTypes);
                if (mCompTick != null) { h.Patch(mCompTick, prefix: preParent, finalizer: fin); patched++; }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }
    }
}
