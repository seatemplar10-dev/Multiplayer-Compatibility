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
using Verse.Profile;
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // FIELD1x Wave 1 — Council-Signed Desync Fixes (25 Dec 2026)
    // Covers:
    //   1. MiningOutpost Orbital Services (P0 #1 — caravan + pod/shuttle arrival)
    //   2. MiningOutpost CompPulseEmitter overclockMode (P0 #10) + Designator_BuildWorksiteDefense (P1)
    //   3. GravshipFleet OrderJump / TakeJump with DropJump cleanup (P0 #2)
    //   4. Leo.Events GameCondition_ArchotechPsychosis CurrentViewRect / Rand isolation (P0 #3)
    //   5. VehicleMapFramework VehiclePawnWithMap, CompWirelessTransmitter, CompBuildableContainer,
    //      Building_GravshipWheel (P0 #11-12 + P1)
    //   6. LocalImperialKnights MapComponent_StowedKnights AutoDock on first map tick (P1)
    //   7. PipeSystem ProcessStack.FirstCanDo read-only in UI (P1)
    //   8. VFE Classical senator window + double-bribe guard (P1)
    //   9. Tyranidmod GameComponent_TyranidGift Accept/Decline sync (Conditional P0)
    // =========================================================================

    // -------------------------------------------------------------------------
    // 1 & 2. Worksites Expanded / MiningOutpost (godsfathermixtape.worksitesexpanded)
    // -------------------------------------------------------------------------
    [MpCompatFor("godsfathermixtape.worksitesexpanded")]
    public class Field1xWorksitesExpandedFixes
    {
        private const string Tag = "[MPCompat - FIELD1x Worksites] ";

        // CompPulseEmitter
        private static Type compPulseEmitterType;
        private static FieldInfo fOverclockMode;
        private static PropertyInfo pOverclockTex;

        // Designator_BuildWorksiteDefense
        private static FieldInfo fLastNudgeFrame;
        private static FieldInfo fLastRejectFrame;
        private static MethodInfo mGetFrameCount;

        public Field1xWorksitesExpandedFixes(ModContentPack mod)
        {
            try
            {
                int installed = 0;

                // P0 #1A: Block CaravanArrivalAction_EnterOrbitalPlatform.Arrived in MP
                Type caravanOrbital = AccessTools.TypeByName("MiningOutpost.Orbital.CaravanArrivalAction_EnterOrbitalPlatform");
                if (caravanOrbital != null)
                {
                    MethodInfo mArrived = AccessTools.DeclaredMethod(caravanOrbital, "Arrived", new[] { typeof(Caravan) });
                    if (mArrived != null)
                    {
                        MpCompat.harmony.Patch(mArrived, prefix: new HarmonyMethod(typeof(Field1xWorksitesExpandedFixes), nameof(PreCaravanOrbitalArrived)) { priority = Priority.First });
                        installed++;
                    }
                }

                // P0 #1B: Intercept TransportersArrivalAction_DockAtOrbital.Arrived in MP.
                // Preserves lines 43-83 (unpack pawns, create caravan, transfer shuttle & cargo) so pods/pawns are NEVER lost,
                // while skipping podArrivalPawnCount mutation, the tractor-beam "Enter" dialog, and Dialog_OrbitalServices.
                Type podOrbital = AccessTools.TypeByName("MiningOutpost.Orbital.TransportersArrivalAction_DockAtOrbital");
                if (podOrbital != null)
                {
                    MethodInfo mPodArrived = AccessTools.DeclaredMethod(podOrbital, "Arrived", new[] { typeof(List<ActiveTransporterInfo>), typeof(PlanetTile) });
                    if (mPodArrived != null)
                    {
                        MpCompat.harmony.Patch(mPodArrived, prefix: new HarmonyMethod(typeof(Field1xWorksitesExpandedFixes), nameof(PrePodOrbitalArrived)) { priority = Priority.First });
                        installed++;
                    }
                }

                // P0 #10: Sync CompPulseEmitter overclockMode (0/1/2)
                compPulseEmitterType = AccessTools.TypeByName("MiningOutpost.PulseEmitter.CompPulseEmitter");
                if (compPulseEmitterType != null)
                {
                    fOverclockMode = AccessTools.DeclaredField(compPulseEmitterType, "overclockMode");
                    pOverclockTex = AccessTools.Property(compPulseEmitterType, "OverclockTex");
                    MethodInfo mGizmos = AccessTools.DeclaredMethod(compPulseEmitterType, "CompGetGizmosExtra", Type.EmptyTypes);
                    if (fOverclockMode != null && mGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xWorksitesExpandedFixes), nameof(SyncedSetPulseOverclock));
                        MpCompat.harmony.Patch(mGizmos, postfix: new HarmonyMethod(typeof(Field1xWorksitesExpandedFixes), nameof(PostPulseEmitterGizmos)));
                        installed++;
                    }
                }

                // P1: Designator_BuildWorksiteDefense Time.frameCount -> TicksGame (+ reload reset)
                Type desigType = AccessTools.TypeByName("MiningOutpost.Defense.Designator_BuildWorksiteDefense");
                if (desigType != null)
                {
                    MethodInfo mDesignate = AccessTools.DeclaredMethod(desigType, "DesignateSingleCell", new[] { typeof(IntVec3) });
                    fLastNudgeFrame = AccessTools.DeclaredField(desigType, "lastNudgeFrame");
                    fLastRejectFrame = AccessTools.DeclaredField(desigType, "lastRejectFrame");
                    mGetFrameCount = AccessTools.PropertyGetter(typeof(Time), nameof(Time.frameCount));
                    if (mDesignate != null && mGetFrameCount != null)
                    {
                        MpCompat.harmony.Patch(mDesignate, transpiler: new HarmonyMethod(typeof(Field1xWorksitesExpandedFixes), nameof(TranspileDefenseDesignate)));
                        MethodInfo mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                        if (mClearAll != null)
                            MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(Field1xWorksitesExpandedFixes), nameof(ResetDefenseFrames)));
                        installed++;
                    }
                }

                Log.Message($"{Tag}installed {installed}/4 guards (Orbital caravan+pod block, PulseEmitter overclock sync, Defense TicksGame).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreCaravanOrbitalArrived(Caravan caravan)
        {
            if (!MP.IsInMultiplayer)
                return true;
            Messages.Message("Orbital platform services are disabled in Multiplayer (unsynced local shops).", caravan, MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        private static bool PrePodOrbitalArrived(List<ActiveTransporterInfo> transporters, PlanetTile tile)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (transporters == null || transporters.Count == 0)
                return false;

            var pawns = new List<Pawn>();
            for (int i = 0; i < transporters.Count; i++)
            {
                ThingOwner inner = transporters[i]?.innerContainer;
                if (inner == null) continue;
                for (int j = inner.Count - 1; j >= 0; j--)
                {
                    if (inner[j] is Pawn p)
                    {
                        pawns.Add(p);
                        inner.Remove(p);
                    }
                }
            }

            if (pawns.Count == 0)
            {
                Log.Warning("[OrbitalDockAt] Shuttle/pod arrived at orbital platform with no colonists. Contents lost.");
                for (int j = 0; j < transporters.Count; j++)
                    transporters[j]?.innerContainer?.ClearAndDestroyContentsOrPassToWorld();
                return false;
            }

            Caravan caravan = CaravanMaker.MakeCaravan(pawns, Faction.OfPlayer, tile, addToWorldPawnsIfNotAlready: true);
            if (transporters.IsShuttle())
            {
                Thing shuttleThing = transporters[0].RemoveShuttle();
                if (shuttleThing != null)
                    CaravanInventoryUtility.GiveThing(caravan, shuttleThing);
            }

            var tmpThings = new List<Thing>();
            for (int k = 0; k < transporters.Count; k++)
            {
                ThingOwner inner = transporters[k]?.innerContainer;
                if (inner == null || inner.Count == 0) continue;
                tmpThings.Clear();
                tmpThings.AddRange(inner);
                for (int l = 0; l < tmpThings.Count; l++)
                {
                    inner.Remove(tmpThings[l]);
                    CaravanInventoryUtility.GiveThing(caravan, tmpThings[l]);
                }
            }

            Messages.Message("Orbital platform services are disabled in Multiplayer (caravan formed safely at tile).", caravan, MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        private static IEnumerable<Gizmo> PostPulseEmitterGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null)
                yield break;

            bool inMp = MP.IsInMultiplayer;
            Texture2D overclockTex = inMp && pOverclockTex != null ? pOverclockTex.GetValue(__instance) as Texture2D : null;

            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Action cmd && cmd.defaultLabel != null
                    && ((overclockTex != null && ReferenceEquals(cmd.icon, overclockTex))
                        || cmd.defaultLabel.StartsWith("Overclock", StringComparison.Ordinal)))
                {
                    ThingComp comp = __instance;
                    cmd.action = () => OpenSyncedOverclockMenu(comp);
                }
                yield return g;
            }
        }

        private static void OpenSyncedOverclockMenu(ThingComp comp)
        {
            if (comp == null || fOverclockMode == null)
                return;
            int mode = (int)fOverclockMode.GetValue(comp);
            var list = new List<FloatMenuOption>();
            if (mode != 0)
                list.Add(new FloatMenuOption("Off", () => SyncedSetPulseOverclock(comp, 0)));
            if (mode != 1)
                list.Add(new FloatMenuOption("Aggressive surveying: 2\u00d7 speed", () => SyncedSetPulseOverclock(comp, 1)));
            if (mode != 2)
                list.Add(new FloatMenuOption("No holds barred: 3\u00d7 speed", () => SyncedSetPulseOverclock(comp, 2)));
            Find.WindowStack.Add(new FloatMenu(list));
        }

        private static void SyncedSetPulseOverclock(ThingComp comp, int mode)
        {
            if (comp == null || fOverclockMode == null || comp.parent == null || comp.parent.Destroyed)
                return;
            mode = Mathf.Clamp(mode, 0, 2);
            fOverclockMode.SetValue(comp, mode);
            if (mode == 0)
                Messages.Message("Pulse emitter is surveying at normal speed.", comp.parent, MessageTypeDefOf.NeutralEvent);
            else if (mode == 1)
                Messages.Message("Pulse emitter is aggressively surveying at 2\u00d7 speed. Expect unforseen consequences.", comp.parent, MessageTypeDefOf.CautionInput);
            else
                Messages.Message("Pulse emitter is surveying indiscriminately at 3\u00d7 speed. Expect frequent consequences.", comp.parent, MessageTypeDefOf.ThreatSmall);
        }

        private static int GetDeterministicTick()
        {
            return Find.TickManager != null ? Find.TickManager.TicksGame : Time.frameCount;
        }

        private static IEnumerable<CodeInstruction> TranspileDefenseDesignate(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(typeof(Field1xWorksitesExpandedFixes), nameof(GetDeterministicTick));
            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].Calls(mGetFrameCount))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = helper;
                    replaced++;
                }
            }
            if (replaced == 0)
                Log.Warning(Tag + "Designator_BuildWorksiteDefense.DesignateSingleCell: no Time.frameCount calls found.");
            return codes;
        }

        private static void ResetDefenseFrames()
        {
            fLastNudgeFrame?.SetValue(null, -1);
            fLastRejectFrame?.SetValue(null, -1);
        }
    }

    // -------------------------------------------------------------------------
    // 3. GravshipFleet (asunib.gravshipfleet) — P0 #2 (Council-refined with DropJump)
    // -------------------------------------------------------------------------
    [MpCompatFor("asunib.gravshipfleet")]
    public class Field1xGravshipFleetFix
    {
        private const string Tag = "[MPCompat - FIELD1x GravshipFleet] ";
        private static MethodInfo mDropJump;

        public Field1xGravshipFleetFix(ModContentPack mod)
        {
            try
            {
                Type queueType = AccessTools.TypeByName("GravshipFleet.FleetDestinationQueue");
                if (queueType == null) return;

                mDropJump = AccessTools.DeclaredMethod(queueType, "DropJump", new[] { typeof(Thing) });
                MethodInfo mTakeJump = AccessTools.DeclaredMethod(queueType, "TakeJump", new[] { typeof(Thing), typeof(PlanetTile).MakeByRefType() });
                MethodInfo mOrderJump = AccessTools.DeclaredMethod(queueType, "OrderJump");
                MethodInfo mOrderFleet = AccessTools.DeclaredMethod(queueType, "OrderFleet");
                MethodInfo mOpenNextRitual = AccessTools.DeclaredMethod(queueType, "OpenNextRitual", Type.EmptyTypes);
                MethodInfo mReleaseHeld = AccessTools.DeclaredMethod(queueType, "ReleaseHeldEscorts", Type.EmptyTypes);
                Type fleetJumpType = AccessTools.TypeByName("GravshipFleet.FleetJump");
                MethodInfo mFleetOrder = fleetJumpType == null ? null : AccessTools.DeclaredMethod(fleetJumpType, "Order");

                int patched = 0;
                if (mOrderJump != null)
                {
                    MpCompat.harmony.Patch(mOrderJump, prefix: new HarmonyMethod(typeof(Field1xGravshipFleetFix), nameof(PreOrderJump)) { priority = Priority.First });
                    patched++;
                }
                if (mOrderFleet != null)
                {
                    MpCompat.harmony.Patch(mOrderFleet, prefix: new HarmonyMethod(typeof(Field1xGravshipFleetFix), nameof(PreOrderJump)) { priority = Priority.First });
                    patched++;
                }
                if (mFleetOrder != null)
                {
                    MpCompat.harmony.Patch(mFleetOrder, prefix: new HarmonyMethod(typeof(Field1xGravshipFleetFix), nameof(PreOrderJump)) { priority = Priority.First });
                    patched++;
                }
                if (mTakeJump != null)
                {
                    MpCompat.harmony.Patch(mTakeJump, prefix: new HarmonyMethod(typeof(Field1xGravshipFleetFix), nameof(PreTakeJump)) { priority = Priority.First });
                    patched++;
                }
                if (mOpenNextRitual != null)
                {
                    MpCompat.harmony.Patch(mOpenNextRitual, prefix: new HarmonyMethod(typeof(Field1xGravshipFleetFix), nameof(PreOpenNextRitual)) { priority = Priority.First });
                    patched++;
                }
                if (mReleaseHeld != null)
                {
                    MpCompat.harmony.Patch(mReleaseHeld, prefix: new HarmonyMethod(typeof(Field1xGravshipFleetFix), nameof(PreOpenNextRitual)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}installed {patched}/6 guards (OrderJump/OrderFleet/FleetJump.Order reject + TakeJump DropJump cleanup + OpenNextRitual/ReleaseHeldEscorts skip in MP).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreOrderJump()
        {
            if (!MP.IsInMultiplayer)
                return true;
            Messages.Message("Gravship Fleet multi-ship queued jump is disabled in Multiplayer; launch each gravship individually.", MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        private static bool PreTakeJump(object __instance, Thing console, out PlanetTile tile, ref bool __result)
        {
            tile = PlanetTile.Invalid;
            if (!MP.IsInMultiplayer)
                return true;

            if (__instance != null && console != null && mDropJump != null)
                mDropJump.Invoke(__instance, new object[] { console });
            __result = false;
            return false;
        }

        private static bool PreOpenNextRitual()
        {
            // Prevent SP-imported saves with non-empty jumpQueue from popping queued fleet rituals on render frames in MP,
            // while leaving GameComponentUpdate -> AskNext() intact for individual gravship TilePicker prompts.
            return !MP.IsInMultiplayer;
        }
    }

    // -------------------------------------------------------------------------
    // 4. Leo.Events Archotech Psychosis (Leo.EventsExpanded) — P0 #3
    //    Makes GameConditionTick & TryFindFakeFireCell deterministic across maps
    //    (replaces Find.CurrentMap and CameraDriver.CurrentViewRect in MP),
    //    isolates Verse.Rand in GameConditionDraw, and prevents draw-time
    //    mutations of saved fakeFires/damagedBuildings lists in MP.
    // -------------------------------------------------------------------------
    [MpCompatFor("Leo.EventsExpanded")]
    public class Field1xArchotechPsychosisFix
    {
        private const string Tag = "[MPCompat - FIELD1x ArchotechPsychosis] ";
        private static MethodInfo mGetCurrentMap;
        private static MethodInfo mGetCurrentViewRect;
        private static MethodInfo mRemoveDamagedBuildingAt;

        public Field1xArchotechPsychosisFix(ModContentPack mod)
        {
            try
            {
                Type condType = AccessTools.TypeByName("Leo.Events.GameCondition_ArchotechPsychosis");
                if (condType == null) return;

                mGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
                mGetCurrentViewRect = AccessTools.PropertyGetter(typeof(CameraDriver), nameof(CameraDriver.CurrentViewRect));
                Type stateType = condType.GetNestedType("PsychosisMapState", BindingFlags.Public | BindingFlags.NonPublic);
                mRemoveDamagedBuildingAt = stateType == null ? null : AccessTools.DeclaredMethod(stateType, "RemoveDamagedBuildingAt", new[] { typeof(int) });

                int patched = 0;

                // 1. Replace Find.CurrentMap inside GameConditionTick() with a deterministic map in MP
                MethodInfo mTick = AccessTools.DeclaredMethod(condType, "GameConditionTick", Type.EmptyTypes);
                if (mTick != null && mGetCurrentMap != null)
                {
                    MpCompat.harmony.Patch(mTick, transpiler: new HarmonyMethod(typeof(Field1xArchotechPsychosisFix), nameof(TranspileGameConditionTick)));
                    patched++;
                }

                // 2. Replace Find.CurrentMap and Find.CameraDriver.CurrentViewRect inside TryFindFakeFireCell(Map, out IntVec3)
                MethodInfo mFindFire = AccessTools.DeclaredMethod(condType, "TryFindFakeFireCell", new[] { typeof(Map), typeof(IntVec3).MakeByRefType() });
                if (mFindFire != null && mGetCurrentMap != null && mGetCurrentViewRect != null)
                {
                    MpCompat.harmony.Patch(mFindFire, transpiler: new HarmonyMethod(typeof(Field1xArchotechPsychosisFix), nameof(TranspileTryFindFakeFireCell)));
                    patched++;
                }

                // 3. Isolate Verse.Rand AND skip draw-time fakeFires.RemoveAt mutation in GameConditionDraw(Map)
                MethodInfo mDraw = AccessTools.DeclaredMethod(condType, "GameConditionDraw", new[] { typeof(Map) });
                if (mDraw != null)
                {
                    MpCompat.harmony.Patch(mDraw,
                        prefix: new HarmonyMethod(typeof(Field1xArchotechPsychosisFix), nameof(PreDrawIsolateRand)) { priority = Priority.First },
                        transpiler: new HarmonyMethod(typeof(Field1xArchotechPsychosisFix), nameof(TranspileGameConditionDraw)),
                        finalizer: new HarmonyMethod(typeof(Field1xArchotechPsychosisFix), nameof(FinDrawIsolateRand)) { priority = Priority.Last });
                    patched++;
                }

                // 4. Skip draw-time RemoveDamagedBuildingAt mutation in DrawFakeBuildingDamage
                MethodInfo mDrawDmg = AccessTools.DeclaredMethod(condType, "DrawFakeBuildingDamage");
                if (mDrawDmg != null && mRemoveDamagedBuildingAt != null)
                {
                    MpCompat.harmony.Patch(mDrawDmg, transpiler: new HarmonyMethod(typeof(Field1xArchotechPsychosisFix), nameof(TranspileDrawFakeBuildingDamage)));
                    patched++;
                }

                Log.Message($"{Tag}installed {patched}/4 guards (deterministic map tick, TryFindFakeFireCell fixed rect, draw Rand isolation + no draw-time list mutation).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static Map DeterministicPsychosisMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;
            Map home = Find.AnyPlayerHomeMap;
            if (home != null)
                return home;
            List<Map> maps = Find.Maps;
            return (maps != null && maps.Count > 0) ? maps[0] : null;
        }

        private static CellRect DeterministicOrCameraViewRect(CameraDriver driver, Map map)
        {
            if (MP.IsInMultiplayer && map != null)
                return CellRect.CenteredOn(map.Center, 35).ClipInsideMap(map);
            return driver.CurrentViewRect;
        }

        private static void RemoveAtIfNotMp(IList list, int index)
        {
            if (!MP.IsInMultiplayer)
                list.RemoveAt(index);
        }

        private static void RemoveDamagedIfNotMp(object state, int index)
        {
            if (!MP.IsInMultiplayer && state != null && mRemoveDamagedBuildingAt != null)
                mRemoveDamagedBuildingAt.Invoke(state, new object[] { index });
        }

        private static IEnumerable<CodeInstruction> TranspileGameConditionTick(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(typeof(Field1xArchotechPsychosisFix), nameof(DeterministicPsychosisMap));
            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].Calls(mGetCurrentMap))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = helper;
                    replaced++;
                }
            }
            if (replaced != 1)
                Log.Error($"{Tag}GameConditionTick expected 1 Find.CurrentMap call, found {replaced}!");
            return codes;
        }

        private static IEnumerable<CodeInstruction> TranspileTryFindFakeFireCell(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo mapHelper = AccessTools.Method(typeof(Field1xArchotechPsychosisFix), nameof(DeterministicPsychosisMap));
            MethodInfo rectHelper = AccessTools.Method(typeof(Field1xArchotechPsychosisFix), nameof(DeterministicOrCameraViewRect), new[] { typeof(CameraDriver), typeof(Map) });
            int mapHits = 0;
            int rectHits = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].Calls(mGetCurrentMap))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = mapHelper;
                    mapHits++;
                }
                else if (codes[i].Calls(mGetCurrentViewRect))
                {
                    // Static method TryFindFakeFireCell(Map map, out IntVec3 cell): arg 0 is Map map.
                    codes.Insert(i, new CodeInstruction(OpCodes.Ldarg_0));
                    i++;
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = rectHelper;
                    rectHits++;
                }
            }
            if (mapHits != 1 || rectHits != 1)
                Log.Error($"{Tag}TryFindFakeFireCell expected 1 CurrentMap + 1 CurrentViewRect, found map={mapHits} rect={rectHits}!");
            return codes;
        }

        private static IEnumerable<CodeInstruction> TranspileGameConditionDraw(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(typeof(Field1xArchotechPsychosisFix), nameof(RemoveAtIfNotMp), new[] { typeof(IList), typeof(int) });
            int hits = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].operand is MethodInfo mi && mi.Name == "RemoveAt" && mi.GetParameters().Length == 1 && mi.GetParameters()[0].ParameterType == typeof(int))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = helper;
                    hits++;
                }
            }
            if (hits != 1)
                Log.Warning($"{Tag}GameConditionDraw expected 1 RemoveAt(int), found {hits}.");
            return codes;
        }

        private static IEnumerable<CodeInstruction> TranspileDrawFakeBuildingDamage(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(typeof(Field1xArchotechPsychosisFix), nameof(RemoveDamagedIfNotMp), new[] { typeof(object), typeof(int) });
            int hits = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].Calls(mRemoveDamagedBuildingAt))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = helper;
                    hits++;
                }
            }
            if (hits != 1)
                Log.Warning($"{Tag}DrawFakeBuildingDamage expected 1 RemoveDamagedBuildingAt(int), found {hits}.");
            return codes;
        }

        private static void PreDrawIsolateRand(Map map, out bool __state)
        {
            if (MP.IsInMultiplayer)
            {
                int seed = Gen.HashCombineInt(Find.TickManager?.TicksGame ?? 0, (map?.uniqueID ?? 0) ^ 0x51A7C0DE);
                Rand.PushState(seed);
                __state = true;
            }
            else
            {
                __state = false;
            }
        }

        private static Exception FinDrawIsolateRand(Exception __exception, bool __state)
        {
            if (__state)
                Rand.PopState();
            return __exception;
        }
    }

    // -------------------------------------------------------------------------
    // 5. VehicleMapFramework (OELS.VehicleMapFramework) — P0 #11-12 + P1 Container & Wheel
    // -------------------------------------------------------------------------
    [MpCompatFor("OELS.VehicleMapFramework")]
    public class Field1xVmfSyncFixes
    {
        private const string Tag = "[MPCompat - FIELD1x VMF] ";

        // VehiclePawnWithMap
        private static FieldInfo fAllowEnter;
        private static FieldInfo fAllowExit;
        private static FieldInfo fInteriorMap;
        private static MethodInfo mClearReachability;

        // CompWirelessTransmitter
        private static FieldInfo fPowerMode;
        private static FieldInfo fMaxPushSetting;
        private static MethodInfo mDisconnect;
        private static FieldInfo fPushColor;
        private static FieldInfo fDrawColor;
        private static FieldInfo fTransmitColor;
        private static MethodInfo mBaseMap;
        private static int powerModeCount;

        // CompBuildableContainer
        private static FieldInfo fLeftToLoad;
        private static FieldInfo fGroupId;
        private static FieldInfo fGatherFromBaseMap;

        // Building_GravshipWheel
        private static FieldInfo fWheelFlipped;

        public Field1xVmfSyncFixes(ModContentPack mod)
        {
            try
            {
                int installed = 0;

                // P0 #11: VehiclePawnWithMap allowEnter / allowExit
                Type vpmType = AccessTools.TypeByName("VehicleMapFramework.VehiclePawnWithMap");
                Type reachCacheType = AccessTools.TypeByName("VehicleMapFramework.CrossMapReachabilityCache");
                if (vpmType != null)
                {
                    fAllowEnter = AccessTools.Field(vpmType, "allowEnter");
                    fAllowExit = AccessTools.Field(vpmType, "allowExit");
                    fInteriorMap = AccessTools.Field(vpmType, "interiorMap");
                    mClearReachability = reachCacheType == null ? null : AccessTools.DeclaredMethod(reachCacheType, "ClearCacheFor", new[] { typeof(Map), typeof(bool) });
                    MethodInfo mVpmGizmos = AccessTools.DeclaredMethod(vpmType, "GetGizmos", Type.EmptyTypes);
                    if (fAllowEnter != null && fAllowExit != null && mVpmGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xVmfSyncFixes), nameof(SyncedSetVehicleAccess));
                        MpCompat.harmony.Patch(mVpmGizmos, postfix: new HarmonyMethod(typeof(Field1xVmfSyncFixes), nameof(PostVehicleGizmos)));
                        installed++;
                    }
                }

                // P0 #12: CompWirelessTransmitter mode / Disconnect / maxPushSetting
                Type wtType = AccessTools.TypeByName("VehicleMapFramework.CompWirelessTransmitter");
                if (wtType != null)
                {
                    fPowerMode = AccessTools.Field(wtType, "mode");
                    fMaxPushSetting = AccessTools.Field(wtType, "maxPushSetting");
                    // Disconnect() is virtual on base class CompPowerNetLink (not declared on CompWirelessTransmitter)
                    mDisconnect = AccessTools.Method(wtType, "Disconnect", Type.EmptyTypes);
                    fPushColor = AccessTools.Field(wtType, "PushColor");
                    fDrawColor = AccessTools.Field(wtType, "DrawColor");
                    fTransmitColor = AccessTools.Field(wtType, "TransmitColor");
                    Type utilType = AccessTools.TypeByName("VehicleMapFramework.VehicleMapUtility");
                    mBaseMap = utilType == null ? null : AccessTools.Method(utilType, "BaseMap", new[] { typeof(Thing) });
                    MethodInfo mWtGizmos = AccessTools.DeclaredMethod(wtType, "CompGetGizmosExtra", Type.EmptyTypes);
                    if (fPowerMode != null && fMaxPushSetting != null && mDisconnect != null && mWtGizmos != null)
                    {
                        powerModeCount = Enum.GetValues(fPowerMode.FieldType).Length;
                        MP.RegisterSyncMethod(typeof(Field1xVmfSyncFixes), nameof(SyncedCycleTransmitterMode));
                        MP.RegisterSyncMethod(typeof(Field1xVmfSyncFixes), nameof(SyncedSetTransmitterMaxPush));
                        MpCompat.harmony.Patch(mWtGizmos, postfix: new HarmonyMethod(typeof(Field1xVmfSyncFixes), nameof(PostTransmitterGizmos)));
                        installed++;
                    }
                }

                // P1: CompBuildableContainer cancel load & gatherFromBaseMap
                Type bcType = AccessTools.TypeByName("VehicleMapFramework.CompBuildableContainer");
                if (bcType != null)
                {
                    fLeftToLoad = AccessTools.Field(bcType, "leftToLoad");
                    fGroupId = AccessTools.Field(bcType, "groupID");
                    fGatherFromBaseMap = AccessTools.Field(bcType, "gatherFromBaseMap");
                    MethodInfo mBcGizmos = AccessTools.DeclaredMethod(bcType, "CompGetGizmosExtra", Type.EmptyTypes);
                    if (fLeftToLoad != null && fGroupId != null && fGatherFromBaseMap != null && mBcGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xVmfSyncFixes), nameof(SyncedContainerCancelLoad));
                        MP.RegisterSyncMethod(typeof(Field1xVmfSyncFixes), nameof(SyncedContainerSetGather));
                        MpCompat.harmony.Patch(mBcGizmos, postfix: new HarmonyMethod(typeof(Field1xVmfSyncFixes), nameof(PostContainerGizmos)));
                        installed++;
                    }
                }

                // P1: Building_GravshipWheel flipped
                Type wheelType = AccessTools.TypeByName("VehicleMapFramework.Building_GravshipWheel");
                if (wheelType != null)
                {
                    fWheelFlipped = AccessTools.Field(wheelType, "flipped");
                    MethodInfo mWheelGizmos = AccessTools.DeclaredMethod(wheelType, "GetGizmos", Type.EmptyTypes);
                    if (fWheelFlipped != null && mWheelGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xVmfSyncFixes), nameof(SyncedFlipGravshipWheel));
                        MpCompat.harmony.Patch(mWheelGizmos, postfix: new HarmonyMethod(typeof(Field1xVmfSyncFixes), nameof(PostWheelGizmos)));
                        installed++;
                    }
                }

                Log.Message($"{Tag}installed {installed}/4 sync groups (VehiclePawnWithMap, WirelessTransmitter, BuildableContainer, GravshipWheel).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static IEnumerable<Gizmo> PostVehicleGizmos(IEnumerable<Gizmo> __result, Pawn __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            string lblEnter = inMp ? "VMF_AllowEnter".Translate().ToString() : null;
            string lblExit = inMp ? "VMF_AllowsGetOff".Translate().ToString() : null;

            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Toggle toggle)
                {
                    if (toggle.defaultLabel == lblEnter)
                    {
                        Pawn v = __instance;
                        toggle.toggleAction = () => SyncedSetVehicleAccess(v, true, !(bool)fAllowEnter.GetValue(v));
                    }
                    else if (toggle.defaultLabel == lblExit)
                    {
                        Pawn v = __instance;
                        toggle.toggleAction = () => SyncedSetVehicleAccess(v, false, !(bool)fAllowExit.GetValue(v));
                    }
                }
                yield return g;
            }
        }

        private static void SyncedSetVehicleAccess(Pawn vehicle, bool isEnter, bool value)
        {
            if (vehicle == null || vehicle.Destroyed) return;
            if (isEnter)
                fAllowEnter.SetValue(vehicle, value);
            else
                fAllowExit.SetValue(vehicle, value);
            if (fInteriorMap != null && mClearReachability != null)
            {
                if (fInteriorMap.GetValue(vehicle) is Map interior)
                    mClearReachability.Invoke(null, new object[] { interior, false });
            }
        }

        private static IEnumerable<Gizmo> PostTransmitterGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            string lblPush = inMp ? "VMF_PowerPush".Translate().ToString() : null;
            string lblDraw = inMp ? "VMF_PowerDraw".Translate().ToString() : null;
            string lblTransmit = inMp ? "VMF_PowerTransmit".Translate().ToString() : null;
            string lblReset = inMp ? "VMF_ResetPower".Translate().ToString() : null;

            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Action cmd && cmd.defaultLabel != null)
                {
                    ThingComp comp = __instance;
                    if (cmd.defaultLabel == lblPush || cmd.defaultLabel == lblDraw || cmd.defaultLabel == lblTransmit)
                    {
                        cmd.action = () => SyncedCycleTransmitterMode(comp);
                    }
                    else if (cmd.defaultLabel == "-1000W")
                    {
                        cmd.action = () => SyncedSetTransmitterMaxPush(comp, Mathf.Clamp((float)fMaxPushSetting.GetValue(comp) - 1000f, 0f, 5000f), false);
                    }
                    else if (cmd.defaultLabel == "-100W")
                    {
                        cmd.action = () => SyncedSetTransmitterMaxPush(comp, Mathf.Clamp((float)fMaxPushSetting.GetValue(comp) - 100f, 0f, 5000f), false);
                    }
                    else if (cmd.defaultLabel == lblReset)
                    {
                        cmd.action = () => SyncedSetTransmitterMaxPush(comp, 500f, true);
                    }
                    else if (cmd.defaultLabel == "+100W")
                    {
                        cmd.action = () => SyncedSetTransmitterMaxPush(comp, Mathf.Clamp((float)fMaxPushSetting.GetValue(comp) + 100f, 0f, 5000f), false);
                    }
                    else if (cmd.defaultLabel == "+1000W")
                    {
                        cmd.action = () => SyncedSetTransmitterMaxPush(comp, Mathf.Clamp((float)fMaxPushSetting.GetValue(comp) + 1000f, 0f, 5000f), false);
                    }
                }
                yield return g;
            }
        }

        private static void SyncedCycleTransmitterMode(ThingComp comp)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || powerModeCount <= 0) return;
            int cur = Convert.ToInt32(fPowerMode.GetValue(comp));
            int next = (cur + 1) % powerModeCount;
            object nextEnum = Enum.ToObject(fPowerMode.FieldType, next);
            fPowerMode.SetValue(comp, nextEnum);
            mDisconnect.Invoke(comp, null);

            string name = nextEnum.ToString();
            FieldInfo colorField = name == "Push" ? fPushColor : (name == "Draw" ? fDrawColor : fTransmitColor);
            if (colorField != null && colorField.GetValue(comp) is Color c)
                comp.parent.DrawColor = c;
        }

        private static void SyncedSetTransmitterMaxPush(ThingComp comp, float newVal, bool playTickSound)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed) return;
            newVal = Mathf.Clamp(newVal, 0f, 5000f);
            fMaxPushSetting.SetValue(comp, newVal);
            if (playTickSound && MP.IsExecutingSyncCommandIssuedBySelf)
                SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
            Map baseMap = mBaseMap != null ? mBaseMap.Invoke(null, new object[] { comp.parent }) as Map : comp.parent.Map;
            if (baseMap != null && comp.parent.Spawned)
                MoteMaker.ThrowText(comp.parent.DrawPos, baseMap, newVal.ToString("F0"), Color.white);
        }

        private static IEnumerable<Gizmo> PostContainerGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            string lblCancel = inMp ? "DesignatorCancel".Translate().ToString() : null;
            string lblGather = inMp ? "VMF_GatherFromBaseMap".Translate().ToString() : null;

            foreach (Gizmo g in __result)
            {
                if (inMp)
                {
                    if (g is Command_Toggle toggle && toggle.defaultLabel == lblGather)
                    {
                        ThingComp comp = __instance;
                        toggle.toggleAction = () => SyncedContainerSetGather(comp, !(bool)fGatherFromBaseMap.GetValue(comp));
                    }
                    else if (g is Command_Action cmd && cmd.defaultLabel == lblCancel)
                    {
                        ThingComp comp = __instance;
                        cmd.action = () => SyncedContainerCancelLoad(comp);
                    }
                }
                yield return g;
            }
        }

        private static void SyncedContainerCancelLoad(ThingComp comp)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed) return;
            if (fLeftToLoad.GetValue(comp) is IList list)
                list.Clear();
            fGroupId.SetValue(comp, -1);
        }

        private static void SyncedContainerSetGather(ThingComp comp, bool value)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed) return;
            fGatherFromBaseMap.SetValue(comp, value);
        }

        private static IEnumerable<Gizmo> PostWheelGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            string lblFlip = inMp ? "VMF_Flip".Translate().ToString() : null;

            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Action cmd && cmd.defaultLabel == lblFlip)
                {
                    Thing wheel = __instance;
                    cmd.action = () => SyncedFlipGravshipWheel(wheel);
                }
                yield return g;
            }
        }

        private static void SyncedFlipGravshipWheel(Thing wheel)
        {
            if (wheel == null || wheel.Destroyed) return;
            bool cur = (bool)fWheelFlipped.GetValue(wheel);
            fWheelFlipped.SetValue(wheel, !cur);
            if (wheel.Spawned && wheel.Map != null)
                wheel.DirtyMapMesh(wheel.Map);
        }
    }

    // -------------------------------------------------------------------------
    // 6. LocalImperialKnights (toxicbuckle565.imperialknightsoftherim) — P1
    //    Suppresses render-frame AutoDock() in MapComponentUpdate in MP;
    //    Building_KnightHangar.TickRare() already runs CheckDockArrival()->AutoDock()
    //    deterministically across all peers (including mid-game join/resync).
    // -------------------------------------------------------------------------
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    public class Field1xStowedKnightsFix
    {
        private const string Tag = "[MPCompat - FIELD1x StowedKnights] ";
        private static FieldInfo fLoadDocked;

        public Field1xStowedKnightsFix(ModContentPack mod)
        {
            try
            {
                Type stowedCompType = AccessTools.TypeByName("LIK.MapComponent_StowedKnights");
                if (stowedCompType == null) return;

                fLoadDocked = AccessTools.DeclaredField(stowedCompType, "loadDocked");
                MethodInfo mUpdate = AccessTools.DeclaredMethod(stowedCompType, "MapComponentUpdate", Type.EmptyTypes);
                if (fLoadDocked == null || mUpdate == null) return;

                MpCompat.harmony.Patch(mUpdate, prefix: new HarmonyMethod(typeof(Field1xStowedKnightsFix), nameof(PreUpdate)) { priority = Priority.First });
                Log.Message(Tag + "Suppressed render-frame MapComponentUpdate AutoDock in MP (TickRare handles docking deterministically).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreUpdate(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            if (!(bool)fLoadDocked.GetValue(__instance))
                fLoadDocked.SetValue(__instance, true);
        }
    }

    // -------------------------------------------------------------------------
    // 7. PipeSystem (OskarPotocki.VanillaFactionsExpanded.Core) — P1
    //    ProcessStack.FirstCanDo must NOT mutate saved currentProcess during UI draws.
    // -------------------------------------------------------------------------
    [MpCompatFor("OskarPotocki.VanillaFactionsExpanded.Core")]
    public class Field1xPipeSystemProcessStackFix
    {
        private const string Tag = "[MPCompat - FIELD1x PipeSystem] ";
        private static FieldInfo fProcesses;
        private static FieldInfo fCurrentProcess;
        private static MethodInfo mShouldDoNow;

        public Field1xPipeSystemProcessStackFix(ModContentPack mod)
        {
            try
            {
                Type stackType = AccessTools.TypeByName("PipeSystem.ProcessStack");
                Type procType = AccessTools.TypeByName("PipeSystem.Process");
                if (stackType == null || procType == null) return;

                fProcesses = AccessTools.DeclaredField(stackType, "processes");
                fCurrentProcess = AccessTools.DeclaredField(stackType, "currentProcess");
                mShouldDoNow = AccessTools.DeclaredMethod(procType, "ShouldDoNow", Type.EmptyTypes);
                MethodInfo mGetter = AccessTools.PropertyGetter(stackType, "FirstCanDo");
                if (fProcesses == null || fCurrentProcess == null || mShouldDoNow == null || mGetter == null) return;

                MpCompat.harmony.Patch(mGetter, prefix: new HarmonyMethod(typeof(Field1xPipeSystemProcessStackFix), nameof(PreFirstCanDo)) { priority = Priority.First });
                Log.Message(Tag + "ProcessStack.FirstCanDo UI read-only guard active.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreFirstCanDo(object __instance, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null)
                return true;

            object cur = fCurrentProcess.GetValue(__instance);
            if (cur != null)
            {
                __result = cur;
                return false;
            }

            if (fProcesses.GetValue(__instance) is IList list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    object proc = list[i];
                    if (proc != null && (bool)mShouldDoNow.Invoke(proc, null))
                    {
                        __result = proc;
                        return false;
                    }
                }
            }

            __result = null;
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 8. VFE Classical Senator Window & Double-Bribe Guard (OskarPotocki.VFE.Classical) — P1
    //    Owned solely in MPCompat17 (Compat_MP17 retired for Field v2).
    // -------------------------------------------------------------------------
    [MpCompatFor("OskarPotocki.VFE.Classical")]
    public class Field1xVfeClassicalSenatorGuard
    {
        private const string Tag = "[MPCompat - FIELD1x VFE Classical] ";
        private static Type dialogType;
        private static Type senatorsCompType;
        private static FieldInfo fCaravan;
        private static FieldInfo fFaction;
        private static FieldInfo fList;
        private static FieldInfo fPawn;
        private static FieldInfo fFavored;
        private static FieldInfo fCanBribe;
        private static MethodInfo mInfoFor;

        public Field1xVfeClassicalSenatorGuard(ModContentPack mod)
        {
            try
            {
                dialogType = AccessTools.TypeByName("VFEC.Senators.Dialog_SenatorInfo");
                senatorsCompType = AccessTools.TypeByName("VFEC.Senators.WorldComponent_Senators");
                Type infoType = AccessTools.TypeByName("VFEC.Senators.SenatorInfo");
                Type compatType = AccessTools.TypeByName("Multiplayer.Compat.VanillaFactionsClassical");
                if (dialogType == null || senatorsCompType == null || infoType == null || compatType == null)
                {
                    Log.Warning($"{Tag}target types missing (dialog={dialogType != null}, comp={senatorsCompType != null}, info={infoType != null}, compat={compatType != null}); guard skipped.");
                    return;
                }

                fCaravan = AccessTools.Field(dialogType, "Caravan");
                fFaction = AccessTools.Field(dialogType, "Faction");
                fList = AccessTools.Field(dialogType, "senatorInfo");
                fPawn = AccessTools.Field(infoType, "Pawn");
                fFavored = AccessTools.Field(infoType, "Favored");
                fCanBribe = AccessTools.Field(infoType, "CanBribe");
                mInfoFor = AccessTools.Method(senatorsCompType, "InfoFor", new[] { typeof(Pawn), typeof(Faction) });

                MethodInfo mBribe = AccessTools.DeclaredMethod(compatType, "SyncedBribeButton", new[] { typeof(int) });
                MethodInfo mQuest = AccessTools.DeclaredMethod(compatType, "SyncedQuestButton", new[] { typeof(int) });
                if (fCaravan == null || fFaction == null || fList == null || fPawn == null || fFavored == null || fCanBribe == null || mInfoFor == null || mBribe == null || mQuest == null)
                    return;

                MpCompat.harmony.Patch(mBribe, prefix: new HarmonyMethod(typeof(Field1xVfeClassicalSenatorGuard), nameof(PreBribe)) { priority = Priority.First });
                MpCompat.harmony.Patch(mQuest, prefix: new HarmonyMethod(typeof(Field1xVfeClassicalSenatorGuard), nameof(CloseLocalSenatorWindows)) { priority = Priority.First });
                Log.Message(Tag + "senator local-window and double-bribe guard active.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void CloseLocalSenatorWindows()
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || Find.WindowStack?.Windows == null)
                return;
            var snapshot = new List<Window>(Find.WindowStack.Windows);
            for (int i = 0; i < snapshot.Count; i++)
            {
                Window w = snapshot[i];
                if (w != null && dialogType.IsInstanceOfType(w) && fCaravan.GetValue(w) == null)
                    Find.WindowStack.TryRemove(w, false);
            }
        }

        private static bool PreBribe(int __0)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;
            CloseLocalSenatorWindows();
            if (Find.WindowStack?.Windows == null)
                return true;
            foreach (Window w in Find.WindowStack.Windows)
            {
                if (w != null && dialogType.IsInstanceOfType(w))
                {
                    if (fList.GetValue(w) is not IList shown || __0 < 0 || __0 >= shown.Count)
                        return true;
                    WorldComponent comp = Find.World?.components?.Find(c => c != null && senatorsCompType.IsInstanceOfType(c));
                    if (comp == null)
                        return false;
                    object senator = mInfoFor.Invoke(comp, new[] { fPawn.GetValue(shown[__0]), fFaction.GetValue(w) });
                    return senator != null && !(bool)fFavored.GetValue(senator) && (bool)fCanBribe.GetValue(senator);
                }
            }
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 9. Tyranidmod (lee4733.tyranid) — Conditional P0 (GameComponent_TyranidGift)
    //    Syncs AcceptGift / DeclineGift so even if enableGiftEvent is turned on,
    //    both PCs run the exact same Rand.Chance(0.5f) + drop pod once.
    // -------------------------------------------------------------------------
    [MpCompatFor("lee4733.tyranid")]
    public class Field1xTyranidGiftSync
    {
        private const string Tag = "[MPCompat - FIELD1x TyranidGift] ";
        private static Type compType;
        private static MethodInfo mAccept;
        private static MethodInfo mDecline;

        public Field1xTyranidGiftSync(ModContentPack mod)
        {
            try
            {
                compType = AccessTools.TypeByName("Tyranidmod.GameComponent_TyranidGift");
                if (compType == null) return;

                mAccept = AccessTools.DeclaredMethod(compType, "AcceptGift", new[] { typeof(Map) });
                mDecline = AccessTools.DeclaredMethod(compType, "DeclineGift", Type.EmptyTypes);
                if (mAccept == null || mDecline == null) return;

                MP.RegisterSyncMethod(typeof(Field1xTyranidGiftSync), nameof(SyncedAcceptGift));
                MP.RegisterSyncMethod(typeof(Field1xTyranidGiftSync), nameof(SyncedDeclineGift));
                MpCompat.harmony.Patch(mAccept, prefix: new HarmonyMethod(typeof(Field1xTyranidGiftSync), nameof(PreAcceptGift)) { priority = Priority.First });
                MpCompat.harmony.Patch(mDecline, prefix: new HarmonyMethod(typeof(Field1xTyranidGiftSync), nameof(PreDeclineGift)) { priority = Priority.First });
                Log.Message(Tag + "AcceptGift and DeclineGift synced.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreAcceptGift(Map map)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            SyncedAcceptGift(map);
            return false;
        }

        private static bool PreDeclineGift()
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            SyncedDeclineGift();
            return false;
        }

        private static void SyncedAcceptGift(Map map)
        {
            GameComponent comp = Current.Game?.GetComponent(compType);
            if (comp != null)
                mAccept.Invoke(comp, new object[] { map });
        }

        private static void SyncedDeclineGift()
        {
            GameComponent comp = Current.Game?.GetComponent(compType);
            if (comp != null)
                mDecline.Invoke(comp, null);
        }
    }
}
