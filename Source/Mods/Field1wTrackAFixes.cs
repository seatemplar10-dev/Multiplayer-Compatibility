using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // =========================================================================
    // 1. VehicleMapFramework (OELS.VehicleMapFramework) — S4-07 & S4-09 (P0/HIGH)
    //    - S4-07: FrameDelay.GameComponentUpdate drains sim-mutating callbacks
    //      (PlaceGravship, PlaceToBaseMap, RemoveVehicleMap, VehicleResizeUtility,
    //      CompMapExpander) outside sim ticks/PreContext. Move drain to
    //      GameComponentTick in MP and clear static queues on unload.
    //    - S4-09: VehiclePawnWithMapCache clears cachedPosOnBaseMap/cachedFullRot
    //      only in MapComponentUpdate(), diverging on any Host/Client FPS gap.
    //      Reset position cache at MapComponentTick when lastCachedTick != TicksGame.
    // =========================================================================
    [MpCompatFor("OELS.VehicleMapFramework")]
    public class Field1wVmfDeterminism
    {
        private static Type frameDelayType;
        private static MethodInfo mFrameDelayUpdate;
        private static FieldInfo fNextJobs;
        private static FieldInfo fCurrentJobs;
        private static bool drainingInTick;
        private static bool drainCapWarned;
        private const int MaxDrainPasses = 8;

        private static MethodInfo mAsyncUpdateManagers;
        private static FieldInfo fAsyncMap;
        private static FieldInfo fExecutingCmdMap;

        private static Type mapCacheType;
        private static FieldInfo fLastCachedTick;
        private static Action<object> forceResetPosCacheFn;

        public Field1wVmfDeterminism(ModContentPack mod)
        {
            try
            {
                int patched = 0;

                // S4-07 (R1A-01 fix): drain ONLY inside deterministic contexts:
                //   - AsyncTimeComp.UpdateManagers postfix (covers map ticks + all map commands in exact map/faction/time/Rand context)
                //   - SyncUtil.HandleCmd postfix when executingCmdMap == null (covers world sync commands)
                //   - GameComponentUtility.GameComponentTick postfix (world ticks)
                //   - Game.FinalizeInit postfix (load-time DrainOne jobs, Rand-isolated)
                // Removed out-of-context TickPatch.RunCmds postfix and CancelMapManagersTick-affected Map.MapPostTick postfix.
                bool hookFinalize = false, hookUpdateMgrs = false, hookHandleCmd = false, hookDebugCmd = false, hookGcTick = false;
                frameDelayType = AccessTools.TypeByName("VehicleMapFramework.FrameDelay");
                if (frameDelayType != null)
                {
                    mFrameDelayUpdate = AccessTools.DeclaredMethod(frameDelayType, "GameComponentUpdate", Type.EmptyTypes);
                    fNextJobs = AccessTools.DeclaredField(frameDelayType, "nextJobs");
                    fCurrentJobs = AccessTools.DeclaredField(frameDelayType, "currentJobs");
                    if (mFrameDelayUpdate != null)
                    {
                        MpCompat.harmony.Patch(mFrameDelayUpdate,
                            prefix: new HarmonyMethod(typeof(Field1wVmfDeterminism), nameof(PreFrameDelayUpdate)) { priority = Priority.First });

                        MethodInfo mFinalizeInit = AccessTools.DeclaredMethod(typeof(Game), nameof(Game.FinalizeInit), Type.EmptyTypes);
                        if (mFinalizeInit != null)
                        {
                            MpCompat.harmony.Patch(mFinalizeInit, postfix: new HarmonyMethod(typeof(Field1wVmfDeterminism), nameof(PostFinalizeInitLoadDrain)));
                            hookFinalize = true;
                        }

                        Type asyncTimeType = AccessTools.TypeByName("Multiplayer.Client.AsyncTimeComp");
                        mAsyncUpdateManagers = asyncTimeType == null ? null : AccessTools.DeclaredMethod(asyncTimeType, "UpdateManagers", Type.EmptyTypes);
                        fAsyncMap = asyncTimeType == null ? null : AccessTools.DeclaredField(asyncTimeType, "map");
                        fExecutingCmdMap = asyncTimeType == null ? null : AccessTools.DeclaredField(asyncTimeType, "executingCmdMap");
                        if (mAsyncUpdateManagers != null)
                        {
                            MpCompat.harmony.Patch(mAsyncUpdateManagers, postfix: new HarmonyMethod(typeof(Field1wVmfDeterminism), nameof(PostAsyncTimeUpdateManagers)));
                            hookUpdateMgrs = true;
                        }

                        MethodInfo mHandleCmd = AccessTools.DeclaredMethod("Multiplayer.Client.SyncUtil:HandleCmd");
                        if (mHandleCmd != null && fExecutingCmdMap != null)
                        {
                            MpCompat.harmony.Patch(mHandleCmd, postfix: new HarmonyMethod(typeof(Field1wVmfDeterminism), nameof(PostSyncUtilHandleCmd)));
                            hookHandleCmd = true;
                        }

                        MethodInfo mDebugCmd = AccessTools.DeclaredMethod("Multiplayer.Client.DebugSync:HandleCmd");
                        if (mDebugCmd != null && fExecutingCmdMap != null)
                        {
                            MpCompat.harmony.Patch(mDebugCmd, postfix: new HarmonyMethod(typeof(Field1wVmfDeterminism), nameof(PostSyncUtilHandleCmd)));
                            hookDebugCmd = true;
                        }

                        MethodInfo mGcTick = AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentTick), Type.EmptyTypes);
                        if (mGcTick != null)
                        {
                            MpCompat.harmony.Patch(mGcTick, postfix: new HarmonyMethod(typeof(Field1wVmfDeterminism), nameof(PostWorldDrain)));
                            hookGcTick = true;
                        }

                        Track2SMF.RegisterReset(ClearFrameDelayQueues);
                        patched++;
                    }
                }

                // S4-09: VehiclePawnWithMapCache (Seat 3 Blocker #1 fix: unconditionally clear cachedPosOnBaseMap &
                // cachedFullRot at the START of every map tick via Map.MapPreTick Prefix, BEFORE tickListNormal runs!).
                mapCacheType = AccessTools.TypeByName("VehicleMapFramework.VehiclePawnWithMapCache");
                if (mapCacheType != null)
                {
                    fLastCachedTick = AccessTools.DeclaredField(mapCacheType, "lastCachedTick");
                    MethodInfo mForceReset = AccessTools.DeclaredMethod(mapCacheType, "ForceResetPositionCache", Type.EmptyTypes);
                    MethodInfo mMapPreTick = AccessTools.DeclaredMethod(typeof(Map), nameof(Map.MapPreTick), Type.EmptyTypes);
                    if (mForceReset != null && mMapPreTick != null)
                    {
                        var inv = MethodInvoker.GetHandler(mForceReset);
                        forceResetPosCacheFn = obj => inv(obj);
                        MpCompat.harmony.Patch(mMapPreTick, prefix: new HarmonyMethod(typeof(Field1wVmfDeterminism), nameof(PreMapPreTick)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"[MPCompat - FIELD1w] VehicleMapFramework determinism active ({patched}/2; hooks: FinalizeInit={hookFinalize}, UpdateManagers={hookUpdateMgrs}, HandleCmd={hookHandleCmd}, DebugCmd={hookDebugCmd}, GameComponentTick={hookGcTick}; MapPreTick reset active={patched == 2}).");
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - FIELD1w] VehicleMapFramework patch failed: " + ex);
            }
        }

        private static bool PreFrameDelayUpdate()
        {
            if (!MP.IsInMultiplayer)
                return true;
            return drainingInTick;
        }

        private static void PostFinalizeInitLoadDrain()
        {
            if (!MP.IsInMultiplayer || mFrameDelayUpdate == null || Current.Game == null)
                return;
            // Drain client/host load-time DelayOne jobs (CompMapExpander, CompPowerPole, ResizeNow) immediately at end of load,
            // isolated from World Rand so mid-session joiners never leak load-time jobs into Tick 1!
            Rand.PushState(0x564D4601);
            try { DrainIfPending(null, allowInInterface: true); }
            finally { Rand.PopState(); }
        }

        private static void PostAsyncTimeUpdateManagers(object __instance)
        {
            DrainIfPending(__instance, allowInInterface: false);
        }

        private static void PostSyncUtilHandleCmd()
        {
            if (fExecutingCmdMap != null && fExecutingCmdMap.GetValue(null) != null)
                return; // map commands are drained inside AsyncTimeComp.UpdateManagers postfix
            DrainIfPending(null, allowInInterface: false);
        }

        private static void PostWorldDrain()
        {
            DrainIfPending(null, allowInInterface: false);
        }

        private static void DrainIfPending(object mapAsyncTimeComp, bool allowInInterface)
        {
            if (!MP.IsInMultiplayer || drainingInTick || mFrameDelayUpdate == null || Current.Game == null)
                return;
            if (!allowInInterface && MP.InInterface)
                return;
            if (fNextJobs != null && (fNextJobs.GetValue(null) as IList)?.Count == 0)
                return;

            var comp = Current.Game.GetComponent(frameDelayType);
            if (comp == null) return;

            drainingInTick = true;
            try
            {
                Map ctxMap = mapAsyncTimeComp != null ? fAsyncMap?.GetValue(mapAsyncTimeComp) as Map : null;
                for (int pass = 0; pass < MaxDrainPasses; pass++)
                {
                    if (fNextJobs != null && (fNextJobs.GetValue(null) as IList)?.Count == 0)
                        break;
                    mFrameDelayUpdate.Invoke(comp, null);
                    if (mapAsyncTimeComp != null && mAsyncUpdateManagers != null && ctxMap != null && Find.Maps != null && Find.Maps.Contains(ctxMap))
                        mAsyncUpdateManagers.Invoke(mapAsyncTimeComp, null);
                }
                if (!drainCapWarned && fNextJobs != null && (fNextJobs.GetValue(null) as IList)?.Count > 0)
                {
                    drainCapWarned = true;
                    Log.Warning($"[MPCompat - FIELD1w] VehicleMapFramework FrameDelay hit {MaxDrainPasses}-pass drain cap with jobs still queued.");
                }
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - FIELD1w] VehicleMapFramework FrameDelay drain failed: " + ex);
            }
            finally
            {
                drainingInTick = false;
            }
        }

        private static void ClearFrameDelayQueues()
        {
            drainCapWarned = false;
            try
            {
                (fNextJobs?.GetValue(null) as IList)?.Clear();
                (fCurrentJobs?.GetValue(null) as IList)?.Clear();
            }
            catch { }
        }

        private static void PreMapPreTick(Map __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            List<MapComponent> comps = __instance.components;
            if (comps == null) return;

            // Unconditionally clear cachedPosOnBaseMap/cachedFullRot at START of map tick (even if lastCachedTick == TicksGame
            // from an intermediate render frame between ticks on a higher-FPS peer!).
            for (int i = 0; i < comps.Count; i++)
            {
                MapComponent mc = comps[i];
                if (mc != null && ReferenceEquals(mc.GetType(), mapCacheType))
                {
                    forceResetPosCacheFn(mc);
                    break;
                }
            }
        }
    }

    // =========================================================================
    // 2. UIRethemed.Wildlife WhoDoes.Gone (S4-22, HIGH)
    //    Multifaction-safe: checks worker.Faction.IsPlayer && !Spectator instead
    //    of worker.Faction != Faction.OfPlayer (which wiped partner faction entries).
    // =========================================================================
    [MpCompatFor("LazyFridayStudio.UIRethemed.Wildlife")]
    public class Field1wWildlifeWhoDoes
    {
        public Field1wWildlifeWhoDoes(ModContentPack mod)
        {
            try
            {
                MethodInfo mGone = AccessTools.DeclaredMethod("UIRethemed.Wildlife.WhoDoes:Gone", new[] { typeof(Pawn) });
                if (mGone == null) return;

                MpCompat.harmony.Patch(mGone, prefix: new HarmonyMethod(typeof(Field1wWildlifeWhoDoes), nameof(PreGone)) { priority = Priority.First });
                Log.Message("[MPCompat - FIELD1w] UIRethemed.Wildlife WhoDoes.Gone multifaction guard active (S4-22).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w] UIRethemed.Wildlife WhoDoes.Gone patch failed: " + ex.Message);
            }
        }

        private static bool PreGone(Pawn worker, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (worker == null || worker.Dead || worker.Destroyed || worker.Faction == null || !worker.Faction.IsPlayer)
            {
                __result = true;
                return false;
            }
            var spec = TribalsEraStore.Spectator();
            __result = TribalsEraStore.IsSpectator(worker.Faction, spec);
            return false;
        }
    }

    // =========================================================================
    // 3. MapVehiclesOcean CutsceneController & CompAncientBook (S4-08, HIGH)
    //    Replaces wall-clock RealTime.LastRealTime WorldComponentUpdate uplift
    //    mutation with deterministic 5-pass seeded uplift inside synced OnInteracted.
    // =========================================================================
    [MpCompatFor("OELS.MapVehicles.OceanExpansion")]
    public class Field1wMapVehiclesOcean
    {
        private static FieldInfo fPlanetTile;
        private static MethodInfo mBiomeFrom;
        private static Type drawLayerUpliftType;
        private static MethodInfo mClearUplift;

        public Field1wMapVehiclesOcean(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                MethodInfo mUpdate = AccessTools.DeclaredMethod("MapVehiclesOcean.CutsceneController:WorldComponentUpdate", Type.EmptyTypes);
                if (mUpdate != null)
                {
                    MpCompat.harmony.Patch(mUpdate, prefix: new HarmonyMethod(typeof(Field1wMapVehiclesOcean), nameof(PreCutsceneUpdate)) { priority = Priority.First });
                    patched++;
                }

                Type bookType = AccessTools.TypeByName("MapVehiclesOcean.CompAncientBook");
                if (bookType != null)
                {
                    fPlanetTile = AccessTools.DeclaredField(bookType, "planetTile");
                    mBiomeFrom = AccessTools.DeclaredMethod(bookType, "BiomeFrom", new[] { typeof(PlanetTile) });
                    drawLayerUpliftType = AccessTools.TypeByName("MapVehiclesOcean.WorldDrawLayer_UpliftedTerrain");
                    mClearUplift = drawLayerUpliftType == null ? null : AccessTools.Method(drawLayerUpliftType, "Clear", Type.EmptyTypes);

                    MethodInfo mInteract = AccessTools.DeclaredMethod(bookType, "OnInteracted", new[] { typeof(Pawn) });
                    if (mInteract != null && fPlanetTile != null && mBiomeFrom != null)
                    {
                        MpCompat.harmony.Patch(mInteract, prefix: new HarmonyMethod(typeof(Field1wMapVehiclesOcean), nameof(PreBookOnInteracted)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"[MPCompat - FIELD1w] MapVehiclesOcean deterministic uplift active ({patched}/2 hooks, S4-08).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w] MapVehiclesOcean patch failed: " + ex.Message);
            }
        }

        private static bool PreCutsceneUpdate() => !MP.IsInMultiplayer;

        private static bool PreBookOnInteracted(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;

            PlanetTile planetTile = (PlanetTile)fPlanetTile.GetValue(__instance);
            if (!planetTile.Valid || planetTile.Layer == null)
                return false;

            var tiles = new List<(PlanetTile tile, int dist)>();
            var landmarkTiles = new HashSet<PlanetTile>();
            var neighbors = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(planetTile, neighbors);
            planetTile.Layer.Filler.FloodFill(planetTile, t => t.Tile != null && t.Tile.WaterCovered, (_, to, distance) =>
            {
                if (distance > 15) return true;
                Find.WorldGrid.GetTileNeighbors(to, neighbors);
                for (int i = 0; i < neighbors.Count; i++)
                {
                    PlanetTile n = neighbors[i];
                    if (landmarkTiles.Contains(n)) continue;
                    Tile nt = n.Tile;
                    if (nt?.Landmark?.def != null && nt.Landmark.def.coastRotateMode != LandmarkDef.CoastRotateMode.None)
                    {
                        landmarkTiles.Add(n);
                        return false;
                    }
                }
                Tile tt = to.Tile;
                if (tt != null && tt.elevation > 150f) return false;
                tiles.Add((to, distance));
                return false;
            }, int.MaxValue, neighbors);

            // Deterministic 5-pass uplift (matching vanilla UpliftCount = 5) using tile-seeded Rand isolated from ambient RNG.
            Rand.PushState(Gen.HashCombineInt(planetTile.tileId, 0x4D564F05));
            try
            {
                for (int pass = 0; pass < 5; pass++)
                {
                    for (int i = 0; i < tiles.Count; i++)
                    {
                        PlanetTile pt = tiles[i].tile;
                        int dist = tiles[i].dist;
                        Tile t = pt.Tile;
                        if (t == null) continue;
                        float num = Mathf.Max(0f, -t.elevation) * Rand.Range(0.6f, 0.9f);
                        float num2 = (float)dist / 15f;
                        float num3 = 1f - num2 * num2;
                        t.elevation = Mathf.Min(t.elevation + (num + 10f * Rand.Range(0.75f, 1.25f)) * num3, 150f);
                        if (t.elevation > 0f && t.PrimaryBiome != null && t.PrimaryBiome.isWaterBiome)
                        {
                            if (mBiomeFrom.Invoke(null, new object[] { pt }) is BiomeDef newBiome)
                                t.PrimaryBiome = newBiome;
                        }
                    }
                }
            }
            finally
            {
                Rand.PopState();
            }

            try
            {
                if (drawLayerUpliftType != null && mClearUplift != null && Find.World?.renderer != null)
                {
                    MethodInfo getLayer = AccessTools.Method(typeof(WorldRenderer), "GetLayer", new[] { typeof(PlanetLayer) }, new[] { drawLayerUpliftType });
                    object upliftLayer = getLayer?.Invoke(Find.World.renderer, new object[] { planetTile.Layer });
                    if (upliftLayer != null) mClearUplift.Invoke(upliftLayer, null);
                }
                Find.World?.renderer?.GetLayer<WorldDrawLayer_Terrain>(planetTile.Layer)?.RegenerateNow();
            }
            catch { }

            QuestUtility.SendQuestTargetSignals(__instance.parent?.questTags, "Clear");
            return false;
        }
    }

    // =========================================================================
    // 4. LocalImperialKnights MapComponent_HeliosIntercept (J3-Bonus: Desync + 12.8 ms Perf)
    //    - Perf: early-exit MapComponentTick BEFORE map.listerThings.AllThings when
    //      no eligible Helios/Icarus VehiclePawn is spawned on the map.
    //    - Desync 1: Isolate Gen.RandomHorizontalVector(1f) inside Strike() (was gated
    //      by viewport-dependent ShouldSpawnMotesAt before entering Rand-bracketed FleckMaker).
    //    - Desync 2: Scribe nextShot & struck in ExposeData across /joinpoint reloads.
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    public class Field1wHeliosIntercept
    {
        private static readonly HashSet<string> InterceptorNames = new HashSet<string>
        {
            "LIK_Turret_acastus_helios",
            "LIK_Turret_questoris_icarus"
        };

        private static Type heliosCompType;
        private static Type vehiclePawnType;
        private static PropertyInfo pCompTurrets;
        private static PropertyInfo pTurretsList;
        private static FieldInfo fTurretDef;
        private static FieldInfo fNextShot;
        private static FieldInfo fStruck;
        private static MethodInfo mRandHorizVec;
        private static int isolatedStrikeCalls;

        public Field1wHeliosIntercept(ModContentPack mod)
        {
            try
            {
                heliosCompType = AccessTools.TypeByName("LIK.MapComponent_HeliosIntercept");
                vehiclePawnType = AccessTools.TypeByName("Vehicles.VehiclePawn");
                if (heliosCompType == null) return;

                int patched = 0;

                // Part 1: Perf early-exit before AllThings scan
                if (vehiclePawnType != null)
                {
                    pCompTurrets = AccessTools.Property(vehiclePawnType, "CompVehicleTurrets");
                    Type compTurretsT = pCompTurrets?.PropertyType;
                    pTurretsList = compTurretsT == null ? null : AccessTools.Property(compTurretsT, "Turrets");
                    Type turretT = AccessTools.TypeByName("Vehicles.VehicleTurret");
                    fTurretDef = turretT == null ? null : AccessTools.Field(turretT, "def");

                    MethodInfo mTick = AccessTools.DeclaredMethod(heliosCompType, "MapComponentTick", Type.EmptyTypes);
                    if (mTick != null && pCompTurrets != null && pTurretsList != null && fTurretDef != null)
                    {
                        MpCompat.harmony.Patch(mTick, prefix: new HarmonyMethod(typeof(Field1wHeliosIntercept), nameof(PreHeliosTick)) { priority = Priority.First });
                        patched++;
                    }
                }

                // Part 2: Isolate Gen.RandomHorizontalVector inside Strike()
                mRandHorizVec = AccessTools.Method(typeof(Gen), nameof(Gen.RandomHorizontalVector), new[] { typeof(float) });
                MethodInfo mStrike = AccessTools.DeclaredMethod(heliosCompType, "Strike");
                if (mStrike != null && mRandHorizVec != null)
                {
                    isolatedStrikeCalls = 0;
                    MpCompat.harmony.Patch(mStrike, transpiler: new HarmonyMethod(typeof(Field1wHeliosIntercept), nameof(TranspileStrike)));
                    patched++;
                }

                // Part 3: Scribe nextShot + struck across /joinpoint saves
                fNextShot = AccessTools.DeclaredField(heliosCompType, "nextShot");
                fStruck = AccessTools.DeclaredField(heliosCompType, "struck");
                MethodInfo mExpose = AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.ExposeData), Type.EmptyTypes);
                if (mExpose != null && fNextShot != null && fStruck != null)
                {
                    MpCompat.harmony.Patch(mExpose, postfix: new HarmonyMethod(typeof(Field1wHeliosIntercept), nameof(PostExposeData)));
                    patched++;
                }

                Log.Message($"[MPCompat - FIELD1w] LocalImperialKnights HeliosIntercept active ({patched}/3: vehicle early-exit, Strike Rand isolation [{isolatedStrikeCalls} calls], nextShot/struck ExposeData).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w] LocalImperialKnights HeliosIntercept patch failed: " + ex.Message);
            }
        }

        private static bool PreHeliosTick(MapComponent __instance)
        {
            if (Find.TickManager == null || Find.TickManager.TicksGame % 30 != 0)
                return false;

            Map map = __instance?.map;
            if (map?.mapPawns == null)
                return false;

            // Check whether ANY spawned player-faction VehiclePawn has a Helios/Icarus turret BEFORE scanning map.listerThings.AllThings!
            Faction fac = Faction.OfPlayerSilentFail;
            if (fac == null) return false;
            List<Pawn> pawns = map.mapPawns.SpawnedPawnsInFaction(fac);
            if (pawns == null || pawns.Count == 0)
                return false;

            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn p = pawns[i];
                if (p == null || p.Dead || p.Downed || !vehiclePawnType.IsInstanceOfType(p))
                    continue;

                object compTurrets = pCompTurrets.GetValue(p);
                if (compTurrets == null) continue;
                if (pTurretsList.GetValue(compTurrets) is not IList turrets) continue;

                for (int t = 0; t < turrets.Count; t++)
                {
                    object turret = turrets[t];
                    if (turret == null) continue;
                    if (fTurretDef.GetValue(turret) is Def def && InterceptorNames.Contains(def.defName))
                        return true; // eligible Helios/Icarus interceptor present -> run original scan
                }
            }

            return false;
        }

        public static Vector3 IsolatedRandomHorizontalVector(float max)
        {
            if (!MP.IsInMultiplayer)
                return Gen.RandomHorizontalVector(max);
            Rand.PushState();
            try { return Gen.RandomHorizontalVector(max); }
            finally { Rand.PopState(); }
        }

        private static IEnumerable<CodeInstruction> TranspileStrike(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo helper = AccessTools.Method(typeof(Field1wHeliosIntercept), nameof(IsolatedRandomHorizontalVector), new[] { typeof(float) });
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.Calls(mRandHorizVec))
                {
                    isolatedStrikeCalls++;
                    yield return new CodeInstruction(OpCodes.Call, helper).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                }
                else
                {
                    yield return ci;
                }
            }
        }

        private static void PostExposeData(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || !ReferenceEquals(__instance.GetType(), heliosCompType))
                return;

            // Mutate readonly dictionary/hashset instances IN-PLACE (never SetValue on private readonly fields!).
            var liveNextShot = fNextShot.GetValue(__instance) as Dictionary<int, int>;
            var liveStruck = fStruck.GetValue(__instance) as HashSet<int>;
            if (liveNextShot == null || liveStruck == null)
                return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                Dictionary<int, int> saveNext = liveNextShot;
                HashSet<int> saveStruck = liveStruck;
                Scribe_Collections.Look(ref saveNext, "mp_heliosNextShot", LookMode.Value, LookMode.Value);
                Scribe_Collections.Look(ref saveStruck, "mp_heliosStruck", LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Dictionary<int, int> loadedNext = null;
                HashSet<int> loadedStruck = null;
                Scribe_Collections.Look(ref loadedNext, "mp_heliosNextShot", LookMode.Value, LookMode.Value);
                Scribe_Collections.Look(ref loadedStruck, "mp_heliosStruck", LookMode.Value);
                liveNextShot.Clear();
                if (loadedNext != null)
                {
                    foreach (var kv in loadedNext)
                        liveNextShot[kv.Key] = kv.Value;
                }
                liveStruck.Clear();
                if (loadedStruck != null)
                {
                    foreach (int id in loadedStruck)
                        liveStruck.Add(id);
                }
            }
        }
    }

    // =========================================================================
    // 5. Vanilla Events Expanded DeepSnow.Destroy (S4-17, MED)
    //    Replaces Find.CurrentMap with this.Map so snow melts on its own map.
    // =========================================================================
    [MpCompatFor("VanillaExpanded.VEE")]
    public class Field1wVeeDeepSnow
    {
        private static int replacedCount;

        public Field1wVeeDeepSnow(ModContentPack mod)
        {
            try
            {
                MethodInfo mDestroy = AccessTools.DeclaredMethod("VEE.DeepSnow:Destroy", new[] { typeof(DestroyMode) });
                if (mDestroy == null) return;

                replacedCount = 0;
                MpCompat.harmony.Patch(mDestroy, transpiler: new HarmonyMethod(typeof(Field1wVeeDeepSnow), nameof(TranspileDestroy)));
                Log.Message($"[MPCompat - FIELD1w] VEE.DeepSnow.Destroy Find.CurrentMap -> this.Map active (replaced={replacedCount}, S4-17).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w] VEE.DeepSnow.Destroy patch failed: " + ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDestroy(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo mCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            MethodInfo mThingMap = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Map));
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.Calls(mCurrentMap))
                {
                    replacedCount++;
                    var ldThis = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return ldThis;
                    yield return new CodeInstruction(OpCodes.Call, mThingMap);
                }
                else
                {
                    yield return ci;
                }
            }
        }
    }
}
