using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Disco! (co.uk.epicguru.disco / 2436747646)
    //
    // Desync & thread-safety causes fixed here:
    //   1. Building_DJStand.RecalculateFloor() spawns Task.Run calling
    //      EdgeDistanceCalculator.Run(floorCells), which calls non-thread-safe
    //      Verse.GenAdjFast.AdjacentCells8Way (shared static resultList +
    //      working flag without try/finally) while the main thread ticks ->
    //      races pathfinding/AI/fire and throws InvalidOperationException,
    //      permanently bricking GenAdjFast.working = true. It also races
    //      floorCells mutation and leaves runningTask = true on exception.
    //      Fix: replace EdgeDistanceCalculator.Run with a GenAdj.AdjacentCells
    //      implementation and run RecalculateFloor synchronously on the main
    //      thread in MP (zero Task.Run, zero GenAdjFast race).
    //   2. SongPlayer / ColorVideo use async Task.Run audio loading + local
    //      AudioSource/VideoPlayer playback timing to decide when tracks end,
    //      causing Building_DJStand.Tick() / TickFloor() to pick SequenceDefs
    //      (RandomElementByWeight), construct DiscoProgram (Rand.Range), run
    //      SequenceHandler (Rand.Chance / RandomElementByWeight), and emit
    //      historical Messages.Message("DSC.NowPlaying") (UniqueIDsManager
    //      nextMessageID + Find.Archive.Add) at different ticks per PC.
    //      Fix: isolate BOTH Verse.Rand AND UniqueIdsPatch.useLocalIdsOverride
    //      (forcing negative local message IDs so ArchiveAddPatch skips them)
    //      around all cosmetic light/audio sequence hooks, and isolate
    //      RandomElementByWeight in Building_DJStand.Tick via transpiler
    //      while leaving base.Tick() untouched.
    //   3. Building_DJStand.Tick() coupled simulation state PickSequenceIfNull
    //      to divergent cosmetic CurrentSequence != null when the DJ pawn left
    //      InteractionCell (power draw / NoPowerWarning / NoPowerShutdown).
    //      Fix: PreDjStandTick clears PickSequenceIfNull = false deterministically
    //      in MP whenever floorCells >= 2 && glowGrid != null && PickSequenceIfNull
    //      && !DebuggingMode && InteractionCell.GetFirstPawn(Map) == null.
    //   4. Building_DJStand.GetGizmos() "Trigger now" and "Shuffle" buttons
    //      mutate simulation state unsynced; dev-mode gizmos mutate static
    //      DebuggingMode / PickSequenceIfNull / sequence state unsynced.
    //      Fix: route "Trigger now" and "Shuffle" through MP.RegisterSyncMethod
    //      with full faction/power/cooldown/gathering validation and
    //      historical: false failure toast; hide unsynced dev gizmos in MP.
    //   5. Disco.Settings simulation-affecting static fields (DiscoMaxFloorSize,
    //      WattsPerFloorTile, ManualTriggerCooldown) can diverge between PCs
    //      at load or via mid-session Mod Settings slider edits.
    //      Fix: Host-scribe all 3 on Game.ExposeSmallComponents, lock them
    //      against mid-session DoSettingsWindowContents edits, preserve each
    //      player's own local config values during Settings.ExposeData Saving,
    //      restore local values on StopMultiplayer / next single-player load,
    //      and force Building_DJStand.DebuggingMode = false on MP load.
    // =========================================================================
    [MpCompatFor("co.uk.epicguru.disco")]
    internal class FieldV2Disco
    {
        private const string Tag = "[MPCompat - Disco!] ";

        private static Type djStandType;
        private static Type glowGridType;
        private static FieldInfo fTicksSinceForceStarted;
        private static FieldInfo fPickSequenceIfNull;
        private static FieldInfo fDebuggingMode;
        private static FieldInfo fFloorCells;
        private static FieldInfo fGlowGrid;
        private static FieldInfo fBlock;
        private static FieldInfo fEdgeDistances;
        private static FieldInfo fHighestEdgeDistance;
        private static FieldInfo fRunningTask;
        private static PropertyInfo pCurrentSequence;
        private static PropertyInfo pPower;
        private static MethodInfo mFloodFill;
        private static MethodInfo mTryGetFloorStart;
        private static MethodInfo mRemapEdgeDistances;
        private static ConstructorInfo cGlowGrid;

        private static FieldInfo fUseLocalIdsOverride;

        // Simulation-affecting Disco.Settings static fields
        private static FieldInfo fDiscoMaxFloorSize;
        private static FieldInfo fWattsPerFloorTile;
        private static FieldInfo fManualTriggerCooldown;

        private static bool hasLocalSettingsBackup;
        private static int localDiscoMaxFloorSize;
        private static float localWattsPerFloorTile;
        private static float localManualTriggerCooldown;

        private static bool hasHostSettings;
        private static int hostDiscoMaxFloorSize;
        private static float hostWattsPerFloorTile;
        private static float hostManualTriggerCooldown;

        private struct CosmeticIsolationState
        {
            public bool Active;
            public bool PrevLocalIds;
            public bool SetLocalIds;
        }

        public FieldV2Disco(ModContentPack mod)
        {
            try
            {
                var self = typeof(FieldV2Disco);
                djStandType = AccessTools.TypeByName("Disco.Building_DJStand");
                glowGridType = AccessTools.TypeByName("Disco.DiscoFloorGlowGrid");
                var edgeCalcType = AccessTools.TypeByName("Disco.EdgeDistanceCalculator");
                var seqDefType = AccessTools.TypeByName("Disco.SequenceDef");
                var seqHandlerType = AccessTools.TypeByName("Disco.SequenceHandler");
                var discoProgramType = AccessTools.TypeByName("Disco.Programs.DiscoProgram");
                var settingsType = AccessTools.TypeByName("Disco.Settings");
                var coreType = AccessTools.TypeByName("Disco.Core");

                if (djStandType == null)
                {
                    Log.Warning(Tag + "Disco.Building_DJStand not found; skipped.");
                    return;
                }

                fTicksSinceForceStarted = AccessTools.Field(djStandType, "ticksSinceForceStarted");
                fPickSequenceIfNull = AccessTools.Field(djStandType, "PickSequenceIfNull");
                fDebuggingMode = AccessTools.Field(djStandType, "DebuggingMode");
                fFloorCells = AccessTools.Field(djStandType, "floorCells");
                fGlowGrid = AccessTools.Field(djStandType, "glowGrid");
                fBlock = AccessTools.Field(djStandType, "block");
                fEdgeDistances = AccessTools.Field(djStandType, "edgeDistances");
                fHighestEdgeDistance = AccessTools.Field(djStandType, "highestEdgeDistance");
                fRunningTask = AccessTools.Field(djStandType, "runningTask");
                pCurrentSequence = AccessTools.Property(djStandType, "CurrentSequence");
                pPower = AccessTools.Property(djStandType, "Power");
                mFloodFill = AccessTools.DeclaredMethod(djStandType, "FloodFillDiscoFloorCells");
                mTryGetFloorStart = AccessTools.DeclaredMethod(djStandType, "TryGetFloorStart", Type.EmptyTypes);
                mRemapEdgeDistances = AccessTools.DeclaredMethod(djStandType, "RemapEdgeDistances");
                cGlowGrid = glowGridType == null ? null : AccessTools.Constructor(glowGridType, new[] { typeof(IReadOnlyCollection<IntVec3>) });
                fUseLocalIdsOverride = AccessTools.Field("Multiplayer.Client.Patches.UniqueIdsPatch:useLocalIdsOverride");

                if (fTicksSinceForceStarted == null || fPickSequenceIfNull == null || pCurrentSequence == null || pPower == null)
                    Log.Warning(Tag + "One or more Building_DJStand members missing; check Disco! version.");
                if (fUseLocalIdsOverride == null)
                    Log.Warning(Tag + "UniqueIdsPatch.useLocalIdsOverride not found; NowPlaying message IDs cannot be localized.");

                if (settingsType != null)
                {
                    fDiscoMaxFloorSize = AccessTools.Field(settingsType, "DiscoMaxFloorSize");
                    fWattsPerFloorTile = AccessTools.Field(settingsType, "WattsPerFloorTile");
                    fManualTriggerCooldown = AccessTools.Field(settingsType, "ManualTriggerCooldown");
                }

                int patched = 0;

                // 1. Eliminate GenAdjFast background-thread race in EdgeDistanceCalculator.Run & RecalculateFloor.
                if (edgeCalcType != null)
                {
                    var runM = AccessTools.DeclaredMethod(edgeCalcType, "Run", new[] { typeof(IReadOnlyCollection<IntVec3>) });
                    if (runM != null && Track2SMF.Patch(runM, self, prefix: nameof(PreEdgeDistanceRun),
                        label: "Disco EdgeDistanceCalculator.Run thread-safe GenAdj"))
                        patched++;
                }

                var recalcM = AccessTools.DeclaredMethod(djStandType, "RecalculateFloor", Type.EmptyTypes);
                if (recalcM != null && fFloorCells != null && fGlowGrid != null && fBlock != null
                    && fEdgeDistances != null && fHighestEdgeDistance != null && fRunningTask != null
                    && mFloodFill != null && mTryGetFloorStart != null && mRemapEdgeDistances != null && cGlowGrid != null)
                {
                    if (Track2SMF.Patch(recalcM, self, prefix: nameof(PreRecalculateFloor),
                        label: "Disco Building_DJStand.RecalculateFloor sync main-thread"))
                        patched++;
                }
                else
                {
                    Log.Warning(Tag + "RecalculateFloor reflection members missing; falling back to EdgeDistanceCalculator patch only.");
                }

                // 2. Isolate Rand + UniqueIDsManager (NowPlaying toast IDs/Archive) on cosmetic light/audio hooks.
                var tickFloorM = AccessTools.DeclaredMethod(djStandType, "TickFloor", Type.EmptyTypes);
                if (tickFloorM != null && PatchIsolateCosmetic(tickFloorM, self, "Disco Building_DJStand.TickFloor"))
                    patched++;

                if (seqDefType != null)
                {
                    var createHandlerM = AccessTools.DeclaredMethod(seqDefType, "CreateAndInitHandler", new[] { djStandType });
                    if (createHandlerM != null && PatchIsolateCosmetic(createHandlerM, self, "Disco SequenceDef.CreateAndInitHandler"))
                        patched++;
                }

                if (seqHandlerType != null)
                {
                    var seqInitM = AccessTools.DeclaredMethod(seqHandlerType, "Init", Type.EmptyTypes);
                    if (seqInitM != null && PatchIsolateCosmetic(seqInitM, self, "Disco SequenceHandler.Init"))
                        patched++;

                    var seqTickM = AccessTools.DeclaredMethod(seqHandlerType, "Tick", Type.EmptyTypes);
                    if (seqTickM != null && PatchIsolateCosmetic(seqTickM, self, "Disco SequenceHandler.Tick"))
                        patched++;
                }

                if (discoProgramType != null)
                {
                    foreach (var ctor in AccessTools.GetDeclaredConstructors(discoProgramType, searchForStatic: false))
                    {
                        if (PatchIsolateCosmetic(ctor, self, "Disco DiscoProgram..ctor"))
                            patched++;
                    }
                }

                // 3. Decouple sim PickSequenceIfNull from divergent cosmetic CurrentSequence & isolate RandomElementByWeight in Tick.
                var tickM = AccessTools.DeclaredMethod(djStandType, "Tick", Type.EmptyTypes);
                if (tickM != null && Track2SMF.Patch(tickM, self, prefix: nameof(PreDjStandTick), transpiler: nameof(TranspileDjStandTick),
                    label: "Disco Building_DJStand.Tick determinism"))
                    patched++;

                // 4. Sync "Trigger now" and "Shuffle" player gizmos and hide unsynced dev gizmos in MP.
                var getGizmosM = AccessTools.DeclaredMethod(djStandType, "GetGizmos", Type.EmptyTypes);
                if (getGizmosM != null)
                {
                    MP.RegisterSyncMethod(self, nameof(SyncTriggerNow)).CancelIfAnyArgNull();
                    MP.RegisterSyncMethod(self, nameof(SyncShuffle)).CancelIfAnyArgNull();
                    if (Track2SMF.Patch(getGizmosM, self, postfix: nameof(PostGetGizmos), label: "Disco Building_DJStand.GetGizmos"))
                        patched++;
                }

                // 5. Host-sync simulation-affecting Disco.Settings static fields, lock against mid-session local edits,
                //    preserve each player's own saved config file, and restore local values on StopMultiplayer.
                if (fDiscoMaxFloorSize != null && fWattsPerFloorTile != null && fManualTriggerCooldown != null)
                {
                    var exposeSmall = AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents", Type.EmptyTypes);
                    if (exposeSmall != null && Track2SMF.Patch(exposeSmall, self, postfix: nameof(PostGameExposeSmallComponents),
                        label: "Disco Settings Game.ExposeSmallComponents sync"))
                        patched++;

                    var stopMp = AccessTools.DeclaredMethod("Multiplayer.Client.Multiplayer:StopMultiplayer");
                    if (stopMp != null && Track2SMF.Patch(stopMp, self, finalizer: nameof(StopMultiplayerFinalizer),
                        label: "Disco Settings StopMultiplayer restore"))
                        patched++;

                    if (coreType != null)
                    {
                        var doSettingsM = AccessTools.DeclaredMethod(coreType, "DoSettingsWindowContents", new[] { typeof(Rect) });
                        if (doSettingsM != null && Track2SMF.Patch(doSettingsM, self, prefix: nameof(PreDoSettingsWindowContents),
                            finalizer: nameof(FinDoSettingsWindowContents), label: "Disco Core.DoSettingsWindowContents MP lock"))
                            patched++;
                    }

                    if (settingsType != null)
                    {
                        var settingsExposeM = AccessTools.DeclaredMethod(settingsType, "ExposeData", Type.EmptyTypes);
                        if (settingsExposeM != null && Track2SMF.Patch(settingsExposeM, self, prefix: nameof(PreSettingsExposeData),
                            finalizer: nameof(FinSettingsExposeData), label: "Disco Settings.ExposeData preserve local"))
                            patched++;
                    }
                }
                else
                {
                    Log.Warning(Tag + "Disco.Settings sim fields not found; settings sync skipped.");
                }

                Log.Message($"{Tag}Installed {patched} MP determinism, thread-safety, settings sync & gizmo patches.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        // Thread-safe replacement for Disco.EdgeDistanceCalculator.Run using GenAdj.AdjacentCells (immutable IntVec3[8])
        // instead of Verse.GenAdjFast.AdjacentCells8Way (non-thread-safe static List + working bool).
        private static float[] ComputeEdgeDistancesThreadSafe(IReadOnlyCollection<IntVec3> cellsRaw)
        {
            if (cellsRaw == null || cellsRaw.Count == 0)
                return Array.Empty<float>();

            float[] result = new float[cellsRaw.Count];
            var borderCells = new HashSet<IntVec3>(128);
            var cellSet = new HashSet<IntVec3>(cellsRaw.Count);
            foreach (var c in cellsRaw)
                cellSet.Add(c);

            IntVec3[] offsets = GenAdj.AdjacentCells;
            foreach (var c in cellSet)
            {
                for (int i = 0; i < offsets.Length; i++)
                {
                    IntVec3 adj = c + offsets[i];
                    if (!cellSet.Contains(adj))
                        borderCells.Add(adj);
                }
            }

            int idx = 0;
            foreach (var c in cellSet)
            {
                Vector2 p = new Vector2(c.x + 0.5f, c.z + 0.5f);
                float minSq = float.MaxValue;
                foreach (var b in borderCells)
                {
                    float dx = (b.x + 0.5f) - p.x;
                    float dz = (b.z + 0.5f) - p.y;
                    float sq = dx * dx + dz * dz;
                    if (sq < minSq)
                        minSq = sq;
                }
                result[idx++] = Mathf.Sqrt(minSq);
            }

            return result;
        }

        private static bool PreEdgeDistanceRun(IReadOnlyCollection<IntVec3> cellsRaw, ref float[] __result)
        {
            __result = ComputeEdgeDistancesThreadSafe(cellsRaw);
            return false;
        }

        private static bool PreRecalculateFloor(Building __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || !djStandType.IsInstanceOfType(__instance))
                return true;

            Map map = __instance.Map;
            IntVec3 startCell = (IntVec3)mTryGetFloorStart.Invoke(__instance, null);
            int maxSize = fDiscoMaxFloorSize != null ? (int)fDiscoMaxFloorSize.GetValue(null) : 5000;
            var floorCells = fFloorCells.GetValue(__instance) as HashSet<IntVec3>;

            object[] floodArgs = new object[] { map, startCell, maxSize, floorCells };
            mFloodFill.Invoke(null, floodArgs);
            floorCells = floodArgs[3] as HashSet<IntVec3>;
            fFloorCells.SetValue(__instance, floorCells);

            object glowGrid = (floorCells != null && floorCells.Count >= 2) ? cGlowGrid.Invoke(new object[] { floorCells }) : null;
            fGlowGrid.SetValue(__instance, glowGrid);

            if (fBlock.GetValue(__instance) == null)
                fBlock.SetValue(__instance, new MaterialPropertyBlock());

            if (floorCells == null || floorCells.Count < 2)
                return false;

            float[] rawDistances = ComputeEdgeDistancesThreadSafe(floorCells);
            object[] remapArgs = new object[] { rawDistances, 0f };
            float[] remapped = (float[])mRemapEdgeDistances.Invoke(__instance, remapArgs);
            fEdgeDistances.SetValue(__instance, remapped);
            fHighestEdgeDistance.SetValue(__instance, (float)remapArgs[1]);
            fRunningTask.SetValue(__instance, false);
            return false;
        }

        private static void PreDjStandTick(Building __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __instance.Map == null || !djStandType.IsInstanceOfType(__instance))
                return;

            if (fPickSequenceIfNull == null || fFloorCells == null || fGlowGrid == null)
                return;

            if (!(bool)fPickSequenceIfNull.GetValue(__instance))
                return;

            if (fDebuggingMode != null && (bool)fDebuggingMode.GetValue(null))
                return;

            var cells = fFloorCells.GetValue(__instance) as HashSet<IntVec3>;
            if (cells == null || cells.Count < 2 || fGlowGrid.GetValue(__instance) == null)
                return;

            // Deterministically drop PickSequenceIfNull when the DJ leaves InteractionCell, regardless of whether
            // local audio already finished CurrentSequence on this PC.
            if (__instance.InteractionCell.GetFirstPawn(__instance.Map) == null)
            {
                fPickSequenceIfNull.SetValue(__instance, false);
                pCurrentSequence?.SetValue(__instance, null);
            }
        }

        private static bool PatchIsolateCosmetic(MethodBase target, Type self, string label)
        {
            return Track2SMF.Patch(
                target,
                self,
                prefix: nameof(PreIsolateCosmetic),
                finalizer: nameof(FinIsolateCosmetic),
                label: label);
        }

        private static void PreIsolateCosmetic(out CosmeticIsolationState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer)
                return;

            Rand.PushState();
            __state.Active = true;
            if (fUseLocalIdsOverride != null)
            {
                __state.PrevLocalIds = (bool)fUseLocalIdsOverride.GetValue(null);
                fUseLocalIdsOverride.SetValue(null, true);
                __state.SetLocalIds = true;
            }
        }

        private static void FinIsolateCosmetic(CosmeticIsolationState __state)
        {
            if (!__state.Active)
                return;

            try
            {
                if (__state.SetLocalIds && fUseLocalIdsOverride != null)
                    fUseLocalIdsOverride.SetValue(null, __state.PrevLocalIds);
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static void CaptureLocalBackupIfNeeded()
        {
            if (hasLocalSettingsBackup || fDiscoMaxFloorSize == null || fWattsPerFloorTile == null || fManualTriggerCooldown == null)
                return;

            localDiscoMaxFloorSize = (int)fDiscoMaxFloorSize.GetValue(null);
            localWattsPerFloorTile = (float)fWattsPerFloorTile.GetValue(null);
            localManualTriggerCooldown = (float)fManualTriggerCooldown.GetValue(null);
            hasLocalSettingsBackup = true;
        }

        private static void ApplyHostSettings()
        {
            if (!hasHostSettings)
                return;

            fDiscoMaxFloorSize?.SetValue(null, hostDiscoMaxFloorSize);
            fWattsPerFloorTile?.SetValue(null, hostWattsPerFloorTile);
            fManualTriggerCooldown?.SetValue(null, hostManualTriggerCooldown);
        }

        private static void PreDoSettingsWindowContents()
        {
            if (!MP.IsInMultiplayer || fDiscoMaxFloorSize == null || fWattsPerFloorTile == null || fManualTriggerCooldown == null)
                return;

            if (!hasHostSettings)
            {
                CaptureLocalBackupIfNeeded();
                hostDiscoMaxFloorSize = (int)fDiscoMaxFloorSize.GetValue(null);
                hostWattsPerFloorTile = (float)fWattsPerFloorTile.GetValue(null);
                hostManualTriggerCooldown = (float)fManualTriggerCooldown.GetValue(null);
                hasHostSettings = true;
            }
        }

        private static void FinDoSettingsWindowContents()
        {
            if (!MP.IsInMultiplayer || !hasHostSettings)
                return;

            // Keep simulation-affecting fields locked to the synced host values during an active MP session.
            ApplyHostSettings();
        }

        private static void PreSettingsExposeData(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !hasLocalSettingsBackup || !hasHostSettings || Scribe.mode != LoadSaveMode.Saving)
                return;

            // Preserve the player's own local config values when RimWorld saves Disco! mod settings during MP.
            fDiscoMaxFloorSize?.SetValue(null, localDiscoMaxFloorSize);
            fWattsPerFloorTile?.SetValue(null, localWattsPerFloorTile);
            fManualTriggerCooldown?.SetValue(null, localManualTriggerCooldown);
            __state = true;
        }

        private static void FinSettingsExposeData(bool __state)
        {
            if (__state)
                ApplyHostSettings();
        }

        private static void PostGameExposeSmallComponents()
        {
            if (fDiscoMaxFloorSize == null || fWattsPerFloorTile == null || fManualTriggerCooldown == null)
                return;

            if (!MP.IsInMultiplayer)
            {
                RestoreLocalSettings();
                return;
            }

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                int vMaxFloor = (int)fDiscoMaxFloorSize.GetValue(null);
                float vWatts = (float)fWattsPerFloorTile.GetValue(null);
                float vCooldown = (float)fManualTriggerCooldown.GetValue(null);

                hostDiscoMaxFloorSize = vMaxFloor;
                hostWattsPerFloorTile = vWatts;
                hostManualTriggerCooldown = vCooldown;
                hasHostSettings = true;

                Scribe_Values.Look(ref vMaxFloor, "mpCompat_disco_maxFloorSize", 5000, forceSave: true);
                Scribe_Values.Look(ref vWatts, "mpCompat_disco_wattsPerTile", 1f, forceSave: true);
                Scribe_Values.Look(ref vCooldown, "mpCompat_disco_manualCooldown", 10f, forceSave: true);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                // Ensure single-player dev toggle cannot carry over into MP.
                fDebuggingMode?.SetValue(null, false);

                if (Scribe.loader?.curXmlParent?["mpCompat_disco_maxFloorSize"] == null)
                    return;

                CaptureLocalBackupIfNeeded();

                int vMaxFloor = 5000;
                float vWatts = 1f;
                float vCooldown = 10f;

                Scribe_Values.Look(ref vMaxFloor, "mpCompat_disco_maxFloorSize", 5000, forceSave: true);
                Scribe_Values.Look(ref vWatts, "mpCompat_disco_wattsPerTile", 1f, forceSave: true);
                Scribe_Values.Look(ref vCooldown, "mpCompat_disco_manualCooldown", 10f, forceSave: true);

                hostDiscoMaxFloorSize = vMaxFloor;
                hostWattsPerFloorTile = vWatts;
                hostManualTriggerCooldown = vCooldown;
                hasHostSettings = true;
                ApplyHostSettings();
            }
        }

        private static void StopMultiplayerFinalizer()
        {
            RestoreLocalSettings();
        }

        private static void RestoreLocalSettings()
        {
            hasHostSettings = false;
            if (!hasLocalSettingsBackup)
                return;

            try
            {
                fDiscoMaxFloorSize?.SetValue(null, localDiscoMaxFloorSize);
                fWattsPerFloorTile?.SetValue(null, localWattsPerFloorTile);
                fManualTriggerCooldown?.SetValue(null, localManualTriggerCooldown);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "Failed restoring local Disco.Settings: " + ex.Message);
            }
            finally
            {
                hasLocalSettingsBackup = false;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDjStandTick(IEnumerable<CodeInstruction> instructions)
        {
            var helperOpen = AccessTools.DeclaredMethod(typeof(FieldV2Disco), nameof(PickRandomElementIsolated));
            int replaced = 0;

            foreach (var ci in instructions)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt)
                    && ci.operand is MethodInfo mi
                    && mi.IsGenericMethod
                    && mi.DeclaringType == typeof(GenCollection)
                    && mi.Name == nameof(GenCollection.RandomElementByWeight)
                    && mi.GetParameters().Length == 2
                    && helperOpen != null)
                {
                    var genArgs = mi.GetGenericArguments();
                    if (genArgs.Length == 1)
                    {
                        var closed = helperOpen.MakeGenericMethod(genArgs[0]);
                        yield return new CodeInstruction(OpCodes.Call, closed).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                        replaced++;
                        continue;
                    }
                }
                yield return ci;
            }

            if (replaced == 0)
                Log.Warning(Tag + "TranspileDjStandTick replaced 0 RandomElementByWeight calls!");
        }

        private static T PickRandomElementIsolated<T>(IEnumerable<T> source, Func<T, float> weightSelector)
        {
            if (!MP.IsInMultiplayer)
                return source.RandomElementByWeight(weightSelector);

            Rand.PushState();
            try
            {
                return source.RandomElementByWeight(weightSelector);
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static bool IsUnsyncedDevGizmo(Command cmd)
        {
            string lbl = cmd.defaultLabel;
            return string.Equals(lbl, "Toggle debugging mode", StringComparison.Ordinal)
                || string.Equals(lbl, "Set program", StringComparison.Ordinal)
                || string.Equals(lbl, "Add program", StringComparison.Ordinal)
                || string.Equals(lbl, "Start sequence", StringComparison.Ordinal)
                || string.Equals(lbl, "Toggle auto pick", StringComparison.Ordinal);
        }

        private static IEnumerable<Gizmo> PostGetGizmos(IEnumerable<Gizmo> __result, Building __instance)
        {
            if (__result == null)
                yield break;

            if (!MP.IsInMultiplayer || __instance == null || !djStandType.IsInstanceOfType(__instance))
            {
                foreach (var g in __result)
                    yield return g;
                yield break;
            }

            string triggerLabel = "DSC.TriggerNowLabel".Translate();
            string shuffleLabel = "DSC.ShuffleLabel".Translate();

            foreach (var g in __result)
            {
                if (g is Command anyCmd && IsUnsyncedDevGizmo(anyCmd))
                    continue;

                if (g is Command_Action cmd && cmd.action != null)
                {
                    if (string.Equals(cmd.defaultLabel, triggerLabel, StringComparison.Ordinal))
                    {
                        var stand = __instance;
                        cmd.action = () => SyncTriggerNow(stand);
                    }
                    else if (string.Equals(cmd.defaultLabel, shuffleLabel, StringComparison.Ordinal))
                    {
                        var stand = __instance;
                        cmd.action = () => SyncShuffle(stand);
                    }
                }
                yield return g;
            }
        }

        private static void SyncTriggerNow(Building djStand)
        {
            if (djStand == null || djStand.Destroyed || !djStand.Spawned || djStand.Map == null || !djStandType.IsInstanceOfType(djStand))
                return;

            if (djStand.Faction != Faction.OfPlayer)
                return;

            var power = pPower?.GetValue(djStand) as CompPowerTrader;
            if (power != null && !power.PowerOn)
                return;

            if (fTicksSinceForceStarted != null)
            {
                int ticksSince = (int)fTicksSinceForceStarted.GetValue(djStand);
                float cooldownDays = fManualTriggerCooldown != null ? (float)fManualTriggerCooldown.GetValue(null) : 10f;
                int cooldownTicks = Mathf.RoundToInt(cooldownDays * 60000f);
                if (ticksSince < cooldownTicks)
                    return;
            }

            if (GatheringsUtility.AnyLordJobPreventsNewGatherings(djStand.Map))
                return;

            var gatheringDef = DefDatabase<GatheringDef>.GetNamedSilentFail("DSC_DiscoGathering");
            var worker = gatheringDef?.Worker;
            if (worker == null || !worker.CanExecute(djStand.Map))
                return;

            if (!worker.TryExecute(djStand.Map))
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Messages.Message("DSC.FailedToStart".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            }
            else if (fTicksSinceForceStarted != null)
            {
                fTicksSinceForceStarted.SetValue(djStand, 0);
            }
        }

        private static void SyncShuffle(Building djStand)
        {
            if (djStand == null || djStand.Destroyed || !djStand.Spawned || !djStandType.IsInstanceOfType(djStand))
                return;

            if (djStand.Faction != Faction.OfPlayer)
                return;

            if (fPickSequenceIfNull != null && fPickSequenceIfNull.GetValue(djStand) is bool pick && !pick)
                return;

            pCurrentSequence?.SetValue(djStand, null);
        }
    }
}
