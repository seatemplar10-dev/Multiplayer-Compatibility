using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Consolidated FIELD1p surgical Tier-1 MP compatibility hotfixes (MPC-8):
    /// - ferny.footsteps: isolate PlayFootstepAt Rand + clear static states on ClearAllMapsAndWorld.
    /// - Grizzlemethis.TradingSpot.RW: replace CurrentMap in ctor, deterministic SpawnSetup dedup, aligned Tick counter.
    /// - tk421storm.prioritytreatmentressurected: aligned MapComponentTick counter, clear static cache, multifaction NeedsRescueOnly.
    /// - ferny.pacingmanager: Spectator/multifaction GetCurrentPlayerEra + skip FixResearchProgress in MP.
    /// - 11Bullets.BirdsBeyond: guard null clickedPawn.training in FloatmenuOptionProvider_PickUpBird.
    /// </summary>

    [MpCompatFor("ferny.footsteps")]
    internal class Field1pFootstepsCompat
    {
        private static FieldInfo fStates;

        public Field1pFootstepsCompat(ModContentPack mod)
        {
            var mgrType = AccessTools.TypeByName("Footsteps.FootstepManager");
            var mPlay = mgrType == null ? null : AccessTools.DeclaredMethod(mgrType, "PlayFootstepAt");
            fStates = mgrType == null ? null : AccessTools.DeclaredField(mgrType, "states");
            if (mPlay == null)
            {
                Log.Warning("[MPCompat - FIELD1p] Footsteps: FootstepManager.PlayFootstepAt not found");
                return;
            }

            MpCompat.harmony.Patch(mPlay,
                prefix: new HarmonyMethod(typeof(Field1pFootstepsCompat), nameof(PrePlayFootstepAt)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(Field1pFootstepsCompat), nameof(FinalizerPlayFootstepAt)) { priority = Priority.Last });

            var mTryPlay = AccessTools.DeclaredMethod(mgrType, "TryPlayFootstep", new[] { typeof(Pawn_PathFollower) });
            if (mTryPlay != null)
            {
                MpCompat.harmony.Patch(mTryPlay,
                    prefix: new HarmonyMethod(typeof(Field1pFootstepsCompat), nameof(PreTryPlayFootstep)) { priority = Priority.First });
            }

            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null && fStates != null)
                MpCompat.harmony.Patch(clearAll, postfix: new HarmonyMethod(typeof(Field1pFootstepsCompat), nameof(PostClearAllMapsAndWorld)));

            Log.Message("[MPCompat - FIELD1p] Footsteps: PlayFootstepAt Rand isolated + off-camera TryPlayFootstep cull + states cleared on unload");
        }

        private static bool PreTryPlayFootstep(Pawn_PathFollower pather)
        {
            if (WorldRendererUtility.WorldSelected)
                return false;
            Pawn pawn = pather?.pawn;
            Map map = pawn?.Map;
            if (map == null)
                return false;
            Map viewed = Field1wSimTpsPack.GetViewedMap();
            if (map != viewed)
                return Field1wSimTpsPack.IsVehicleMapOnViewedBase(map, viewed);
            CameraDriver cam = Find.CameraDriver;
            if (cam != null && !cam.CurrentViewRect.ExpandedBy(8).Contains(pawn.Position))
                return false;
            return true;
        }

        private static void PrePlayFootstepAt(Pawn pawn, ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer) return;
            int ticks = Find.TickManager?.TicksGame ?? 0;
            Rand.PushState(unchecked(ticks * 397 ^ (pawn?.thingIDNumber ?? 0)));
            __state = true;
        }

        private static Exception FinalizerPlayFootstepAt(bool __state, Exception __exception)
        {
            if (__state) Rand.PopState();
            return __exception;
        }

        private static void PostClearAllMapsAndWorld()
        {
            try { (fStates?.GetValue(null) as IDictionary)?.Clear(); }
            catch { }
        }
    }

    [MpCompatFor("Grizzlemethis.TradingSpot.RW")]
    internal class Field1pTradingSpotCompat
    {
        private static Type tradingSpotType;
        private static FieldInfo fCount;

        public Field1pTradingSpotCompat(ModContentPack mod)
        {
            tradingSpotType = AccessTools.TypeByName("TradingSpot.TradingSpot");
            if (tradingSpotType == null)
            {
                Log.Warning("[MPCompat - FIELD1p] TradingSpot: TradingSpot.TradingSpot type not found");
                return;
            }

            fCount = AccessTools.DeclaredField(tradingSpotType, "count");
            var ctor = AccessTools.DeclaredConstructor(tradingSpotType, Type.EmptyTypes);
            var mTick = AccessTools.DeclaredMethod(tradingSpotType, "Tick");
            var mSpawnSetup = AccessTools.DeclaredMethod(typeof(Building), nameof(Building.SpawnSetup), new[] { typeof(Map), typeof(bool) });

            if (ctor != null)
                MpCompat.harmony.Patch(ctor, transpiler: new HarmonyMethod(typeof(Field1pTradingSpotCompat), nameof(TranspileCtor)));
            if (mSpawnSetup != null)
                MpCompat.harmony.Patch(mSpawnSetup, postfix: new HarmonyMethod(typeof(Field1pTradingSpotCompat), nameof(PostBuildingSpawnSetup)));
            if (mTick != null && fCount != null)
                MpCompat.harmony.Patch(mTick, prefix: new HarmonyMethod(typeof(Field1pTradingSpotCompat), nameof(PreTick)));

            Log.Message("[MPCompat - FIELD1p] TradingSpot: ctor CurrentMap removed in MP, deterministic SpawnSetup dedup, Tick count aligned to TicksGame % 60");
        }

        public static Map GetSafeCurrentMap(Game game)
            => MP.IsInMultiplayer ? null : game?.CurrentMap;

        private static IEnumerable<CodeInstruction> TranspileCtor(IEnumerable<CodeInstruction> instructions)
        {
            var getCurrentMap = AccessTools.PropertyGetter(typeof(Game), nameof(Game.CurrentMap));
            var replacement = AccessTools.Method(typeof(Field1pTradingSpotCompat), nameof(GetSafeCurrentMap));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (getCurrentMap != null && ci.Calls(getCurrentMap))
                {
                    var call = new CodeInstruction(OpCodes.Call, replacement);
                    call.labels.AddRange(ci.labels);
                    call.blocks.AddRange(ci.blocks);
                    replaced++;
                    yield return call;
                }
                else
                {
                    yield return ci;
                }
            }
            if (replaced == 0)
                Log.Warning("[MPCompat - FIELD1p] TradingSpot: no Game.get_CurrentMap found in TradingSpot..ctor");
        }

        private static void PostBuildingSpawnSetup(Building __instance, Map map, bool respawningAfterLoad)
        {
            if (!MP.IsInMultiplayer || respawningAfterLoad || map == null || __instance == null || !tradingSpotType.IsInstanceOfType(__instance))
                return;

            var spots = map.listerThings?.ThingsOfDef(__instance.def);
            if (spots == null || spots.Count <= 1) return;

            List<Thing> dupes = null;
            for (int i = 0; i < spots.Count; i++)
            {
                var t = spots[i];
                if (t != null && t != __instance && !t.Destroyed)
                {
                    dupes ??= new List<Thing>();
                    dupes.Add(t);
                }
            }
            if (dupes == null || dupes.Count == 0) return;

            dupes.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            for (int i = 0; i < dupes.Count; i++)
            {
                if (!dupes[i].Destroyed)
                    dupes[i].Destroy(DestroyMode.Vanish);
            }
            Messages.Message("TradingSpot.AlreadyOnMap".Translate(), MessageTypeDefOf.NegativeEvent, true);
        }

        private static void PreTick(object __instance)
        {
            if (!MP.IsInMultiplayer || Find.TickManager == null || fCount == null) return;
            // Original Tick() checks `if (count++ <= 1) return; count = 0;`: setting 2 on TicksGame % 60 == 0 aligns cadence across host and joiners.
            fCount.SetValue(__instance, (Find.TickManager.TicksGame % 60 == 0) ? 2 : 0);
        }
    }

    [MpCompatFor("tk421storm.prioritytreatmentressurected")]
    internal class Field1pPriorityTreatmentCompat
    {
        private static FieldInfo fTicks;
        private static FieldInfo fMapsWithPatients;
        private static FieldInfo fPatientsRecordedForGame;
        private static MethodInfo mIsPatientKind;
        private static MethodInfo mCanRescueNowByPlayer;

        public Field1pPriorityTreatmentCompat(ModContentPack mod)
        {
            var mapCompType = AccessTools.TypeByName("TKS_PriorityTreatment.MapComponent_PriorityTreatment");
            var mainType = AccessTools.TypeByName("TKS_PriorityTreatment.TKS_PriorityTreatment");
            if (mapCompType == null || mainType == null)
            {
                Log.Warning("[MPCompat - FIELD1p] PriorityTreatment: core types not found");
                return;
            }

            fTicks = AccessTools.DeclaredField(mapCompType, "ticks");
            var mTick = AccessTools.DeclaredMethod(mapCompType, "MapComponentTick");
            if (mTick != null && fTicks != null)
                MpCompat.harmony.Patch(mTick, prefix: new HarmonyMethod(typeof(Field1pPriorityTreatmentCompat), nameof(PreMapComponentTick)));

            fMapsWithPatients = AccessTools.DeclaredField(mainType, "mapsWithPatients");
            fPatientsRecordedForGame = AccessTools.DeclaredField(mainType, "patientsRecordedForGame");
            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null && fMapsWithPatients != null)
                MpCompat.harmony.Patch(clearAll, postfix: new HarmonyMethod(typeof(Field1pPriorityTreatmentCompat), nameof(PostClearAllMapsAndWorld)));

            var mNeedsRescue = AccessTools.DeclaredMethod(mainType, "NeedsRescueOnly", new[] { typeof(Pawn) });
            mIsPatientKind = AccessTools.DeclaredMethod(mainType, "IsPatientKind", new[] { typeof(Pawn) });
            mCanRescueNowByPlayer = AccessTools.DeclaredMethod(mainType, "CanRescueNowByPlayer", new[] { typeof(Pawn) });
            if (mNeedsRescue != null && mIsPatientKind != null && mCanRescueNowByPlayer != null)
                MpCompat.harmony.Patch(mNeedsRescue, prefix: new HarmonyMethod(typeof(Field1pPriorityTreatmentCompat), nameof(PreNeedsRescueOnly)));

            Log.Message("[MPCompat - FIELD1p] PriorityTreatment: MapComponentTick aligned to TicksGame % 300, static cache cleared on unload, NeedsRescueOnly multifaction-safe");
        }

        private static void PreMapComponentTick(object __instance)
        {
            if (!MP.IsInMultiplayer || Find.TickManager == null || fTicks == null) return;
            fTicks.SetValue(__instance, (Find.TickManager.TicksGame % 300 == 0) ? 300 : 0);
        }

        private static void PostClearAllMapsAndWorld()
        {
            try
            {
                (fMapsWithPatients?.GetValue(null) as HashSet<Map>)?.Clear();
                fPatientsRecordedForGame?.SetValue(null, null);
            }
            catch { }
        }

        private static bool PreNeedsRescueOnly(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (pawn == null || !pawn.Downed || !(pawn.Faction?.IsPlayer ?? false) || pawn.CarriedBy != null)
            {
                __result = false;
                return false;
            }
            __result = (bool)mIsPatientKind.Invoke(null, new object[] { pawn })
                && (bool)mCanRescueNowByPlayer.Invoke(null, new object[] { pawn });
            return false;
        }
    }

    [MpCompatFor("ferny.pacingmanager")]
    internal class Field1pPacingManagerCompat
    {
        public Field1pPacingManagerCompat(ModContentPack mod)
        {
            var settingsType = AccessTools.TypeByName("ProgressionPacing.ProgressionPacingModSettings");
            var gcType = AccessTools.TypeByName("ProgressionPacing.ProgressionPacingGameComponent");
            var mGetEra = settingsType == null ? null : AccessTools.DeclaredMethod(settingsType, "GetCurrentPlayerEra");
            var mFixProg = gcType == null ? null : AccessTools.DeclaredMethod(gcType, "FixResearchProgress");

            if (mGetEra != null)
                MpCompat.harmony.Patch(mGetEra, postfix: new HarmonyMethod(typeof(Field1pPacingManagerCompat), nameof(PostGetCurrentPlayerEra)));
            else
                Log.Warning("[MPCompat - FIELD1p] PacingManager: ProgressionPacingModSettings.GetCurrentPlayerEra not found");

            if (mFixProg != null)
                MpCompat.harmony.Patch(mFixProg, prefix: new HarmonyMethod(typeof(Field1pPacingManagerCompat), nameof(PreFixResearchProgress)));
            else
                Log.Warning("[MPCompat - FIELD1p] PacingManager: ProgressionPacingGameComponent.FixResearchProgress not found");

            Log.Message("[MPCompat - FIELD1p] PacingManager: GetCurrentPlayerEra Spectator/multifaction-aware + FixResearchProgress skipped in MP");
        }

        private static void PostGetCurrentPlayerEra(ref TechLevel __result)
        {
            if (!MP.IsInMultiplayer) return;
            var cur = Faction.OfPlayerSilentFail;
            if (cur != null && !TribalsEraStore.IsSpectator(cur))
            {
                var era = TribalsEraStore.GetFactionEra(cur);
                if (era.HasValue && era.Value != TechLevel.Undefined)
                    __result = era.Value;
                return;
            }

            var all = Find.World?.factionManager?.AllFactionsListForReading;
            if (all == null) return;
            TechLevel best = TechLevel.Undefined;
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f)) continue;
                TechLevel fEra = TribalsEraStore.GetFactionEra(f) ?? f.def?.techLevel ?? TechLevel.Undefined;
                if (fEra > best) best = fEra;
            }
            if (best != TechLevel.Undefined)
                __result = best;
        }

        private static bool PreFixResearchProgress() => !MP.IsInMultiplayer;
    }

    [MpCompatFor("11Bullets.BirdsBeyond")]
    internal class Field1pBirdsBeyondCompat
    {
        public Field1pBirdsBeyondCompat(ModContentPack mod)
        {
            var providerType = AccessTools.TypeByName("_11BulletsBirdAttack.FloatmenuOptionProvider_PickUpBird");
            var mGetOpt = providerType == null ? null : AccessTools.DeclaredMethod(providerType, "GetSingleOptionFor");
            if (mGetOpt == null)
            {
                Log.Warning("[MPCompat - FIELD1p] BirdsBeyond: FloatmenuOptionProvider_PickUpBird.GetSingleOptionFor not found");
                return;
            }

            MpCompat.harmony.Patch(mGetOpt, prefix: new HarmonyMethod(typeof(Field1pBirdsBeyondCompat), nameof(PreGetSingleOptionFor)));
            Log.Message("[MPCompat - FIELD1p] BirdsBeyond: FloatmenuOptionProvider_PickUpBird.GetSingleOptionFor null-training guard installed");
        }

        private static bool PreGetSingleOptionFor(Pawn clickedPawn, ref FloatMenuOption __result)
        {
            if (clickedPawn?.training == null)
            {
                __result = null;
                return false;
            }
            return true;
        }
    }
}
