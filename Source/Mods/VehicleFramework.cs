using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>Vehicle Framework by SmashPhil</summary>
    /// <remarks>
    /// FIXES row 46 (17 Oct 2026, found by the REA static sweep, row 44). The 1.6 build that 1.7 loads has no MP code and
    /// does vehicle work off the main thread, so what a tick sees depends on thread timing on each PC:
    /// <list type="bullet">
    /// <item>region / reachability / pathing updates go to a per-map SmashTools.DedicatedThread whenever
    /// <c>VehiclePathingSystem.ThreadAvailable</c> (settings <c>debugUseMultithreading</c> defaults to true);</item>
    /// <item>vehicle paths and the world path grid run through <c>SmashTools.TaskManager.Run</c> (Task.Run); the pather
    /// skips ticks while a path is "Calculating";</item>
    /// <item><c>VehicleRegionGrid.GetAllRegions</c> fills a shared list from Parallel.ForEach (racy Add, order per run),
    /// <c>VehiclePathingSystem.GenerateRegionsParallel</c> builds the grids of all vehicle defs in parallel.</item>
    /// </list>
    /// In MP: ThreadAvailable reports false (VF's own synchronous branches run), TaskManager.Run executes the action
    /// inline and returns a finished task, GetAllRegions runs the same loop in cell order on the main thread, and
    /// GenerateRegionsParallel calls VF's own sequential GenerateRegions. Single player is unchanged.
    /// <para>
    /// Live co-op session 22 Oct 2026 (err-vf-landing): VF's targeters (landing / strafe / launch pickers, the world
    /// targeter) are process-wide singletons that VF stops only on Game.Dispose. MP's join-point, resync and rejoin reloads
    /// never dispose the Game, so a picker open at an autosave kept the old game's MapParent and threw a
    /// NullReferenceException every frame (6,148 times), and a click to land threw too. Step 5 stops them when MP clears
    /// the old maps. Step 6: VF also reads the landing picker's state inside game logic (map removal, game over), which is
    /// one player's UI in MP; it reads as "not targeting" in MP so every PC decides the same.
    /// </para>
    /// <para>
    /// Step 7 (PatchCaravanDialog):
    /// Caravan forming (err_mf_settle lane c, 22 Oct 2026): VF prefixes <c>Dialog_FormCaravan.TrySend</c> with
    /// <c>Vehicles.Patch_FormCaravanDialog.TryAndSendWithVehicles</c>, whose first line reads <c>CaravanFormation.formation.Reform</c>. That
    /// static is only filled by VF's PostOpen hook, which returns early when <c>thisWindowInstanceEverOpened</c> is true, and Multiplayer's
    /// <c>CaravanFormingSession.PrepareDummyDialog</c> sets that flag before the window opens - so for Multiplayer's
    /// <c>CaravanFormingProxy</c> window <c>formation</c> stays null and every press of Send throws a NullReferenceException (live log 22 Oct,
    /// 19:53-19:54, three times) before MP's synced <c>TryFormAndSendCaravan</c> is ever reached. VF's own vehicle path forms the caravan locally
    /// (<c>VehicleCaravanFormingUtility.StartFormingCaravan</c> / <c>ReformInstantly</c>, nothing synced), so initialising <c>formation</c> would
    /// turn the exception into a desync. Instead, for the proxy window only: a vehicle in the caravan = reject message and no send; no vehicle =
    /// skip VF's body and let vanilla TrySend run (MP's own prefixes then send the synced command). VF's "Change route" replacement
    /// (<c>WorldRoutePannerReroute</c>) has the same dereference on its vehicle branch; for the proxy the plain vanilla route planner starts.
    /// Full vehicle caravans in co-op are NOT supported here (they would need VF's caravan creation synced).
    /// Status: [unverified] - compiled only, not run in game.
    /// </para>
    /// <para>
    /// Step 8 (FIXES row 285, live 28 Oct 2026 22:20): the same null <c>CaravanFormation.formation</c> (and no split dialog, so
    /// <c>CaravanFormation.Current</c> is null) breaks the vehicle cards on VF's Vehicles tab of the proxy window. Ticking a vehicle opens
    /// <c>Dialog_AssignSeats(CaravanFormation.Current, ...)</c>; its Confirm (<c>FinalizeSeats</c>) changes the transferables on this PC only
    /// and then throws at <c>parent.NotifyTransferablesChanged()</c>. Unticking throws at
    /// <c>CaravanFormation.Current.NotifyTransferablesChanged()</c> in <c>TransferableVehicleWidget.DrawCard</c>. In MP with no current
    /// formation: the seat window does not open (same reject message as Send, since step 7 refuses vehicle caravans anyway, and its
    /// unsynced seat writes could make the PCs send different caravans), and the untick skips the null notify.
    /// </para>
    /// <para>
    /// Step 9 (FIXES row 273, Sea 28/29 Oct: "reform caravan ... my guy does not show up in the list"): VF replaces the window's tab bar
    /// (<c>FormCaravanTabsTranspiler</c>) with its static tab list, which <c>CreateTabListPostOpen</c> fills only on a first open. MP's
    /// proxy window always counts as opened before (see step 7), so it had no tab bar, and VF's static <c>selectedTab</c> stays on the
    /// Vehicles tab (10) after any caravan window closes: the window showed only the Vehicles list, never the pawns. For the proxy, and
    /// only when the tab list is empty: VF builds its tab list as for a first open, then <c>CaravanFormation.formation</c> is set back to
    /// null (steps 7 and 8 need it null) and the Pawns tab is selected. UI only, nothing synced.
    /// </para>
    /// <para>
    /// FIXES row 358 (2 Nov 2026): the Referenced assembly's VehicleFramework (Source_Referenced\VehicleFrameworkCaravanForming.cs) makes
    /// vehicle caravans work in Multiplayer's caravan window: seat Confirm, vehicle untick and VF's send steps are synced commands, and
    /// VF's seat list is game state kept the same on every PC. When it installed (<see cref="VehicleFrameworkCaravanSync.Installed"/>):
    /// step 9 keeps VF's formation for the window (no reset to null), so step 8's seat window opens; step 7 lets VF's send code run
    /// when the formation is this window's. Not installed = steps 7, 8 and 9 as before (vehicle caravans refused).
    /// </para>
    /// </remarks>
    [MpCompatFor("SmashPhil.VehicleFramework")]
    public class VehicleFramework
    {
        private const string LogPrefix = "[MPCompat - Vehicle Framework] ";

        // Vehicles.VehicleRegionGrid
        private static AccessTools.FieldRef<object, object> regionUpdaterField;
        private static AccessTools.FieldRef<object, object> mappingField;
        private static FastInvokeHandler getRegionAt;
        // Vehicles.VehicleRegionAndRoomUpdater.Enabled
        private static FastInvokeHandler updaterEnabled;
        // Vehicles.VehicleRegion.valid
        private static AccessTools.FieldRef<object, bool> regionValidField;
        // Vehicles.VehiclePathingSystem.GenerateRegions() (sequential twin of GenerateRegionsParallel)
        private static FastInvokeHandler generateRegions;
        // Vehicles.Targeters.ClearAllTargeters() (private static), Vehicles.LandingTargeter.Instance / .targeterQueue
        private static FastInvokeHandler clearAllTargeters;
        private static FastInvokeHandler landingTargeterInstance;
        private static AccessTools.FieldRef<object, Queue<Action>> landingTargeterQueueField;
        // Vehicles.LandingTargeter.get_Instance(), Vehicles.BaseTargeter.get_IsTargeting() (step 6 transpiler)
        private static MethodInfo landingInstanceGetter;
        private static MethodInfo isTargetingGetter;
        private static FastInvokeHandler isTargeting;

        // Caravan forming through Multiplayer's CaravanFormingProxy (MP-Compat does not reference Multiplayer.dll: compared by name).
        private const string CaravanFormingProxyTypeName = "Multiplayer.Client.CaravanFormingProxy";
        // Vehicles.VehiclePawn
        private static Type vehiclePawnType;
        // Step 8: Vehicles.World.CaravanFormation.get_Current(), Vehicles.World.ICaravanInfo.NotifyTransferablesChanged(),
        // Vehicles.World.Dialog_AssignSeats
        private static MethodInfo caravanFormationCurrent;
        private static MethodInfo notifyTransferablesChanged;
        private static Type assignSeatsType;
        // Row 358: Vehicles.World.FormationInfo.get_Dialog()
        private static MethodInfo formationDialogGetter;

        // F.80: the local Vehicle Framework fork (rows 271 285 360 361 216 204) has LandingTargeter.ClearQueue(), added in its row 216
        // commit; the stock dll has none. With the fork the patches below for those rows are skipped (steps 5, 7, 8, 10, 11).
        private static bool forkLoaded;

        public VehicleFramework(ModContentPack mod)
        {
            forkLoaded = ForkDetect.HasMethod("Vehicle Framework", "Vehicles.LandingTargeter", "ClearQueue");
            var pathingSystemType = FindType("Vehicles.VehiclePathingSystem");
            var regionGridType = FindType("Vehicles.VehicleRegionGrid");
            var regionType = FindType("Vehicles.VehicleRegion");
            var updaterType = FindType("Vehicles.VehicleRegionAndRoomUpdater");
            var taskManagerType = FindType("CoreLib.Performance.TaskManager");

            // 1. No dedicated thread work in MP.
            var threadAvailable = AccessTools.DeclaredPropertyGetter(pathingSystemType, "ThreadAvailable")
                                  ?? throw new MissingMethodException(pathingSystemType.FullName, "get_ThreadAvailable");
            MpCompat.harmony.Patch(threadAvailable, prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(NoThreadInMp)));

            // 2. Tasks run inline in MP.
            var run = AccessTools.DeclaredMethod(taskManagerType, "Run", [typeof(Action), typeof(CancellationToken)])
                      ?? throw new MissingMethodException(taskManagerType.FullName, "Run(Action, CancellationToken)");
            MpCompat.harmony.Patch(run, prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(RunInlineInMp)));

            // 3. Region list in a fixed order.
            regionUpdaterField = AccessTools.FieldRefAccess<object>(regionGridType, "regionUpdater");
            mappingField = AccessTools.FieldRefAccess<object>(regionGridType, "map");
            getRegionAt = MethodInvoker.GetHandler(GetDeclaredMethod(regionGridType, "GetRegionAt", [typeof(int)]));
            updaterEnabled = MethodInvoker.GetHandler(AccessTools.DeclaredPropertyGetter(updaterType, "Enabled")
                                                      ?? throw new MissingMethodException(updaterType.FullName, "get_Enabled"));
            regionValidField = AccessTools.FieldRefAccess<bool>(regionType, "valid");
            MpCompat.harmony.Patch(GetDeclaredMethod(regionGridType, "GetAllRegions"),
                prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(SequentialGetAllRegions)));

            // 4. Grids of all vehicle defs built one after the other.
            generateRegions = MethodInvoker.GetHandler(GetDeclaredMethod(pathingSystemType, "GenerateRegions", Type.EmptyTypes));
            MpCompat.harmony.Patch(GetDeclaredMethod(pathingSystemType, "GenerateRegionsParallel", Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(SequentialGenerateRegions)));

            // 5. Stop VF's targeters before MP clears the old game (every MP reload path goes through ClearAllMapsAndWorld),
            //    as vanilla's load does through Game.Dispose (Vehicles.Targeters: GameEvent.OnGameDisposing += ClearAllTargeters).
            //    Steps 5, 6 and 7 come from separate fixes (FIXES rows 216, 217, 204): each in its own try so one failing patch
            //    cannot leave the others uninstalled (live22 merge review, 23 Oct).
            try
            {
                var landingTargeterType = FindType("Vehicles.LandingTargeter");
                clearAllTargeters = MethodInvoker.GetHandler(GetDeclaredMethod(FindType("Vehicles.Targeters"), "ClearAllTargeters", Type.EmptyTypes));
                landingInstanceGetter = AccessTools.DeclaredPropertyGetter(landingTargeterType, "Instance")
                                        ?? throw new MissingMethodException(landingTargeterType.FullName, "get_Instance");
                landingTargeterInstance = MethodInvoker.GetHandler(landingInstanceGetter);
                landingTargeterQueueField = AccessTools.FieldRefAccess<Queue<Action>>(landingTargeterType, "targeterQueue");
                // F.80 row 216: the fork clears the targeters itself on GameEvent.OnWorldUnloading (same ClearAllMapsAndWorld point)
                if (!forkLoaded)
                    MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)),
                        prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(StopTargetersBeforeReload)));
            }
            catch (Exception e)
            {
                Log.Error("MPCompat :: Vehicle Framework step 5 (stop targeters before reload, FIXES row 216) not installed: " + e);
            }

            // 6. The landing picker's state is not read by game logic in MP.
            try
            {
                var baseTargeterType = FindType("Vehicles.BaseTargeter");
                isTargetingGetter = AccessTools.DeclaredPropertyGetter(baseTargeterType, "IsTargeting")
                                    ?? throw new MissingMethodException(baseTargeterType.FullName, "get_IsTargeting");
                isTargeting = MethodInvoker.GetHandler(isTargetingGetter);
                // Postfixes on MapPawns.AnyPawnBlockingMapRemoval and GameEnder.CheckOrUpdateGameOver
                MpCompat.harmony.Patch(GetDeclaredMethod(FindType("Vehicles.Patch_MapHandling"), "AnyVehicleBlockingMapRemoval"),
                    transpiler: new HarmonyMethod(typeof(VehicleFramework), nameof(PickerStateNotInSim)));
                MpCompat.harmony.Patch(GetDeclaredMethod(FindType("Vehicles.Patch_WorldHandling"), "GameEnderWithVehicles"),
                    transpiler: new HarmonyMethod(typeof(VehicleFramework), nameof(PickerStateNotInSim)));
            }
            catch (Exception e)
            {
                Log.Error("MPCompat :: Vehicle Framework step 6 (picker state out of game logic, FIXES row 217) not installed: " + e);
            }

            // 7. Caravan forming through Multiplayer's CaravanFormingProxy window: VF's Send / Change route code reads a static that is
            // null for that window.
            try
            {
                PatchCaravanDialog();
            }
            catch (Exception e)
            {
                Log.Error("MPCompat :: Vehicle Framework step 7 (caravan forming window, FIXES row 204) not installed: " + e);
            }

            // 8. Vehicle cards in Multiplayer's caravan window: seat window and untick read the null CaravanFormation.Current.
            try
            {
                // lab switch row 285 (wave H, 17 Nov): SITE gate in NoSeatWindowWithoutFormation (WindowStack.Add prefix); the
                // DrawCard transpiler is gated at install inside PatchVehicleCards. off = old behaviour
                PatchVehicleCards();
            }
            catch (Exception e)
            {
                Log.Error("MPCompat :: Vehicle Framework step 8 (vehicle seat window in caravan forming, FIXES row 285) not installed: " + e);
            }

            // 9. Tab bar of Multiplayer's caravan window: VF builds it only on a first open, so the window showed only the Vehicles tab.
            try
            {
                PatchProxyTabs();
            }
            catch (Exception e)
            {
                Log.Error("MPCompat :: Vehicle Framework step 9 (caravan window tabs, FIXES row 273) not installed: " + e);
            }

            // 10. VF's MassUsage transpiler (IgnorePawnGearAndInventoryMassTranspiler) passes local 4 as the pawn, which is null in the
            // corpse branch: PawnMassUsageInVehicle(float, Pawn) then throws every frame in the reform window. Null pawn = mass unchanged.
            try
            {
                // lab switch row 271 (wave H, 17 Nov): SITE gate in PrePawnMassUsageInVehicle; off = old behaviour
                // F.80 row 271: the fork has the null pawn guard in PawnMassUsageInVehicle itself
                var massMethod = GetDeclaredMethod(FindType("Vehicles.Patch_CaravanHandling"), "PawnMassUsageInVehicle");
                var massParams = massMethod.GetParameters();
                if (massParams.Length == 2 && massParams[1].ParameterType == typeof(Thing))
                    // Newer build: PawnMassUsageInVehicle(float, Thing thing) resolves a Corpse to its InnerPawn and returns 0 for none, no NRE.
                    Log.Message("MPCompat :: Vehicle Framework step 10 (null pawn in caravan mass, FIXES row 271) not needed: this build's PawnMassUsageInVehicle(float, Thing) handles a null pawn itself, registered.");
                else if (!forkLoaded)
                    MpCompat.harmony.Patch(massMethod, prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(PrePawnMassUsageInVehicle)));
            }
            catch (Exception e)
            {
                Log.Error("MPCompat :: Vehicle Framework step 10 (null pawn in caravan mass, FIXES row 271) not installed: " + e);
            }

            // 11. Rows 361 / 360: the pawns VF appends to CaravanFormingUtility.AllSendablePawns (those aboard vehicles).
            try
            {
                PatchSendablePawnsAboard();
            }
            catch (Exception e)
            {
                Log.Error("MPCompat :: Vehicle Framework step 11 (sendable pawns aboard vehicles, FIXES rows 361/360) not installed: " + e);
            }

            // 12. Row 493: Vehicles.CellFinderExtended.mapEdgeCells reset on game load.
            PatchMapEdgeCellsReset();

            // 13. Native memory leak fix (SP + MP): skip throwaway VehiclePathingSystem allocation during Map.ExposeData LoadingVars,
            //     complete PathFinderManager.Dispose() (null-safe + HeuristicGrid + ScalarGrid + BuildingGrid event unsubscribe),
            //     and complete VehiclePathingSystem.Dispose() / MapRemoved() (ReleaseThread + PathGridDebouncer + costGrid + ThreadLocal).
            try
            {
                PatchNativeMemoryLeakFixes(pathingSystemType, regionGridType);
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}step 13 (native memory leak fixes) not installed: {e}");
            }

            // 14. Phase 3 Fix Wave 1: skip camera-gated vehicle exhaust/fishing mote spawns in MP
            //     (CompFueledTravel.DrawMotes + MoteGenerator.ThrowMote called by DrawMotes & JobDriver_IdleVehicle).
            try
            {
                var skipInMp = new HarmonyMethod(typeof(VehicleFramework), nameof(SkipMotesInMp)) { priority = Priority.First };
                int motePatched = 0;
                var drawMotes = AccessTools.DeclaredMethod("Vehicles.CompFueledTravel:DrawMotes");
                if (drawMotes != null)
                {
                    MpCompat.harmony.Patch(drawMotes, prefix: skipInMp);
                    motePatched++;
                }
                else
                    Log.Warning(LogPrefix + "step 14: Vehicles.CompFueledTravel:DrawMotes not found");

                var throwMote = AccessTools.DeclaredMethod("Vehicles.MoteGenerator:ThrowMote");
                if (throwMote != null)
                {
                    MpCompat.harmony.Patch(throwMote, prefix: skipInMp);
                    motePatched++;
                }
                else
                    Log.Warning(LogPrefix + "step 14: Vehicles.MoteGenerator:ThrowMote not found");

                Log.Message($"{LogPrefix}step 14: skipped camera-gated vehicle motes in MP ({motePatched}/2 targets).");
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}step 14 (skip vehicle motes in MP) not installed: {e}");
            }
        }

        private static bool SkipMotesInMp() => !MP.IsInMultiplayer;

        // Row 493 (27 Nov 2026): Vehicles.CellFinderExtended keeps a static List<IntVec3> mapEdgeCells (+ mapEdgeCellsSize).
        // CacheAndShuffleMapEdgeCells builds it only when empty or the map size changed, then shuffles it in place with Rand;
        // TryFindRandomEdgeCellWith returns the first valid cell in that order. Nothing saves or resets it, so a PC that has shuffled
        // N times and a PC that just loaded pick different vehicle edge cells from the same Rand draws. Multiplayer resets only the
        // vanilla twin (MultiplayerGame.cs:44 CellFinder.mapEdgeCells = null). Fix: same reset for the Vehicles one in a Game.LoadGame
        // prefix, in MP only (single player is unchanged). Every PC reloads at snapshot points (SaveAndReload / ReloadGame).
        // Decompile: Vehicles.CellFinderExtended.cs:18,20,510-520,543,766-777. LabOff row 493 = old behaviour.
        private static FieldInfo mapEdgeCellsField, mapEdgeCellsSizeField;

        private static void PatchMapEdgeCellsReset()
        {
            if (LabOff.Row(493))
            {
                Log.Message(LogPrefix + "row 493: LabOff, CellFinderExtended.mapEdgeCells reset NOT installed");
                return;
            }

            try
            {
                var type = AccessTools.TypeByName("Vehicles.CellFinderExtended");
                mapEdgeCellsField = type == null ? null : AccessTools.DeclaredField(type, "mapEdgeCells");
                mapEdgeCellsSizeField = type == null ? null : AccessTools.DeclaredField(type, "mapEdgeCellsSize");
                if (mapEdgeCellsField == null || mapEdgeCellsSizeField == null)
                {
                    Log.Error(LogPrefix + "row 493: Vehicles.CellFinderExtended.mapEdgeCells / mapEdgeCellsSize not found, reset not installed");
                    return;
                }

                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.LoadGame)),
                    prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(PreLoadGameMapEdgeCells)));
                Log.Message(LogPrefix + "row 493: CellFinderExtended.mapEdgeCells reset on game load");
            }
            catch (Exception e)
            {
                Log.Error(LogPrefix + "row 493: reset not installed: " + e);
            }
        }

        private static void PreLoadGameMapEdgeCells()
        {
            if (!MP.IsInMultiplayer)
                return;

            mapEdgeCellsField.SetValue(null, null);
            mapEdgeCellsSizeField.SetValue(null, Activator.CreateInstance(mapEdgeCellsSizeField.FieldType));
        }

        // Step 11: Vehicles.Ext_Vehicles.GetVehicle(this Pawn) (static, null = not aboard a vehicle)
        private static FastInvokeHandler getPawnVehicle;
        private static bool sendablePawnsLogged;

        // Rows 361 / 360: VF's postfix on CaravanFormingUtility.AllSendablePawns (Patch_FormCaravanDialog.AllSendablePawnsInVehicles, Harmony id
        // "SmashPhil.VehicleFramework") appends AllPawnsAboard of EVERY vehicle on the map, in VehiclePositionManager.claimants order. Vanilla's
        // own list is faction-checked, VF's append is not. Ours is a postfix with Priority.Last, after VF's id, so it sees VF's finished list.
        private static void PatchSendablePawnsAboard()
        {
            getPawnVehicle = MethodInvoker.GetHandler(GetDeclaredMethod(FindType("Vehicles.Ext_Vehicles"), "GetVehicle", [typeof(Pawn)]));

            // F.80 rows 361 / 360: the fork filters AllPawnsAboard by faction and keeps claimants in thingIDNumber order itself
            if (forkLoaded)
                return;
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(CaravanFormingUtility), nameof(CaravanFormingUtility.AllSendablePawns)),
                postfix: new HarmonyMethod(typeof(VehicleFramework), nameof(PostAllSendablePawns))
                {
                    priority = Priority.Last,
                    after = ["SmashPhil.VehicleFramework"]
                });
        }

        // Pawns aboard are the entries that are not spawned and have a vehicle (vanilla's list is spawned pawns only), so everything else
        // stays untouched and in place. Row 361: aboard pawns whose vehicle is not this faction's, or who fail VF's own test in
        // CaravanHelper.AllSendablePawnsInVehicles (pawn is the player's, a prisoner of the colony, or a capturable downed pawn), are dropped:
        // in MP Faction.OfPlayer is the issuer's faction while the session is built, so the list is the same on every PC.
        // Row 360: the rest goes after the others in thingIDNumber order, not in claimants order (that list is reordered on every move
        // and not saved).
        private static List<Pawn> PostAllSendablePawns(List<Pawn> __result, bool allowCapturableDownedPawns)
        {
            if (!MP.IsInMultiplayer || __result == null)
                return __result;

            try
            {
                var rowOff = LabOff.Row(361); // row 361 off: keep every aboard pawn (no faction test), row 360 sort stays
                var args = new object[1];
                HashSet<Pawn> aboard = null;
                List<Pawn> keep = null;
                for (var i = 0; i < __result.Count; i++)
                {
                    var pawn = __result[i];
                    if (pawn == null || pawn.Spawned)
                        continue;
                    args[0] = pawn;
                    if (getPawnVehicle(null, args) is not Pawn vehicle)
                        continue;
                    aboard ??= [];
                    keep ??= [];
                    aboard.Add(pawn);
                    if (rowOff || vehicle.Faction == Faction.OfPlayer && (pawn.Faction == Faction.OfPlayer || pawn.IsPrisonerOfColony ||
                        (allowCapturableDownedPawns && pawn.Downed && !pawn.mindState.WillJoinColonyIfRescued && CaravanUtility.ShouldAutoCapture(pawn, Faction.OfPlayer))))
                        keep.Add(pawn);
                }

                if (aboard == null)
                    return __result;

                // lab switch row 360 (wave 2, 17 Nov): off = old behaviour
                if (!LabOff.Row(360)) keep.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
                __result.RemoveAll(aboard.Contains);
                __result.AddRange(keep);
            }
            catch (Exception e)
            {
                if (sendablePawnsLogged)
                    return __result;
                sendablePawnsLogged = true;
                Log.Error($"{LogPrefix}could not filter the pawns aboard vehicles in the caravan list (FIXES rows 361/360), list left as Vehicle Framework made it: {e}");
            }

            return __result;
        }

        // Step 10: the mass passes through unchanged for a null pawn (a corpse), as VF does for a pawn not in a vehicle.
        private static bool PrePawnMassUsageInVehicle(float massUsage, Pawn pawn, ref float __result)
        {
            if (pawn != null)
                return true;
            // lab switch row 271 (wave H, 17 Nov): off = old behaviour (null pawn reaches VF's original: NRE)
            if (LabOff.Row(271)) return true;
            __result = massUsage;
            return false;
        }

        // Step 9: Vehicles.World.CaravanFormation.formation, Vehicles.Patch_FormCaravanDialog.selectedTab (both static)
        private static FieldInfo caravanFormationField;
        private static FieldInfo vfSelectedTabField;

        private static void PatchProxyTabs()
        {
            var formDialogPatchType = FindType("Vehicles.Patch_FormCaravanDialog");
            caravanFormationField = AccessTools.DeclaredField(FindType("Vehicles.World.CaravanFormation"), "formation")
                                    ?? throw new MissingFieldException("Vehicles.World.CaravanFormation", "formation");
            vfSelectedTabField = AccessTools.DeclaredField(formDialogPatchType, "selectedTab")
                                 ?? throw new MissingFieldException(formDialogPatchType.FullName, "selectedTab");

            MpCompat.harmony.Patch(
                GetDeclaredMethod(formDialogPatchType, "CreateTabListPostOpen",
                    [typeof(Dialog_FormCaravan), typeof(Map), typeof(List<TabRecord>), typeof(bool)]),
                prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(PreCreateTabListPostOpen)),
                finalizer: new HarmonyMethod(typeof(VehicleFramework), nameof(FinalCreateTabListPostOpen)));

            Log.Message($"{LogPrefix}caravan window tabs installed (Multiplayer's caravan window gets VF's tab bar and opens on the Pawns tab)");
        }

        // Prefix on Vehicles.Patch_FormCaravanDialog.CreateTabListPostOpen(Dialog_FormCaravan formCaravan, Map map, List<TabRecord> tabsList,
        // bool thisWindowInstanceEverOpened), static, read by position. For the proxy with an empty tab list, VF runs its first-open branch.
        // An open after the route planner keeps its tabs (VF clears the list in PostClose only when not choosing a route), so no duplicates.
        private static void PreCreateTabListPostOpen(Dialog_FormCaravan __0, List<TabRecord> __2, ref bool __3, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !__3 || __2 == null || __2.Count > 0 || !IsCaravanFormingProxy(__0))
                return;

            // lab switch row 273 (package G, 17 Nov): off = old behaviour
            if (LabOff.Row(273)) return;
            __3 = false;
            __state = true;
        }

        // Finalizer (runs on an exception too): undo the formation VF just made for the proxy, select the Pawns tab.
        // Row 358: with the Referenced assembly's synced vehicle caravans installed, the formation stays (its seat window and send code
        // need it; it is this PC's UI only, and every command swaps in its own).
        private static void FinalCreateTabListPostOpen(bool __state)
        {
            if (!__state)
                return;

            if (!VehicleFrameworkCaravanSync.Installed)
                caravanFormationField.SetValue(null, null);
            vfSelectedTabField.SetValue(null, 0);
        }

        private static void PatchVehicleCards()
        {
            var caravanFormationType = FindType("Vehicles.World.CaravanFormation");
            caravanFormationCurrent = AccessTools.DeclaredPropertyGetter(caravanFormationType, "Current")
                                      ?? throw new MissingMethodException(caravanFormationType.FullName, "get_Current");
            notifyTransferablesChanged = GetDeclaredMethod(FindType("Vehicles.World.ICaravanInfo"), "NotifyTransferablesChanged", Type.EmptyTypes);
            assignSeatsType = FindType("Vehicles.World.Dialog_AssignSeats");

            // F.80 row 285: the fork has `CaravanFormation.Current?.Notify...` in DrawCard and `parent?.Notify...` in the seat window's
            // FinalizeSeats, so neither the window refusal nor the DrawCard transpiler (its Current,Notify call pair is gone: it would log an
            // error) is installed
            if (forkLoaded)
                return;
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add)),
                prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(NoSeatWindowWithoutFormation)));
            // lab switch row 285 (wave H, 17 Nov): off = old behaviour (INSTALL gate: a transpiler)
            if (!LabOff.Row(285))
                MpCompat.harmony.Patch(GetDeclaredMethod(FindType("Vehicles.World.TransferableVehicleWidget"), "DrawCard"),
                    transpiler: new HarmonyMethod(typeof(VehicleFramework), nameof(NullSafeCurrentNotify)));
        }

        private static void PatchCaravanDialog()
        {
            vehiclePawnType = FindType("Vehicles.VehiclePawn");
            var formDialogPatchType = FindType("Vehicles.Patch_FormCaravanDialog");
            var formationInfoType = FindType("Vehicles.World.FormationInfo");
            formationDialogGetter = AccessTools.DeclaredPropertyGetter(formationInfoType, "Dialog")
                                    ?? throw new MissingMethodException(formationInfoType.FullName, "get_Dialog");

            // VF's own prefix on Dialog_FormCaravan.TrySend. It is static and its first parameter is called __instance (it is a patch
            // itself): in a prefix of ours the name __instance would mean "instance of a static method" = null, so the dialog is read by
            // position (__0) in both prefixes below.
            var trySendMethod = GetDeclaredMethod(formDialogPatchType, "TryAndSendWithVehicles", [typeof(Dialog_FormCaravan)]);
            var reroute = GetDeclaredMethod(formDialogPatchType, "WorldRoutePannerReroute",
                [typeof(WorldRoutePlanner), typeof(Dialog_FormCaravan), typeof(Map), typeof(bool)]);
            // F.80 row 204: the fork null-checks CaravanFormation.formation in both (plain pawns: vanilla path; vehicles: warning, no send)
            if (forkLoaded)
                return;
            MpCompat.harmony.Patch(trySendMethod, prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(PreTryAndSendWithVehicles)));
            MpCompat.harmony.Patch(reroute, prefix: new HarmonyMethod(typeof(VehicleFramework), nameof(PreWorldRoutePannerReroute)));

            Log.Message($"{LogPrefix}caravan window guard installed (Send / Change route in Multiplayer's caravan window no longer read VF's null CaravanFormation.formation)");
        }

        private static bool NoThreadInMp(ref bool __result)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(46))
                return true;
            __result = false;
            return false;
        }

        private static bool RunInlineInMp(Action action, CancellationToken token, ref Task __result)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(46))
                return true;
            if (!token.IsCancellationRequested)
            {
                // TaskManager.Run's own wrapper logs and swallows exceptions; keep that behaviour.
                try { action(); }
                catch (Exception e) { Log.Error($"{LogPrefix}exception in an inline vehicle task: {e}"); }
            }
            __result = Task.CompletedTask;
            return false;
        }

        // Same loop as VF's GetAllRegions (valid regions in cell-index order, each once), on the main thread.
        private static bool SequentialGetAllRegions(object __instance, object regions)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(46))
                return true;
            var updater = regionUpdaterField(__instance);
            if (updater == null || !(bool)updaterEnabled(updater))
                return false;
            var list = (IList)regions;
            var map = (Map)mappingField(__instance);
            var seen = new HashSet<object>();
            var args = new object[1];
            var cells = map.cellIndices.NumGridCells;
            for (var i = 0; i < cells; i++)
            {
                args[0] = i;
                var region = getRegionAt(__instance, args);
                if (region != null && regionValidField(region) && seen.Add(region))
                    list.Add(region);
            }
            return false;
        }

        private static bool SequentialGenerateRegions(object __instance)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(46))
                return true;
            generateRegions(__instance);
            return false;
        }

        // UI-only: the targeters hold no saved state and stopping one sends no command. Runs on every PC at the same point
        // of the reload. The landing picker's queue is emptied first: StopTargeting starts the next queued picker, which
        // would hold old-game objects too.
        private static void StopTargetersBeforeReload()
        {
            if (LabOff.Row(216) || !MP.IsInMultiplayer) // lab switch row 216
                return;
            try
            {
                var landing = landingTargeterInstance(null);
                if (landing != null)
                    landingTargeterQueueField(landing)?.Clear();
                clearAllTargeters(null);
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}could not stop the vehicle targeters before a reload: {e}");
            }
        }

        // `LandingTargeter.Instance.IsTargeting` -> PickerOpenForSim(LandingTargeter.Instance); VF reads it once per method.
        private static IEnumerable<CodeInstruction> PickerStateNotInSim(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var helper = AccessTools.DeclaredMethod(typeof(VehicleFramework), nameof(PickerOpenForSim));
            var list = instr.ToList();
            var replaced = 0;
            for (var i = 1; i < list.Count; i++)
            {
                if ((list[i].opcode != OpCodes.Callvirt && list[i].opcode != OpCodes.Call) || list[i].operand is not MethodInfo method || method != isTargetingGetter)
                    continue;
                if (list[i - 1].opcode != OpCodes.Call || list[i - 1].operand is not MethodInfo previous || previous != landingInstanceGetter)
                    continue;
                list[i].opcode = OpCodes.Call;
                list[i].operand = helper;
                replaced++;
            }

            if (replaced != 1)
                throw new Exception($"{LogPrefix}{baseMethod.DeclaringType?.FullName}.{baseMethod.Name}: replaced LandingTargeter.Instance.IsTargeting x{replaced}, expected 1");

            return list;
        }

        // In MP the landing picker is one player's UI, so game logic must not depend on it.
        private static bool PickerOpenForSim(object targeter)
        {
            // lab switch row 217 (package G, 17 Nov): off = old behaviour
            if (LabOff.Row(217)) return (bool)isTargeting(targeter);
            return !MP.IsInMultiplayer && (bool)isTargeting(targeter);
        }

        private static bool IsCaravanFormingProxy(Dialog_FormCaravan dialog)
            => dialog != null && dialog.GetType().FullName == CaravanFormingProxyTypeName;

        // Row 358: the dialog of VF's current CaravanFormation.formation, null when there is none (or step 9 did not install).
        private static Dialog_FormCaravan FormationDialog()
        {
            var formation = caravanFormationField?.GetValue(null);
            return formation == null || formationDialogGetter == null ? null : formationDialogGetter.Invoke(formation, null) as Dialog_FormCaravan;
        }

        // The same test as VF's VehiclesSelected: a transferable whose thing is a VehiclePawn with a count to send.
        private static bool AnyVehicleSelected(Dialog_FormCaravan dialog)
        {
            var transferables = dialog.transferables;
            if (transferables == null)
                return false;
            foreach (var transferable in transferables)
            {
                if (transferable != null && transferable.CountToTransfer > 0 && vehiclePawnType.IsInstanceOfType(transferable.AnyThing))
                    return true;
            }

            return false;
        }

        // Prefix on Vehicles.Patch_FormCaravanDialog.TryAndSendWithVehicles(Dialog_FormCaravan __instance). That method's result is VF's own
        // convention for the prefix it is: true = the vanilla Dialog_FormCaravan.TrySend runs next, false = it is skipped.
        // Only for Multiplayer's CaravanFormingProxy; every other dialog, and single player, runs VF's body unchanged.
        private static bool PreTryAndSendWithVehicles(Dialog_FormCaravan __0, ref bool __result)
        {
            if (LabOff.Row(204) || !MP.IsInMultiplayer || !IsCaravanFormingProxy(__0))
                return true;

            // Row 358: VF's body runs when its formation is this window's and the Referenced assembly syncs its game-state steps.
            if (VehicleFrameworkCaravanSync.Installed && FormationDialog() == __0)
                return true;

            if (AnyVehicleSelected(__0))
            {
                // VF's vehicle path builds the caravan on this PC only (nothing syncs it): refuse, change nothing.
                Messages.Message("Vehicle caravans are not supported in multiplayer yet", MessageTypeDefOf.RejectInput, false);
                __result = false;
                return false;
            }

            __result = true; // vanilla TrySend runs; MP's prefixes on TryFormAndSendCaravan / TryReformCaravan send the synced command
            return false;    // VF's body would dereference the null CaravanFormation.formation
        }

        // Prefix on Vehicles.Patch_FormCaravanDialog.WorldRoutePannerReroute(WorldRoutePlanner routePlanner, Dialog_FormCaravan formCaravan, ...),
        // which VF's transpiler puts in place of the vanilla routePlanner.Start(this) call. Its vehicle branch sets
        // CaravanFormation.formation.ChoosingRoute (null for the proxy); for the proxy always start the vanilla route planner, which is what
        // VF itself does when no vehicle is selected (MP syncs the chosen route through the proxy's Notify_ChoseRoute).
        private static bool PreWorldRoutePannerReroute(WorldRoutePlanner __0, Dialog_FormCaravan __1)
        {
            if (LabOff.Row(204) || !MP.IsInMultiplayer || !IsCaravanFormingProxy(__1))
                return true;

            __0.Start(__1);
            return false;
        }

        // Prefix on WindowStack.Add. VF opens Dialog_AssignSeats only from the vehicle card checkbox, with CaravanFormation.Current as the
        // window's parent; in MP that is null for Multiplayer's caravan window and the window's Confirm throws after writing unsynced counts.
        // The window is not added (nothing changed yet: its constructor only reads). UI only, no game state.
        // Row 358: with the Referenced assembly's synced vehicle caravans installed, step 9 keeps the window's formation, so Current is
        // null (= refused) only when that fix cannot run; the Referenced side also refuses a seat window whose parent is not this
        // caravan window's formation.
        private static bool NoSeatWindowWithoutFormation(Window window)
        {
            if (!MP.IsInMultiplayer || window == null || window.GetType() != assignSeatsType)
                return true;
            if (caravanFormationCurrent.Invoke(null, null) != null)
                return true;
            // lab switch row 285 (wave H, 17 Nov): off = old behaviour (seat window opens with a null formation)
            if (LabOff.Row(285)) return true;

            Messages.Message("Vehicle caravans are not supported in multiplayer yet", MessageTypeDefOf.RejectInput, false);
            return false;
        }

        // Transpiler on TransferableVehicleWidget.DrawCard: "CaravanFormation.Current.NotifyTransferablesChanged()" (untick branch) becomes
        // NotifyCurrentIfAny(). Single player: Current is never null there, so the behaviour is unchanged.
        private static IEnumerable<CodeInstruction> NullSafeCurrentNotify(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var list = instr.ToList();
            var replaced = 0;
            for (var i = 0; i < list.Count - 1; i++)
            {
                if (list[i].Calls(caravanFormationCurrent) && list[i + 1].Calls(notifyTransferablesChanged))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = AccessTools.DeclaredMethod(typeof(VehicleFramework), nameof(NotifyCurrentIfAny));
                    list[i + 1].opcode = OpCodes.Nop;
                    list[i + 1].operand = null;
                    replaced++;
                }
            }

            if (replaced != 1)
                Log.Error($"{LogPrefix}DrawCard: expected 1 'CaravanFormation.Current.NotifyTransferablesChanged()', patched {replaced} ({baseMethod?.FullDescription()})");
            return list;
        }

        private static void NotifyCurrentIfAny()
        {
            var current = caravanFormationCurrent.Invoke(null, null);
            if (current != null)
                notifyTransferablesChanged.Invoke(current, null);
        }

        #region Step 13: Native memory leak fixes (VehiclePathingSystem / PathFinderManager / VehiclePathGrid)

        [ThreadStatic]
        private static bool inMapConstructDuringLoad;

        private static readonly ConditionalWeakTable<object, StrongBox<bool>> DisposedPathingSystems = new();

        // Piece A: VehiclePathingSystem
        private static Type vpsType;
        private static FastInvokeHandler vpsConstructComponents;
        private static FastInvokeHandler vpsReleaseThread;
        private static FastInvokeHandler vpsGetPathData;
        private static FastInvokeHandler vpsGetPathGridDebouncer;
        private static FastInvokeHandler vpsSetPathGridDebouncer;

        // Piece B: PathFinderManager & BuildingGrid
        private static AccessTools.FieldRef<object, bool> pfmDisposedField;
        private static AccessTools.FieldRef<object, Map> pfmMapField;
        private static AccessTools.FieldRef<object, object> pfmCostGridsField;
        private static AccessTools.FieldRef<object, object> pfmDirtyGridsField;
        private static AccessTools.FieldRef<object, object> pfmPathFindersField;
        private static FastInvokeHandler pfmGetModifierGrid;
        private static FastInvokeHandler pfmSetModifierGrid;
        private static FastInvokeHandler pfmGetHeuristicGrid;
        private static FastInvokeHandler pfmSetHeuristicGrid;
        private static FastInvokeHandler pfmGetScalarGrid;
        private static FastInvokeHandler pfmSetScalarGrid;
        private static Type buildingGridType;
        private static MethodInfo buildingGridUpdateMethod;

        // Piece C: PathDataContainer / PathData / VehiclePathGrid / RegionData / VehicleRegionGridManager / VehicleRegionGrid
        private static AccessTools.FieldRef<object, object> pathDataContainerDatasField;
        private static FastInvokeHandler pathDataGetVehiclePathGrid;
        private static FastInvokeHandler pathDataGetIsOwner;
        private static FastInvokeHandler pathDataGetRegionData;
        private static AccessTools.FieldRef<object, object> regionDataGridManagerField;
        private static AccessTools.FieldRef<object, object> regionGridManagerNormalField;
        private static AccessTools.FieldRef<object, object> regionGridManagerBreachField;
        private static AccessTools.FieldRef<object, object> regionGridAllRegionsYieldedField;
        private static AccessTools.FieldRef<object, NativeArray<int>> vehiclePathGridCostGridField;

        private static void PatchNativeMemoryLeakFixes(Type pathingSystemType, Type regionGridType)
        {
            vpsType = pathingSystemType;
            var h = MpCompat.harmony;
            var self = typeof(VehicleFramework);

            // Piece A: prevent throwaway VehiclePathingSystem.ConstructComponents() during Map.ExposeData LoadingVars.
            var mapConstruct = AccessTools.DeclaredMethod(typeof(Map), nameof(Map.ConstructComponents));
            var mapExposeComponents = AccessTools.DeclaredMethod(typeof(Map), "ExposeComponents");
            var vpsConstruct = AccessTools.DeclaredMethod(pathingSystemType, "ConstructComponents", Type.EmptyTypes);
            var vpsPathDataProp = AccessTools.DeclaredProperty(pathingSystemType, "PathData");

            if (mapConstruct != null && vpsConstruct != null && vpsPathDataProp?.GetGetMethod(true) != null)
            {
                vpsConstructComponents = MethodInvoker.GetHandler(vpsConstruct);
                vpsGetPathData = MethodInvoker.GetHandler(vpsPathDataProp.GetGetMethod(true));

                h.Patch(mapConstruct,
                    prefix: new HarmonyMethod(self, nameof(PreMapConstructComponents)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(self, nameof(FinMapConstructComponents)) { priority = Priority.Last });
                h.Patch(vpsConstruct,
                    prefix: new HarmonyMethod(self, nameof(PreVpsConstructComponents)) { priority = Priority.First });
                if (mapExposeComponents != null)
                {
                    h.Patch(mapExposeComponents,
                        postfix: new HarmonyMethod(self, nameof(PostMapExposeComponentsEnsureVps)));
                }
            }

            // Piece B: complete, null-safe PathFinderManager.Dispose() + HeuristicGrid + ScalarGrid + BuildingGrid event unsubscribe.
            var pfmType = AccessTools.TypeByName("Vehicles.PathFinderManager");
            if (pfmType != null)
            {
                var pfmDispose = AccessTools.DeclaredMethod(pfmType, "Dispose", Type.EmptyTypes);
                var modProp = AccessTools.DeclaredProperty(pfmType, "ModifierGrid");
                var heurProp = AccessTools.DeclaredProperty(pfmType, "HeuristicGrid");
                var scalProp = AccessTools.DeclaredProperty(pfmType, "ScalarGrid");

                if (pfmDispose != null
                    && AccessTools.DeclaredField(pfmType, "disposed") != null
                    && AccessTools.DeclaredField(pfmType, "map") != null
                    && AccessTools.DeclaredField(pfmType, "costGrids") != null
                    && AccessTools.DeclaredField(pfmType, "dirtyGrids") != null
                    && AccessTools.DeclaredField(pfmType, "pathFinders") != null)
                {
                    pfmDisposedField = AccessTools.FieldRefAccess<bool>(pfmType, "disposed");
                    pfmMapField = AccessTools.FieldRefAccess<Map>(pfmType, "map");
                    pfmCostGridsField = AccessTools.FieldRefAccess<object>(pfmType, "costGrids");
                    pfmDirtyGridsField = AccessTools.FieldRefAccess<object>(pfmType, "dirtyGrids");
                    pfmPathFindersField = AccessTools.FieldRefAccess<object>(pfmType, "pathFinders");

                    if (modProp?.GetGetMethod(true) != null) pfmGetModifierGrid = MethodInvoker.GetHandler(modProp.GetGetMethod(true));
                    if (modProp?.GetSetMethod(true) != null) pfmSetModifierGrid = MethodInvoker.GetHandler(modProp.GetSetMethod(true));
                    if (heurProp?.GetGetMethod(true) != null) pfmGetHeuristicGrid = MethodInvoker.GetHandler(heurProp.GetGetMethod(true));
                    if (heurProp?.GetSetMethod(true) != null) pfmSetHeuristicGrid = MethodInvoker.GetHandler(heurProp.GetSetMethod(true));
                    if (scalProp?.GetGetMethod(true) != null) pfmGetScalarGrid = MethodInvoker.GetHandler(scalProp.GetGetMethod(true));
                    if (scalProp?.GetSetMethod(true) != null) pfmSetScalarGrid = MethodInvoker.GetHandler(scalProp.GetSetMethod(true));

                    buildingGridType = AccessTools.TypeByName("Vehicles.BuildingGrid");
                    if (buildingGridType != null)
                        buildingGridUpdateMethod = AccessTools.DeclaredMethod(buildingGridType, "UpdateBuilding", new[] { typeof(Building) });

                    h.Patch(pfmDispose, prefix: new HarmonyMethod(self, nameof(PrePathFinderManagerDispose)) { priority = Priority.First });
                }
            }

            // Piece C: complete VehiclePathingSystem.Dispose() (idempotent) + call Dispose() from MapRemoved().
            var vpsDispose = AccessTools.DeclaredMethod(pathingSystemType, "Dispose", Type.EmptyTypes);
            var vpsMapRemoved = AccessTools.DeclaredMethod(pathingSystemType, "MapRemoved", Type.EmptyTypes);
            var releaseThreadM = AccessTools.DeclaredMethod(pathingSystemType, "ReleaseThread", Type.EmptyTypes);
            var debouncerProp = AccessTools.DeclaredProperty(pathingSystemType, "PathGridDebouncer");

            if (releaseThreadM != null)
                vpsReleaseThread = MethodInvoker.GetHandler(releaseThreadM);
            if (debouncerProp?.GetGetMethod(true) != null)
                vpsGetPathGridDebouncer = MethodInvoker.GetHandler(debouncerProp.GetGetMethod(true));
            if (debouncerProp?.GetSetMethod(true) != null)
                vpsSetPathGridDebouncer = MethodInvoker.GetHandler(debouncerProp.GetSetMethod(true));

            var pathDataContainerType = AccessTools.TypeByName("Vehicles.PathDataContainer");
            var pathDataType = AccessTools.TypeByName("Vehicles.PathData");
            var vehiclePathGridType = AccessTools.TypeByName("Vehicles.VehiclePathGrid");
            var regionDataType = AccessTools.TypeByName("Vehicles.RegionData");
            var regionGridManagerType = AccessTools.TypeByName("Vehicles.VehicleRegionGridManager");

            if (pathDataContainerType != null && AccessTools.DeclaredField(pathDataContainerType, "pathDatas") != null)
                pathDataContainerDatasField = AccessTools.FieldRefAccess<object>(pathDataContainerType, "pathDatas");

            if (pathDataType != null)
            {
                var vpgGetter = AccessTools.DeclaredPropertyGetter(pathDataType, "VehiclePathGrid");
                var isOwnerGetter = AccessTools.DeclaredPropertyGetter(pathDataType, "IsOwner");
                var rdGetter = AccessTools.DeclaredPropertyGetter(pathDataType, "RegionData");
                if (vpgGetter != null) pathDataGetVehiclePathGrid = MethodInvoker.GetHandler(vpgGetter);
                if (isOwnerGetter != null) pathDataGetIsOwner = MethodInvoker.GetHandler(isOwnerGetter);
                if (rdGetter != null) pathDataGetRegionData = MethodInvoker.GetHandler(rdGetter);
            }

            if (vehiclePathGridType != null && AccessTools.DeclaredField(vehiclePathGridType, "costGrid") != null)
                vehiclePathGridCostGridField = AccessTools.FieldRefAccess<NativeArray<int>>(vehiclePathGridType, "costGrid");

            if (regionDataType != null && AccessTools.DeclaredField(regionDataType, "regionGridManager") != null)
                regionDataGridManagerField = AccessTools.FieldRefAccess<object>(regionDataType, "regionGridManager");

            if (regionGridManagerType != null)
            {
                if (AccessTools.DeclaredField(regionGridManagerType, "normal") != null)
                    regionGridManagerNormalField = AccessTools.FieldRefAccess<object>(regionGridManagerType, "normal");
                if (AccessTools.DeclaredField(regionGridManagerType, "breach") != null)
                    regionGridManagerBreachField = AccessTools.FieldRefAccess<object>(regionGridManagerType, "breach");
            }

            if (regionGridType != null && AccessTools.DeclaredField(regionGridType, "allRegionsYielded") != null)
                regionGridAllRegionsYieldedField = AccessTools.FieldRefAccess<object>(regionGridType, "allRegionsYielded");

            if (vpsDispose != null)
            {
                h.Patch(vpsDispose,
                    prefix: new HarmonyMethod(self, nameof(PreVpsDispose)) { priority = Priority.First },
                    postfix: new HarmonyMethod(self, nameof(PostVpsDispose)));
            }

            if (vpsMapRemoved != null)
            {
                h.Patch(vpsMapRemoved,
                    postfix: new HarmonyMethod(self, nameof(PostVpsMapRemoved)));
            }

            Log.Message($"{LogPrefix}step 13: native memory leak fixes installed (skip throwaway load alloc, full PathFinderManager/VehiclePathingSystem dispose)");
        }

        private static void PreMapConstructComponents(out bool __state)
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars && !inMapConstructDuringLoad)
            {
                inMapConstructDuringLoad = true;
                __state = true;
            }
            else
            {
                __state = false;
            }
        }

        private static void FinMapConstructComponents(bool __state)
        {
            if (__state)
                inMapConstructDuringLoad = false;
        }

        private static bool PreVpsConstructComponents()
        {
            // During Map.ExposeData(LoadingVars) -> Map.ConstructComponents() -> FillComponents(),
            // Map.ExposeComponents() immediately overwrites map.components with the scribed list (and re-runs FillComponents()
            // with inMapConstructDuringLoad == false for any missing component). Skip the 1+ GB throwaway allocation here.
            return !inMapConstructDuringLoad;
        }

        private static void PostMapExposeComponentsEnsureVps(Map __instance)
        {
            if (Scribe.mode != LoadSaveMode.LoadingVars || __instance == null || vpsType == null || vpsGetPathData == null || vpsConstructComponents == null)
                return;

            var vps = __instance.GetComponent(vpsType);
            if (vps != null && vpsGetPathData(vps) == null)
                vpsConstructComponents(vps);
        }

        private static bool PrePathFinderManagerDispose(object __instance)
        {
            if (__instance == null)
                return false;

            if (pfmDisposedField(__instance))
                return false;
            pfmDisposedField(__instance) = true;

            try
            {
                (pfmGetModifierGrid?.Invoke(__instance) as IDisposable)?.Dispose();
            }
            catch (Exception e) { Log.Warning($"{LogPrefix}PathFinderManager.ModifierGrid dispose failed: {e.Message}"); }

            try
            {
                (pfmGetHeuristicGrid?.Invoke(__instance) as IDisposable)?.Dispose();
            }
            catch (Exception e) { Log.Warning($"{LogPrefix}PathFinderManager.HeuristicGrid dispose failed: {e.Message}"); }

            try
            {
                (pfmGetScalarGrid?.Invoke(__instance) as IDisposable)?.Dispose();
            }
            catch (Exception e) { Log.Warning($"{LogPrefix}PathFinderManager.ScalarGrid dispose failed: {e.Message}"); }

            Map map = pfmMapField(__instance);
            if (pfmCostGridsField(__instance) is Array costGrids)
            {
                for (int i = 0; i < costGrids.Length; i++)
                {
                    object cg = costGrids.GetValue(i);
                    if (cg == null)
                        continue;

                    if (buildingGridType != null && buildingGridUpdateMethod != null && map?.events != null && buildingGridType.IsInstanceOfType(cg))
                    {
                        try
                        {
                            var handler = (Action<Building>)Delegate.CreateDelegate(typeof(Action<Building>), cg, buildingGridUpdateMethod);
                            typeof(MapEvents).GetEvent("BuildingSpawned")?.RemoveEventHandler(map.events, handler);
                            typeof(MapEvents).GetEvent("BuildingDespawned")?.RemoveEventHandler(map.events, handler);
                            typeof(MapEvents).GetEvent("BuildingHitPointsChanged")?.RemoveEventHandler(map.events, handler);
                        }
                        catch (Exception e) { Log.Warning($"{LogPrefix}BuildingGrid event unsubscribe failed: {e.Message}"); }
                    }

                    try { (cg as IDisposable)?.Dispose(); }
                    catch (Exception e) { Log.Warning($"{LogPrefix}PathFinderManager.costGrids[{i}] dispose failed: {e.Message}"); }
                }
            }

            if (pfmDirtyGridsField(__instance) is Array dirtyGrids)
            {
                for (int i = 0; i < dirtyGrids.Length; i++)
                {
                    object dg = dirtyGrids.GetValue(i);
                    if (dg == null)
                        continue;
                    try { (dg as IDisposable)?.Dispose(); }
                    catch (Exception e) { Log.Warning($"{LogPrefix}PathFinderManager.dirtyGrids[{i}] dispose failed: {e.Message}"); }
                }
            }

            if (pfmPathFindersField(__instance) is Array pathFinders)
            {
                for (int i = 0; i < pathFinders.Length; i++)
                {
                    object pf = pathFinders.GetValue(i);
                    if (pf == null)
                        continue;
                    try { (pf as IDisposable)?.Dispose(); }
                    catch (Exception e) { Log.Warning($"{LogPrefix}PathFinderManager.pathFinders[{i}] dispose failed: {e.Message}"); }
                }
            }

            pfmSetModifierGrid?.Invoke(__instance, new object[] { null });
            pfmSetHeuristicGrid?.Invoke(__instance, new object[] { null });
            pfmSetScalarGrid?.Invoke(__instance, new object[] { null });
            pfmCostGridsField(__instance) = null;
            pfmDirtyGridsField(__instance) = null;
            pfmPathFindersField(__instance) = null;
            return false;
        }

        private static bool PreVpsDispose(object __instance)
        {
            if (__instance == null)
                return false;

            var flag = DisposedPathingSystems.GetOrCreateValue(__instance);
            if (flag.Value)
                return false;
            flag.Value = true;
            return true;
        }

        private static void PostVpsDispose(object __instance)
        {
            if (__instance == null)
                return;

            try { vpsReleaseThread?.Invoke(__instance); }
            catch (Exception e) { Log.Warning($"{LogPrefix}VehiclePathingSystem.ReleaseThread failed: {e.Message}"); }

            try
            {
                if (vpsGetPathGridDebouncer?.Invoke(__instance) is IDisposable debouncer)
                {
                    debouncer.Dispose();
                    vpsSetPathGridDebouncer?.Invoke(__instance, new object[] { null });
                }
            }
            catch (Exception e) { Log.Warning($"{LogPrefix}VehiclePathingSystem.PathGridDebouncer dispose failed: {e.Message}"); }

            try
            {
                object container = vpsGetPathData?.Invoke(__instance);
                if (container != null && pathDataContainerDatasField != null && pathDataContainerDatasField(container) is Array pathDatas)
                {
                    for (int i = 0; i < pathDatas.Length; i++)
                    {
                        object pd = pathDatas.GetValue(i);
                        if (pd == null)
                            continue;

                        // Dispose NativeArray<int> costGrid in place (~77 MB/map leak).
                        if (pathDataGetVehiclePathGrid != null && vehiclePathGridCostGridField != null)
                        {
                            object vpg = pathDataGetVehiclePathGrid(pd);
                            if (vpg != null)
                            {
                                try
                                {
                                    ref NativeArray<int> costGrid = ref vehiclePathGridCostGridField(vpg);
                                    if (costGrid.IsCreated)
                                        costGrid.Dispose();
                                }
                                catch (Exception e) { Log.Warning($"{LogPrefix}VehiclePathGrid.costGrid dispose failed: {e.Message}"); }
                            }
                        }

                        // Dispose ThreadLocal<HashSet<VehicleRegion>> on owner normal & breach VehicleRegionGrids.
                        if (pathDataGetIsOwner != null && (bool)pathDataGetIsOwner(pd)
                            && pathDataGetRegionData != null && regionDataGridManagerField != null
                            && regionGridAllRegionsYieldedField != null)
                        {
                            object rd = pathDataGetRegionData(pd);
                            object rgm = rd != null ? regionDataGridManagerField(rd) : null;
                            if (rgm != null)
                            {
                                if (regionGridManagerNormalField != null)
                                    DisposeRegionGridThreadLocal(regionGridManagerNormalField(rgm));
                                if (regionGridManagerBreachField != null)
                                    DisposeRegionGridThreadLocal(regionGridManagerBreachField(rgm));
                            }
                        }
                    }
                }
            }
            catch (Exception e) { Log.Warning($"{LogPrefix}VehiclePathingSystem.PathData dispose failed: {e.Message}"); }
        }

        private static void DisposeRegionGridThreadLocal(object regionGrid)
        {
            if (regionGrid == null || regionGridAllRegionsYieldedField == null)
                return;
            try
            {
                (regionGridAllRegionsYieldedField(regionGrid) as IDisposable)?.Dispose();
            }
            catch (Exception e) { Log.Warning($"{LogPrefix}VehicleRegionGrid.allRegionsYielded dispose failed: {e.Message}"); }
        }

        private static void PostVpsMapRemoved(object __instance)
        {
            if (__instance is IDisposable disposable)
                disposable.Dispose();
        }

        #endregion

        private static Type FindType(string name)
            => AccessTools.TypeByName(name) ?? throw new TypeLoadException($"{LogPrefix}type {name} not found");

        private static MethodInfo GetDeclaredMethod(Type type, string name, Type[] args = null)
            => AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.FullName, name);
    }

    /// <summary>
    /// FIXES row 358: set to true by the Referenced assembly's VehicleFramework once all of its caravan forming patches and sync methods
    /// installed (vehicle seats, untick and send synced in Multiplayer's caravan window). Read by steps 7 and 9 above.
    /// </summary>
    public static class VehicleFrameworkCaravanSync
    {
        public static bool Installed;
    }
}
