using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Vlad List 2 — Section A (Rows 37–45d) & Vehicles/Ships (Rows 47–56, 58–59)
    // =========================================================================

    // =========================================================================
    // Row 37a. Vanilla Gravship Expanded (vanillaexpanded.gravship)
    //          Block CaptureGravshipCoroutine (which creates a temp Map/WorldObject
    //          and mutates UniqueIDsManager & saved fields from DrawAt) and isolate
    //          EmitSmoke Rand in DrawGravship.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship")]
    internal class VladL2_GravshipLandingCapture
    {
        private const string Tag = "[MPCompat - VladL2 VGE1 Landing] ";
        private static FieldInfo fCapturedTexture;
        private static PropertyInfo pSavedTex;

        public VladL2_GravshipLandingCapture(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_GravshipLandingCapture);
                var baseT = AccessTools.TypeByName("VanillaGravshipExpanded.LandingStructureBase");
                if (baseT == null) return;

                fCapturedTexture = AccessTools.Field(baseT, "capturedTexture");
                pSavedTex = fCapturedTexture == null ? null : AccessTools.Property(fCapturedTexture.FieldType, "Texture");
                var mDraw = AccessTools.DeclaredMethod(baseT, "DrawGravship", new[] { typeof(Vector3) });
                int patched = 0;
                if (mDraw != null && fCapturedTexture != null && pSavedTex != null)
                {
                    h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreDrawGravship)) { priority = Priority.First });
                    patched++;
                }
                var mSmoke = AccessTools.DeclaredMethod(baseT, "EmitSmoke");
                if (mSmoke != null)
                {
                    PatchingUtilities.PatchPushPopRand(mSmoke);
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 LandingStructureBase hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreDrawGravship(Thing __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var saved = fCapturedTexture.GetValue(__instance);
            var tex = saved == null ? null : pSavedTex.GetValue(saved);
            // If no texture exists yet, skip DrawGravship so CaptureGravshipCoroutine (CreateTempMap) never runs in MP.
            return tex != null;
        }
    }

    // =========================================================================
    // Row 37b. Vanilla Gravship Expanded 2 (vanillaexpanded.gravship2)
    //          Move crew generation out of CaptureGravshipCoroutine into simulation
    //          OnImpact for both LandingStructure_StructureSet and
    //          LandingStructure_EnemyGravshipRaid (which overrides without calling base).
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship2")]
    internal class VladL2_Gravship2LandingCrew
    {
        private const string Tag = "[MPCompat - VladL2 VGE2 Crew] ";
        private static FieldInfo fPawnPositions, fShipFaction, fPawnCountRange, fRandomSeed;

        public VladL2_Gravship2LandingCrew(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_Gravship2LandingCrew);
                var setT = AccessTools.TypeByName("VanillaGravshipExpanded2.LandingStructure_StructureSet");
                var raidT = AccessTools.TypeByName("VanillaGravshipExpanded2.LandingStructure_EnemyGravshipRaid");
                var baseT = AccessTools.TypeByName("VanillaGravshipExpanded.LandingStructureBase");
                if (setT == null || baseT == null) return;

                fPawnPositions = AccessTools.Field(setT, "pawnPositions");
                fShipFaction = AccessTools.Field(setT, "shipFaction");
                fPawnCountRange = AccessTools.Field(setT, "pawnCountRange");
                fRandomSeed = AccessTools.Field(baseT, "randomSeed");

                int patched = 0;
                var sig = new[] { typeof(Map), typeof(CellRect), typeof(HashSet<Thing>) };
                var mSetOnImpact = AccessTools.DeclaredMethod(setT, "OnImpact", sig);
                if (mSetOnImpact != null)
                {
                    h.Patch(mSetOnImpact, prefix: new HarmonyMethod(me, nameof(PreOnImpactPopulateCrew)) { priority = Priority.First });
                    patched++;
                }
                var mRaidOnImpact = raidT == null ? null : AccessTools.DeclaredMethod(raidT, "OnImpact", sig);
                if (mRaidOnImpact != null && mRaidOnImpact != mSetOnImpact)
                {
                    h.Patch(mRaidOnImpact, prefix: new HarmonyMethod(me, nameof(PreOnImpactPopulateCrew)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched} OnImpact crew generation hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreOnImpactPopulateCrew(Thing __instance, Map map, CellRect cellRect)
        {
            if (!MP.IsInMultiplayer || __instance == null || map == null) return;
            var pawnPositions = fPawnPositions?.GetValue(__instance) as Dictionary<Pawn, IntVec3>;
            if (pawnPositions == null || pawnPositions.Count > 0) return;

            var faction = fShipFaction?.GetValue(__instance) as Faction;
            if (faction == null || faction.def?.pawnGroupMakers == null) return;
            var range = fPawnCountRange != null ? (IntRange)fPawnCountRange.GetValue(__instance) : IntRange.Zero;
            if (range.max <= 0) return;

            int seed = fRandomSeed != null ? (int)fRandomSeed.GetValue(__instance) : __instance.thingIDNumber;
            Rand.PushState(Gen.HashCombineInt(seed, 0x56474532));
            try
            {
                var validCells = new List<IntVec3>();
                foreach (var c in cellRect.Cells)
                {
                    if (c.InBounds(map) && c.Standable(map) && c.Roofed(map) && map.terrainGrid.TerrainAt(c) != TerrainDefOf.Space)
                        validCells.Add(c);
                }
                if (validCells.Count == 0)
                {
                    foreach (var c in cellRect.Cells)
                    {
                        if (c.InBounds(map) && c.Standable(map))
                            validCells.Add(c);
                    }
                }
                if (validCells.Count == 0) return;

                var options = new List<PawnGenOption>();
                foreach (var gm in faction.def.pawnGroupMakers)
                {
                    if (gm?.options != null)
                        options.AddRange(gm.options);
                }
                if (options.Count == 0) return;

                int count = range.RandomInRange;
                for (int i = 0; i < count; i++)
                {
                    if (!options.TryRandomElementByWeight(o => o.selectionWeight, out var opt) || opt?.kind == null)
                        break;
                    var pawn = PawnGenerator.GeneratePawn(opt.kind, faction);
                    if (pawn != null)
                        pawnPositions[pawn] = validCells.RandomElement() - cellRect.CenterCell;
                }
            }
            finally
            {
                Rand.PopState();
            }
        }
    }

    // =========================================================================
    // Row 38. Dark Ages: Beasts and Monsters (van.beasts)
    //         HediffComp_BodyGraphicChanger.GraphicFor spawns Filth and rolls Rand
    //         during rendering. Make GraphicFor pure lookup and move state transition,
    //         filth, and sound into CompPostTickInterval in MP.
    // =========================================================================
    [MpCompatFor("van.beasts")]
    internal class VladL2_DarkAgesBeastsGraphicChanger
    {
        private const string Tag = "[MPCompat - VladL2 GraphicChanger] ";
        private static Type compT;
        private static FieldInfo fGraphics, fFlipped;
        private static PropertyInfo pProps;
        private static MethodInfo mBuildGraphics, mValidValue;
        private static FieldInfo fValidSeverity, fActiveSound, fInactiveSound, fFilthOnActive, fFilthOnInactive, fFilthUsesStages;

        public VladL2_DarkAgesBeastsGraphicChanger(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_DarkAgesBeastsGraphicChanger);
                compT = AccessTools.TypeByName("GraphicChanger.HediffComp_BodyGraphicChanger");
                if (compT == null) return;

                fGraphics = AccessTools.Field(compT, "graphics");
                fFlipped = AccessTools.Field(compT, "flipped");
                pProps = AccessTools.Property(compT, "Props");
                mBuildGraphics = AccessTools.DeclaredMethod(compT, "BuildGraphics", new[] { typeof(Graphic) });
                mValidValue = AccessTools.DeclaredMethod(compT, "ValidValue", new[] { typeof(FloatRange), typeof(float) });

                var propsT = pProps?.PropertyType;
                if (propsT != null)
                {
                    fValidSeverity = AccessTools.Field(propsT, "validSeverity");
                    fActiveSound = AccessTools.Field(propsT, "activeSound");
                    fInactiveSound = AccessTools.Field(propsT, "inactiveSound");
                    fFilthOnActive = AccessTools.Field(propsT, "filthOnActive");
                    fFilthOnInactive = AccessTools.Field(propsT, "filthOnInactive");
                    fFilthUsesStages = AccessTools.Field(propsT, "filthUsesStages");
                }

                var mGraphicFor = AccessTools.DeclaredMethod(compT, "GraphicFor", new[] { typeof(Graphic) });
                var mTick = AccessTools.DeclaredMethod(compT, "CompPostTickInterval");
                int patched = 0;
                if (mGraphicFor != null && mBuildGraphics != null && mValidValue != null && fGraphics != null && pProps != null && fValidSeverity != null)
                {
                    h.Patch(mGraphicFor, prefix: new HarmonyMethod(me, nameof(PreGraphicFor)) { priority = Priority.First });
                    patched++;
                }
                if (mTick != null && fFlipped != null && mValidValue != null && pProps != null && fValidSeverity != null)
                {
                    h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(PreCompPostTickInterval)));
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 HediffComp_BodyGraphicChanger hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreGraphicFor(HediffComp __instance, Graphic original, ref Graphic __result)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var props = pProps.GetValue(__instance);
            if (props == null) return true;
            var validRange = (FloatRange)fValidSeverity.GetValue(props);
            if (!(bool)mValidValue.Invoke(null, new object[] { validRange, __instance.parent.Severity }))
            {
                __result = null;
                return false;
            }
            var list = fGraphics.GetValue(__instance) as List<Dictionary<string, Graphic>>;
            if (list.NullOrEmpty())
            {
                mBuildGraphics.Invoke(__instance, new object[] { original });
                list = fGraphics.GetValue(__instance) as List<Dictionary<string, Graphic>>;
            }
            if (list.NullOrEmpty())
            {
                __result = null;
                return false;
            }
            int idx = Mathf.Clamp(__instance.parent.CurStageIndex, 0, list.Count - 1);
            var dict = list[idx];
            if (dict == null) { __result = null; return false; }
            if (__instance.Pawn?.gender == Gender.Female && dict.TryGetValue("Female", out var fg) && fg != null)
                __result = fg;
            else if (dict.TryGetValue("Body", out var bg))
                __result = bg;
            else
                __result = null;
            return false;
        }

        private static void PreCompPostTickInterval(HediffComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __instance.parent == null) return;
            var props = pProps.GetValue(__instance);
            if (props == null) return;
            var validRange = (FloatRange)fValidSeverity.GetValue(props);
            bool active = (bool)mValidValue.Invoke(null, new object[] { validRange, __instance.parent.Severity });
            bool wasFlipped = (bool)fFlipped.GetValue(__instance);
            if (active == wasFlipped) return;

            fFlipped.SetValue(__instance, active);
            var pawn = __instance.Pawn;
            if (pawn != null && pawn.Spawned && pawn.MapHeld != null)
            {
                var snd = (active ? fActiveSound?.GetValue(props) : fInactiveSound?.GetValue(props)) as SoundDef;
                snd?.PlayOneShot(pawn);

                var filthList = (active ? fFilthOnActive?.GetValue(props) : fFilthOnInactive?.GetValue(props)) as List<ThingDefCountRangeClass>;
                if (!filthList.NullOrEmpty())
                {
                    bool usesStages = fFilthUsesStages != null && (bool)fFilthUsesStages.GetValue(props);
                    ThingDefCountRangeClass chosen = usesStages
                        ? filthList[Mathf.Clamp(__instance.parent.CurStageIndex, 0, filthList.Count - 1)]
                        : filthList.RandomElement();
                    if (chosen?.thingDef != null)
                    {
                        int cnt = chosen.countRange.RandomInRange;
                        if (active)
                        {
                            FilthMaker.TryMakeFilth(pawn.PositionHeld, pawn.MapHeld, chosen.thingDef, cnt);
                        }
                        else
                        {
                            var cells = GenAdj.CellsAdjacent8Way(pawn).Where(c => c.InBounds(pawn.MapHeld) && c.Walkable(pawn.MapHeld)).ToList();
                            if (cells.Count == 0) cells.Add(pawn.PositionHeld);
                            for (int i = 0; i < cnt; i++)
                                FilthMaker.TryMakeFilth(cells.RandomElement(), pawn.MapHeld, chosen.thingDef);
                        }
                    }
                }
                pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            }
        }
    }

    // =========================================================================
    // Row 39. Rim-Effect Renegade: Core (rimeffectrenegade.core)
    //         Building_VIInterface.get_InterfaceMat registers CompGlower in DrawAt;
    //         get_InUse mutates saved inUse/user and deregisters glower in DrawAt;
    //         static terminals dict is never cleared on load.
    // =========================================================================
    [MpCompatFor("rimeffectrenegade.core")]
    internal class VladL2_RimEffectVIInterface
    {
        private const string Tag = "[MPCompat - VladL2 VIInterface] ";
        private static FieldInfo fInUse, fCompGlower, fInterfaceMat, fUser, fPowerComp;
        private static MethodInfo mAddBlueGlower;

        public VladL2_RimEffectVIInterface(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_RimEffectVIInterface);
                var viT = AccessTools.TypeByName("RimEffect.Building_VIInterface");
                if (viT == null) return;

                fInUse = AccessTools.Field(viT, "inUse");
                fCompGlower = AccessTools.Field(viT, "compGlower");
                fInterfaceMat = AccessTools.Field(viT, "interfaceMat");
                fUser = AccessTools.Field(viT, "user");
                fPowerComp = AccessTools.Field(viT, "powerComp");
                mAddBlueGlower = AccessTools.DeclaredMethod(viT, "AddBlueGlower", Type.EmptyTypes);

                int patched = 0;
                var mSpawn = AccessTools.DeclaredMethod(viT, "SpawnSetup", new[] { typeof(Map), typeof(bool) });
                if (mSpawn != null && fInUse != null && fCompGlower != null && mAddBlueGlower != null)
                {
                    h.Patch(mSpawn, postfix: new HarmonyMethod(me, nameof(PostSpawnSetup)));
                    patched++;
                }
                var mGetMat = AccessTools.DeclaredPropertyGetter(viT, "InterfaceMat");
                if (mGetMat != null && fInterfaceMat != null)
                {
                    h.Patch(mGetMat, prefix: new HarmonyMethod(me, nameof(PreGetInterfaceMat)) { priority = Priority.First });
                    patched++;
                }
                var mGetInUse = AccessTools.DeclaredPropertyGetter(viT, "InUse");
                if (mGetInUse != null && fUser != null && fPowerComp != null)
                {
                    h.Patch(mGetInUse, prefix: new HarmonyMethod(me, nameof(PreGetInUseUi)) { priority = Priority.First });
                    patched++;
                }
                if (Wave2ResetUtil.RegisterCollectionClear("RimEffect", "RimEffect.Building_VIInterface", "terminals"))
                    patched++;

                Log.Message($"{Tag}Patched {patched}/4 Building_VIInterface hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostSpawnSetup(Building __instance, bool respawningAfterLoad)
        {
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null) return;
            if ((bool)fInUse.GetValue(__instance) && fCompGlower.GetValue(__instance) == null)
                mAddBlueGlower.Invoke(__instance, null);
        }

        private static bool PreGetInterfaceMat(Building __instance, ref Material __result)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var mat = fInterfaceMat.GetValue(__instance) as Material;
            if (mat == null)
            {
                mat = MaterialPool.MatFrom("Things/Building/Joy/VITerminal/VIInterface");
                fInterfaceMat.SetValue(__instance, mat);
            }
            __result = mat;
            return false;
        }

        private static bool PreGetInUseUi(Building __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null) return true;
            var user = fUser.GetValue(__instance) as Pawn;
            var power = fPowerComp.GetValue(__instance) as CompPowerTrader;
            __result = user != null && power != null && power.PowerOn && user.Spawned && !user.Dead && user.CurJob?.targetA.Thing == __instance;
            return false;
        }
    }

    // =========================================================================
    // Row 40 & Row 45a. MIM - WH40k Core (emitbreaker.mim.wh40k.core)
    //         Row 40: Hediff_WarpTether.get_Anchor tooltip cache + WarpAnchor.StrongestFor Faction.OfPlayer.
    //         Row 45a: CohesionUtility.Pool mutates saved pools/current when called from UI.
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    internal class VladL2_MimDrawAndCacheFixes
    {
        private const string Tag = "[MPCompat - VladL2 MIM Cache] ";
        private static MethodInfo mStrongestFor;
        private static PropertyInfo pCohesionState;
        private static MethodInfo mPoolFor, mMaxCohesion;
        private static Type tPoolState;
        private static FieldInfo fPsLeader, fPsDef, fPsCurrent, fPsLastRefill, fPsLastFight, fPsIndep;

        public VladL2_MimDrawAndCacheFixes(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_MimDrawAndCacheFixes);
                int patched = 0;

                // Row 40: WarpAnchor.StrongestFor + Hediff_WarpTether.get_Anchor
                var waT = AccessTools.TypeByName("MIM40kFactions.ChaosDaemon.WarpAnchor");
                var wtT = AccessTools.TypeByName("MIM40kFactions.ChaosDaemon.Hediff_WarpTether");
                mStrongestFor = waT == null ? null : AccessTools.DeclaredMethod(waT, "StrongestFor", new[] { typeof(Pawn) });
                if (mStrongestFor != null)
                {
                    h.Patch(mStrongestFor, transpiler: new HarmonyMethod(me, nameof(TranspileStrongestFor)));
                    patched++;
                }
                var mGetAnchor = wtT == null ? null : AccessTools.DeclaredPropertyGetter(wtT, "Anchor");
                if (mGetAnchor != null && mStrongestFor != null)
                {
                    h.Patch(mGetAnchor, prefix: new HarmonyMethod(me, nameof(PreGetAnchor)) { priority = Priority.First });
                    patched++;
                }

                // Row 45a: CohesionUtility.Pool pure read in UI
                var cohUtilT = AccessTools.TypeByName("MIM40kFactions.Cohesion.CohesionUtility");
                var cohGcT = AccessTools.TypeByName("MIM40kFactions.Cohesion.GameComponent_Cohesion");
                tPoolState = AccessTools.TypeByName("MIM40kFactions.Cohesion.CohesionPoolState");
                if (cohUtilT != null && cohGcT != null && tPoolState != null)
                {
                    pCohesionState = AccessTools.Property(cohUtilT, "State");
                    mPoolFor = AccessTools.DeclaredMethod(cohGcT, "PoolFor");
                    mMaxCohesion = AccessTools.DeclaredMethod(cohUtilT, "MaxCohesion");
                    fPsLeader = AccessTools.Field(tPoolState, "leader");
                    fPsDef = AccessTools.Field(tPoolState, "def");
                    fPsCurrent = AccessTools.Field(tPoolState, "current");
                    fPsLastRefill = AccessTools.Field(tPoolState, "lastRefillTick");
                    fPsLastFight = AccessTools.Field(tPoolState, "lastFightTick");
                    fPsIndep = AccessTools.Field(tPoolState, "independentCommand");
                    var mPool = AccessTools.DeclaredMethod(cohUtilT, "Pool");
                    if (mPool != null && pCohesionState != null && mPoolFor != null && mMaxCohesion != null &&
                        fPsLeader != null && fPsDef != null && fPsCurrent != null)
                    {
                        h.Patch(mPool, prefix: new HarmonyMethod(me, nameof(PreCohesionPoolUi)) { priority = Priority.First });
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/3 MIM draw/cache hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<CodeInstruction> TranspileStrongestFor(IEnumerable<CodeInstruction> instructions)
        {
            var mOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var mHelper = AccessTools.Method(typeof(VladL2_MimDrawAndCacheFixes), nameof(DaemonFaction));
            foreach (var ci in instructions)
            {
                if (mOfPlayer != null && ci.Calls(mOfPlayer))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return new CodeInstruction(OpCodes.Call, mHelper);
                    continue;
                }
                yield return ci;
            }
        }

        private static Faction DaemonFaction(Pawn daemon) => MP.IsInMultiplayer ? daemon?.Faction : Faction.OfPlayer;

        private static bool PreGetAnchor(Hediff __instance, ref Thing __result)
        {
            if (!MP.IsInMultiplayer || __instance?.pawn == null) return true;
            __result = mStrongestFor.Invoke(null, new object[] { __instance.pawn }) as Thing;
            return false;
        }

        private static bool PreCohesionPoolUi(Pawn leader, object def, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || leader == null || def == null) return true;
            var state = pCohesionState.GetValue(null);
            var existing = state == null ? null : mPoolFor.Invoke(state, new object[] { leader, def });
            int max = (int)mMaxCohesion.Invoke(null, new object[] { leader, def });
            var copy = Activator.CreateInstance(tPoolState);
            fPsLeader.SetValue(copy, leader);
            fPsDef.SetValue(copy, def);
            int cur = existing != null ? Math.Min((int)fPsCurrent.GetValue(existing), max) : max;
            fPsCurrent.SetValue(copy, cur);
            if (fPsLastRefill != null) fPsLastRefill.SetValue(copy, existing != null ? fPsLastRefill.GetValue(existing) : 0);
            if (fPsLastFight != null) fPsLastFight.SetValue(copy, existing != null ? fPsLastFight.GetValue(existing) : -99999);
            if (fPsIndep != null) fPsIndep.SetValue(copy, existing != null && (bool)fPsIndep.GetValue(existing));
            __result = copy;
            return false;
        }
    }

    // =========================================================================
    // Row 41. Medieval Song & Dance (tarantio85.medievalsonganddance)
    //         Building_DanceSpot & Building_BandSpot get_AudienceCells UI poisoning
    //         + joinpoint stale cache.
    // =========================================================================
    [MpCompatFor("tarantio85.medievalsonganddance")]
    internal class VladL2_MedievalSongDanceAudience
    {
        private const string Tag = "[MPCompat - VladL2 SongDance] ";
        private static FieldInfo fDanceCells, fDanceSet, fDanceTick;
        private static FieldInfo fBandCells, fBandSet, fBandTick;

        public VladL2_MedievalSongDanceAudience(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_MedievalSongDanceAudience);
                int patched = 0;

                var danceT = AccessTools.TypeByName("Dancers.Building_DanceSpot");
                if (danceT != null)
                {
                    fDanceCells = AccessTools.Field(danceT, "audienceCells");
                    fDanceSet = AccessTools.Field(danceT, "audienceSet");
                    fDanceTick = AccessTools.Field(danceT, "audienceCacheTick");
                    var mGet = AccessTools.DeclaredPropertyGetter(danceT, "AudienceCells");
                    var mExpose = AccessTools.DeclaredMethod(danceT, "ExposeData");
                    if (mGet != null && fDanceCells != null && fDanceSet != null && fDanceTick != null)
                    {
                        h.Patch(mGet, prefix: new HarmonyMethod(me, nameof(PreDanceGet)), finalizer: new HarmonyMethod(me, nameof(FinDanceGet)));
                        patched++;
                    }
                    if (mExpose != null && fDanceCells != null && fDanceSet != null && fDanceTick != null)
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(me, nameof(PostDanceExpose)));
                        patched++;
                    }
                }

                var bandT = AccessTools.TypeByName("Minstrels.Building_BandSpot");
                if (bandT != null)
                {
                    fBandCells = AccessTools.Field(bandT, "audienceCells");
                    fBandSet = AccessTools.Field(bandT, "audienceSet");
                    fBandTick = AccessTools.Field(bandT, "audienceCacheTick");
                    var mGet = AccessTools.DeclaredPropertyGetter(bandT, "AudienceCells");
                    var mExpose = AccessTools.DeclaredMethod(bandT, "ExposeData");
                    if (mGet != null && fBandCells != null && fBandSet != null && fBandTick != null)
                    {
                        h.Patch(mGet, prefix: new HarmonyMethod(me, nameof(PreBandGet)), finalizer: new HarmonyMethod(me, nameof(FinBandGet)));
                        patched++;
                    }
                    if (mExpose != null && fBandCells != null && fBandSet != null && fBandTick != null)
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(me, nameof(PostBandExpose)));
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/4 DanceSpot/BandSpot audience cache hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private struct AudienceSnap { public bool active; public object cells, set; public int tick; }

        private static void PreDanceGet(object __instance, out AudienceSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null) return;
            __state = new AudienceSnap { active = true, cells = fDanceCells.GetValue(__instance), set = fDanceSet.GetValue(__instance), tick = (int)fDanceTick.GetValue(__instance) };
        }
        private static void FinDanceGet(object __instance, AudienceSnap __state)
        {
            if (!__state.active || __instance == null) return;
            fDanceCells.SetValue(__instance, __state.cells);
            fDanceSet.SetValue(__instance, __state.set);
            fDanceTick.SetValue(__instance, __state.tick);
        }
        private static void PostDanceExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                fDanceCells.SetValue(__instance, null);
                fDanceSet.SetValue(__instance, null);
                fDanceTick.SetValue(__instance, -99999);
            }
        }

        private static void PreBandGet(object __instance, out AudienceSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null) return;
            __state = new AudienceSnap { active = true, cells = fBandCells.GetValue(__instance), set = fBandSet.GetValue(__instance), tick = (int)fBandTick.GetValue(__instance) };
        }
        private static void FinBandGet(object __instance, AudienceSnap __state)
        {
            if (!__state.active || __instance == null) return;
            fBandCells.SetValue(__instance, __state.cells);
            fBandSet.SetValue(__instance, __state.set);
            fBandTick.SetValue(__instance, __state.tick);
        }
        private static void PostBandExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                fBandCells.SetValue(__instance, null);
                fBandSet.SetValue(__instance, null);
                fBandTick.SetValue(__instance, -99999);
            }
        }
    }

    // =========================================================================
    // Row 42. Shift Change (mrbeverage.shiftchange)
    //         CompShiftStand.get_AutomaticWorkTypes UI cache poisoning + joinpoint drift.
    // =========================================================================
    [MpCompatFor("mrbeverage.shiftchange")]
    internal class VladL2_ShiftChangeAutoWork
    {
        private const string Tag = "[MPCompat - VladL2 ShiftChange] ";
        private static FieldInfo fCache, fTick, fRoomId, fRole;

        public VladL2_ShiftChangeAutoWork(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_ShiftChangeAutoWork);
                var compT = AccessTools.TypeByName("ShiftChange.CompShiftStand");
                if (compT == null) return;

                fCache = AccessTools.Field(compT, "automaticCache");
                fTick = AccessTools.Field(compT, "automaticCacheTick");
                fRoomId = AccessTools.Field(compT, "automaticCacheRoomId");
                fRole = AccessTools.Field(compT, "automaticCacheRole");
                var mGet = AccessTools.DeclaredPropertyGetter(compT, "AutomaticWorkTypes");
                var mExpose = AccessTools.DeclaredMethod(compT, "PostExposeData");
                int patched = 0;
                if (mGet != null && fCache != null && fTick != null && fRoomId != null && fRole != null)
                {
                    h.Patch(mGet, prefix: new HarmonyMethod(me, nameof(PreGet)), finalizer: new HarmonyMethod(me, nameof(FinGet)));
                    patched++;
                }
                if (mExpose != null && fCache != null && fTick != null && fRoomId != null && fRole != null)
                {
                    h.Patch(mExpose, postfix: new HarmonyMethod(me, nameof(PostExpose)));
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 CompShiftStand AutomaticWorkTypes cache hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private struct ShiftSnap { public bool active; public object cache, role; public int tick, roomId; }

        private static void PreGet(object __instance, out ShiftSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null) return;
            __state = new ShiftSnap
            {
                active = true,
                cache = fCache.GetValue(__instance),
                tick = (int)fTick.GetValue(__instance),
                roomId = (int)fRoomId.GetValue(__instance),
                role = fRole.GetValue(__instance),
            };
        }

        private static void FinGet(object __instance, ShiftSnap __state)
        {
            if (!__state.active || __instance == null) return;
            fCache.SetValue(__instance, __state.cache);
            fTick.SetValue(__instance, __state.tick);
            fRoomId.SetValue(__instance, __state.roomId);
            fRole.SetValue(__instance, __state.role);
        }

        private static void PostExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                fCache.SetValue(__instance, null);
                fTick.SetValue(__instance, -1);
                fRoomId.SetValue(__instance, -1);
                fRole.SetValue(__instance, null);
            }
        }
    }

    // =========================================================================
    // Row 43. Dryads & Gauranlen Trees Reworked (redmattis.dryads)
    //         CompNewTreeConnection.GetGauLevel UI cache poisoning + joinpoint drift
    //         + Faction.OfPlayer multifaction filter on mechanoids.
    // =========================================================================
    [MpCompatFor("redmattis.dryads")]
    internal class VladL2_DryadsGauLevel
    {
        private const string Tag = "[MPCompat - VladL2 Dryads] ";
        private static Type compT;
        private static FieldInfo fGaunCache, fCurrentTier, fAnimusStones;
        [ThreadStatic] private static Faction activeTreeFaction;

        public VladL2_DryadsGauLevel(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_DryadsGauLevel);
                compT = AccessTools.TypeByName("Dryad.CompNewTreeConnection");
                if (compT == null) return;

                fGaunCache = AccessTools.Field(compT, "gaunLevelCached");
                fCurrentTier = AccessTools.Field(compT, "currentTier");
                fAnimusStones = AccessTools.Field(compT, "animusStones");
                var mGet = AccessTools.DeclaredMethod(compT, "GetGauLevel");
                int patched = 0;
                if (mGet != null && fGaunCache != null && fCurrentTier != null && fAnimusStones != null)
                {
                    h.Patch(mGet, prefix: new HarmonyMethod(me, nameof(PreGetGau)), finalizer: new HarmonyMethod(me, nameof(FinGetGau)));
                    patched++;
                    // Transpile only nested lambdas inside CompNewTreeConnection that compare Faction.OfPlayer
                    // (GetGauLevel itself has no direct Faction.OfPlayer call; only its LINQ lambda does).
                    foreach (var nt in compT.GetNestedTypes(AccessTools.all))
                    {
                        foreach (var nm in nt.GetMethods(AccessTools.allDeclared))
                        {
                            if (nm.Name.Contains("GetGauLevel"))
                            {
                                h.Patch(nm, transpiler: new HarmonyMethod(me, nameof(TranspileTreeFaction)));
                                patched++;
                            }
                        }
                    }
                }
                var mExpose = AccessTools.Method(compT, "PostExposeData");
                if (mExpose != null && fGaunCache != null)
                {
                    h.Patch(mExpose, postfix: new HarmonyMethod(me, nameof(PostExpose)));
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched} CompNewTreeConnection hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private struct GauSnap { public bool uiActive; public object gaunCache, curTier; public int stones; public Faction prevFaction; }

        private static void PreGetGau(CompTreeConnection __instance, out GauSnap __state)
        {
            __state = new GauSnap { prevFaction = activeTreeFaction };
            if (!MP.IsInMultiplayer || __instance == null) return;
            activeTreeFaction = __instance.ConnectedPawn?.Faction ?? __instance.parent?.Faction ?? Faction.OfPlayer;
            if (!MP.InInterface) return;
            __state.uiActive = true;
            __state.gaunCache = fGaunCache.GetValue(__instance);
            __state.curTier = fCurrentTier.GetValue(__instance);
            __state.stones = (int)fAnimusStones.GetValue(__instance);
        }

        private static void FinGetGau(CompTreeConnection __instance, GauSnap __state)
        {
            activeTreeFaction = __state.prevFaction;
            if (!__state.uiActive || __instance == null) return;
            fGaunCache.SetValue(__instance, __state.gaunCache);
            fCurrentTier.SetValue(__instance, __state.curTier);
            fAnimusStones.SetValue(__instance, __state.stones);
        }

        private static void PostExpose(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || !compT.IsInstanceOfType(__instance)) return;
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.PostLoadInit)
                fGaunCache.SetValue(__instance, Activator.CreateInstance(fGaunCache.FieldType));
        }

        private static IEnumerable<CodeInstruction> TranspileTreeFaction(IEnumerable<CodeInstruction> instructions)
        {
            var mOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var mHelper = AccessTools.Method(typeof(VladL2_DryadsGauLevel), nameof(GetEffectiveTreeFaction));
            foreach (var ci in instructions)
            {
                if (mOfPlayer != null && ci.Calls(mOfPlayer))
                {
                    yield return new CodeInstruction(OpCodes.Call, mHelper).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    continue;
                }
                yield return ci;
            }
        }

        private static Faction GetEffectiveTreeFaction() =>
            (MP.IsInMultiplayer && activeTreeFaction != null) ? activeTreeFaction : Faction.OfPlayer;
    }

    // =========================================================================
    // Row 44. Big and Small (redmattis.betterprerequisites)
    //         SoulEnergyTracker.Resource(Pawn) calls GetOrAddHediff when drawing
    //         a soul-cost ability gizmo. Pure read in MP.InInterface + null-safe GizmoDisabled.
    // =========================================================================
    [MpCompatFor("redmattis.betterprerequisites")]
    internal class VladL2_BigAndSmallSoulEnergy
    {
        private const string Tag = "[MPCompat - VladL2 BigAndSmall Soul] ";
        private static FieldInfo fSoulPowerHediff;
        private static Type tSoulResourceHediff;

        public VladL2_BigAndSmallSoulEnergy(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_BigAndSmallSoulEnergy);
                var trackerT = AccessTools.TypeByName("BigAndSmall.SoulEnergyTracker");
                var compT = AccessTools.TypeByName("BigAndSmall.CompAbilityEffect_SoulEnergyCost");
                var defsT = AccessTools.TypeByName("BigAndSmall.BSDefs");
                tSoulResourceHediff = AccessTools.TypeByName("BigAndSmall.SoulResourceHediff");
                fSoulPowerHediff = defsT == null ? null : AccessTools.Field(defsT, "BS_SoulPowerHediff");

                int patched = 0;
                var mRes = trackerT == null ? null : AccessTools.DeclaredMethod(trackerT, "Resource", new[] { typeof(Pawn) });
                if (mRes != null && fSoulPowerHediff != null && tSoulResourceHediff != null)
                {
                    h.Patch(mRes, prefix: new HarmonyMethod(me, nameof(PreResourceUi)) { priority = Priority.First });
                    patched++;
                }
                var mGizDis = compT == null ? null : AccessTools.DeclaredMethod(compT, "GizmoDisabled");
                if (mGizDis != null && fSoulPowerHediff != null)
                {
                    h.Patch(mGizDis, prefix: new HarmonyMethod(me, nameof(PreGizmoDisabledUi)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 SoulEnergyTracker hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreResourceUi(Pawn pawn, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            var hd = fSoulPowerHediff.GetValue(null) as HediffDef;
            var found = (pawn?.health?.hediffSet != null && hd != null) ? pawn.health.hediffSet.GetFirstHediffOfDef(hd) : null;
            __result = (found != null && tSoulResourceHediff.IsInstanceOfType(found)) ? found : null;
            return false;
        }

        private static bool PreGizmoDisabledUi(AbilityComp __instance, out string reason, ref bool __result)
        {
            reason = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance?.parent?.pawn == null) return true;
            var hd = fSoulPowerHediff.GetValue(null) as HediffDef;
            if (hd != null && __instance.parent.pawn.health?.hediffSet?.GetFirstHediffOfDef(hd) == null)
            {
                reason = "BS_NotEnoughSoulEnergy".Translate();
                __result = true;
                return false;
            }
            return true;
        }
    }

    // =========================================================================
    // Row 45b. Alpha Memes (sarg.alphamemes)
    //          FuneralThingExtended & DreadnoughtCorpseStillValid 300/600-tick cache.
    // =========================================================================
    [MpCompatFor("sarg.alphamemes")]
    internal class VladL2_AlphaMemesFuneralCache
    {
        private const string Tag = "[MPCompat - VladL2 AlphaMemes] ";
        private static FieldInfo fCheckTick1, fCheckTick2;

        public VladL2_AlphaMemesFuneralCache(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_AlphaMemesFuneralCache);
                int patched = 0;

                var t1 = AccessTools.TypeByName("AlphaMemes.RitualObligationTargetWorker_FuneralThingExtended");
                if (t1 != null)
                {
                    fCheckTick1 = AccessTools.Field(t1, "checkTick");
                    var m1 = AccessTools.DeclaredMethod(t1, "CanUseTargetInternal");
                    if (m1 != null && fCheckTick1 != null)
                    {
                        h.Patch(m1, prefix: new HarmonyMethod(me, nameof(PreFuneral1)));
                        patched++;
                    }
                }
                var t2 = AccessTools.TypeByName("AlphaMemes.RitualObligationTarget_DreadnoughtCorpseStillValid");
                if (t2 != null)
                {
                    fCheckTick2 = AccessTools.Field(t2, "checkTick");
                    var m2 = AccessTools.DeclaredMethod(t2, "CanUseTarget");
                    if (m2 != null && fCheckTick2 != null)
                    {
                        h.Patch(m2, prefix: new HarmonyMethod(me, nameof(PreFuneral2)));
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/2 funeral target cache hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreFuneral1(object __instance) { if (MP.IsInMultiplayer && __instance != null) fCheckTick1.SetValue(__instance, -1); }
        private static void PreFuneral2(object __instance) { if (MP.IsInMultiplayer && __instance != null) fCheckTick2.SetValue(__instance, -1); }
    }

    // =========================================================================
    // Row 45c. Aquariums! (nightmare.aquariums)
    //          TankNetNutritionManager.GetCachedPotentialWorkThings has an inverted
    //          timestamp comparison; right-clicking slides lastCachedTick on PC1 only.
    // =========================================================================
    [MpCompatFor("nightmare.aquariums")]
    internal class VladL2_AquariumsNutritionCache
    {
        private const string Tag = "[MPCompat - VladL2 Aquariums] ";
        private static MethodInfo mGetPotential;

        public VladL2_AquariumsNutritionCache(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Aquariums.TankNetNutritionManager");
                if (t == null) return;
                mGetPotential = AccessTools.DeclaredMethod(t, "GetPotentialWorkThings");
                var mCached = AccessTools.DeclaredMethod(t, "GetCachedPotentialWorkThings");
                if (mCached != null && mGetPotential != null)
                {
                    MpCompat.harmony.Patch(mCached, prefix: new HarmonyMethod(typeof(VladL2_AquariumsNutritionCache), nameof(PreGetCached)) { priority = Priority.First });
                    Log.Message($"{Tag}Patched TankNetNutritionManager.GetCachedPotentialWorkThings live bypass.");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreGetCached(object __instance, ref IEnumerable<Thing> __result)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var raw = mGetPotential.Invoke(__instance, null) as IEnumerable<Thing>;
            __result = raw != null ? raw.ToList() : new List<Thing>();
            return false;
        }
    }

    // =========================================================================
    // Row 45d. VFE - Factory (vanillaexpanded.vfefactory)
    //          Building_Conveyor.DrawAt catch block drops/destroys items and resets
    //          conveyor state from DrawAt. Keep rendering safe without sim writes in MP.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vfefactory")]
    internal class VladL2_VfeFactoryConveyorDraw
    {
        private const string Tag = "[MPCompat - VladL2 VFE Factory] ";
        private static FieldInfo fCachedYOffset, fIsDrawnDyn, fIsSingleDir, fInnerContainer, fItemProgress, fLastCachedProgress, fCachedItemDrawPos;
        private static PropertyInfo pShowItems;
        private static MethodInfo mCalcItemPos;

        public VladL2_VfeFactoryConveyorDraw(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VanillaFurnitureExpandedFactory.Building_Conveyor");
                if (t == null) return;
                fCachedYOffset = AccessTools.Field(t, "cachedYOffset");
                fIsDrawnDyn = AccessTools.Field(t, "isDrawnDynamically");
                fIsSingleDir = AccessTools.Field(t, "cachedIsSingleDirectional");
                fInnerContainer = AccessTools.Field(t, "innerContainer");
                fItemProgress = AccessTools.Field(t, "itemProgress");
                fLastCachedProgress = AccessTools.Field(t, "lastCachedProgress");
                fCachedItemDrawPos = AccessTools.Field(t, "cachedItemDrawPos");
                pShowItems = AccessTools.Property(t, "ShowItems");
                mCalcItemPos = AccessTools.DeclaredMethod(t, "CalculateItemPosition", Type.EmptyTypes);
                var mDrawAt = AccessTools.DeclaredMethod(t, "DrawAt", new[] { typeof(Vector3), typeof(bool) });

                if (mDrawAt != null && fCachedYOffset != null && fIsDrawnDyn != null && fIsSingleDir != null &&
                    fInnerContainer != null && fItemProgress != null && fLastCachedProgress != null &&
                    fCachedItemDrawPos != null && pShowItems != null && mCalcItemPos != null)
                {
                    MpCompat.harmony.Patch(mDrawAt, prefix: new HarmonyMethod(typeof(VladL2_VfeFactoryConveyorDraw), nameof(PreDrawAt)) { priority = Priority.First });
                    Log.Message($"{Tag}Patched Building_Conveyor.DrawAt MP-safe catch.");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreDrawAt(Building __instance, Vector3 drawLoc, bool flip)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            float y = drawLoc.y + 1f;
            drawLoc.y += (float)fCachedYOffset.GetValue(__instance);
            if ((bool)fIsDrawnDyn.GetValue(__instance))
            {
                if ((bool)fIsSingleDir.GetValue(__instance))
                    __instance.Graphic.Draw(drawLoc, Rot4.North, __instance);
                else
                    __instance.Graphic.Draw(drawLoc, flip ? __instance.Rotation.Opposite : __instance.Rotation, __instance);
            }
            if (!(bool)pShowItems.GetValue(__instance)) return false;
            var owner = fInnerContainer.GetValue(__instance) as ThingOwner<Thing>;
            if (owner == null || owner.Count <= 0) return false;

            float prog = (float)fItemProgress.GetValue(__instance);
            float last = (float)fLastCachedProgress.GetValue(__instance);
            Vector3 itemPos = (Vector3)fCachedItemDrawPos.GetValue(__instance);
            if (prog != last)
            {
                itemPos = (Vector3)mCalcItemPos.Invoke(__instance, null);
                fLastCachedProgress.SetValue(__instance, prog);
            }
            itemPos.y = y;
            fCachedItemDrawPos.SetValue(__instance, itemPos);

            var list = owner.InnerListForReading;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                try
                {
                    list[i]?.DynamicDrawPhaseAt(DrawPhase.Draw, itemPos);
                }
                catch (Exception ex)
                {
                    Log.ErrorOnce($"{Tag}Error drawing conveyor item {list[i]}: {ex.Message}", (__instance.thingIDNumber ^ 0x56464546));
                }
            }
            return false;
        }
    }

    // =========================================================================
    // Rows 47 & 48. Vehicle Framework (smashphil.vehicleframework)
    //               Shift+right-click waypoint queue (VehiclePathFollower.TryOrderMoveTo),
    //               right-click on vehicle's own cell (rotate + EndCurrentJob), and
    //               non-Shift drag-orient endRot. Single sync on PawnGotoAction fixes all 3.
    // =========================================================================
    [MpCompatFor("smashphil.vehicleframework")]
    internal class VladL2_VehicleFrameworkGoto
    {
        private const string Tag = "[MPCompat - VladL2 VehicleGoto] ";
        private static MethodInfo mPawnGotoAction;
        private static MethodInfo mVmfTryGetTargetMap, mVmfSetTargetMap, mVmfRemoveTargetInfo;
        private static Type tRot8;
        private static PropertyInfo pRot8AsByte;
        private static ConstructorInfo cRot8Byte;

        public VladL2_VehicleFrameworkGoto(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_VehicleFrameworkGoto);
                var orderT = AccessTools.TypeByName("Vehicles.FloatMenuOptionProvider_OrderVehicle");
                tRot8 = AccessTools.TypeByName("SmashTools.Rot8");
                if (orderT == null || tRot8 == null) return;

                // Optional VehicleMapFramework cross-map TargetMap propagation (V4 P0-2)
                var vmfUtilT = AccessTools.TypeByName("VehicleMapFramework.TargetMapUtility");
                if (vmfUtilT != null)
                {
                    mVmfTryGetTargetMap = AccessTools.Method(vmfUtilT, "TryGetTargetMap", new[] { typeof(Thing), typeof(Map).MakeByRefType() });
                    mVmfSetTargetMap = AccessTools.Method(vmfUtilT, "set_TargetMap", new[] { typeof(Thing), typeof(Map) });
                    mVmfRemoveTargetInfo = AccessTools.Method(vmfUtilT, "RemoveTargetInfo", new[] { typeof(Thing) });
                }

                mPawnGotoAction = AccessTools.DeclaredMethod(orderT, "PawnGotoAction");
                pRot8AsByte = AccessTools.Property(tRot8, "AsByte");
                cRot8Byte = AccessTools.DeclaredConstructor(tRot8, new[] { typeof(byte) });
                if (mPawnGotoAction != null && pRot8AsByte != null && cRot8Byte != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncVehicleGoto))
                        .SetContext(SyncContext.QueueOrder_Down);
                    h.Patch(mPawnGotoAction, prefix: new HarmonyMethod(me, nameof(PrePawnGotoAction)) { priority = Priority.First });
                    Log.Message($"{Tag}Patched FloatMenuOptionProvider_OrderVehicle.PawnGotoAction (Rows 47 & 48, vmfCrossMap={mVmfTryGetTargetMap != null}).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PrePawnGotoAction(IntVec3 clickCell, Pawn vehicle, IntVec3 gotoLoc, object rot)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (vehicle == null || !vehicle.Spawned || vehicle.Destroyed || vehicle.Map == null || rot == null) return false;
            byte rotByte = (byte)pRot8AsByte.GetValue(rot);
            Map vmfTargetMap = null;
            if (mVmfTryGetTargetMap != null)
            {
                var args = new object[] { (Thing)vehicle, null };
                if ((bool)mVmfTryGetTargetMap.Invoke(null, args))
                    vmfTargetMap = args[1] as Map;
            }
            SyncVehicleGoto(clickCell, vehicle, gotoLoc, rotByte, vmfTargetMap);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVehicleGoto(IntVec3 clickCell, Pawn vehicle, IntVec3 gotoLoc, byte rotByte, Map vmfTargetMap)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Destroyed || vehicle.Map == null) return;
            var rot8 = cRot8Byte.Invoke(new object[] { rotByte });
            bool setVmf = vmfTargetMap != null && mVmfSetTargetMap != null;
            if (setVmf) mVmfSetTargetMap.Invoke(null, new object[] { (Thing)vehicle, vmfTargetMap });
            try
            {
                mPawnGotoAction.Invoke(null, new object[] { clickCell, vehicle, gotoLoc, rot8 });
            }
            finally
            {
                if (setVmf && mVmfRemoveTargetInfo != null)
                    mVmfRemoveTargetInfo.Invoke(null, new object[] { (Thing)vehicle });
            }
        }
    }

    // =========================================================================
    // Rows 49, 50, 51, 52, 53. Sling Framework (yaroslav.slingframework)
    //   Row 49: SlingTargeting.Depart
    //   Row 50: SlingRouteWindow.FromCaravan -> GetOrMakeAerialVehicle + OrderFlyToTiles
    //   Row 51: SlingTrading.Open + MultiplayerWorldComp.RemoveTradeSession -> FinishTrading
    //   Row 52: SlingSkyfaller.InterruptApproach (replaces misplaced Divert hook)
    //   Row 53: SlingSkyfaller.ChoosePositions & OpenRoute callbacks
    // =========================================================================
    [MpCompatFor("yaroslav.slingframework")]
    internal class VladL2_SlingFrameworkFull
    {
        private const string Tag = "[MPCompat - VladL2 Sling] ";

        private static Type tSlingTargeting, tSlingRouteWin, tSlingTrading, tSlingSkyfaller, tSlingArrival, tCompSling, tSlingLandingSite;
        private static Type tSlingRules, tFlightBudget, tCapacityPatch, tSlingMath, tAerialHelper, tFlightNode, tVehicleCaravan;
        private static MethodInfo mDepart, mSlingCanLift, mBudgetFailure, mBudgetEvaluate, mGrossCap, mContentsMass, mMathFits;
        private static MethodInfo mGetOrMakeAerial, mOrderFlyToTiles, mTradingOpen, mFinishTrading;
        private static MethodInfo mSfConfigDep, mSfConfigArr, mSfConfigCross, mSfDivert, mSfLeaveWithCargo, mSfFlyThroughRot, mSfOpenRoute;
        private static MethodInfo mAttach, mPlace, mMarkEmpty, mRememberDelivery, mCarrierOnly, mPositions6;
        private static PropertyInfo pCompLauncher, pSfCargo, pSfSling, pSfNeedsChoice, pSfCanInterrupt, pSlingLoad, pSlingLoadMass, pSlingProfile, pTrade;
        private static PropertyInfo pCaravanDismounted, pArrivalTile, pEventRegistry;
        private static FieldInfo fArrDest, fArrTrade, fArrDropOnly, fArrEmptyFlight, fArrDrop, fArrLand, fArrDropRot, fArrLandRot;
        private static FieldInfo fSfVehicle, fSfWaiting, fSfFlyAfterDrop, fSfOrder, fSfPromptOnward, fSfCargoPlaced, fSfEmptyArrival, fSfDiverting;
        private static FieldInfo fSfPhase, fSfElapsed, fSfDrop, fSfDropRot, fSfLand, fSfLandRot, fSfSourceRot, fSfPlacedCargo;
        private static FieldInfo fLauncherInFlight, fProfileMaxMass;
        private static ConstructorInfo cSlingArrival, cRouteWinCaravan, cRouteWinSkyfaller, cFlightNode;

        private static readonly Queue<Action> slingPendingUi = new();
        private static PropertyInfo pAllPawnsAboard;

        public VladL2_SlingFrameworkFull(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_SlingFrameworkFull);
                int patched = 0;

                tSlingTargeting = AccessTools.TypeByName("CherokeeSling.SlingTargeting");
                tSlingRouteWin = AccessTools.TypeByName("CherokeeSling.SlingRouteWindow");
                tSlingTrading = AccessTools.TypeByName("CherokeeSling.SlingTrading");
                tSlingSkyfaller = AccessTools.TypeByName("CherokeeSling.SlingSkyfaller");
                tSlingArrival = AccessTools.TypeByName("CherokeeSling.SlingArrival");
                tCompSling = AccessTools.TypeByName("CherokeeSling.CompSling");
                tSlingLandingSite = AccessTools.TypeByName("CherokeeSling.SlingLandingSite");
                tSlingRules = AccessTools.TypeByName("CherokeeSling.SlingRules");
                tFlightBudget = AccessTools.TypeByName("CherokeeSling.FlightBudget");
                tCapacityPatch = AccessTools.TypeByName("CherokeeSling.CapacityPatch");
                tSlingMath = AccessTools.TypeByName("CherokeeSling.SlingMath");
                tAerialHelper = AccessTools.TypeByName("Vehicles.World.AerialVehicleLaunchHelper");
                tFlightNode = AccessTools.TypeByName("Vehicles.World.FlightNode");
                tVehicleCaravan = AccessTools.TypeByName("Vehicles.World.VehicleCaravan");

                if (tSlingArrival == null || tCompSling == null || tSlingSkyfaller == null) return;

                var tVehiclePawn = AccessTools.TypeByName("Vehicles.VehiclePawn");
                pCompLauncher = tVehiclePawn == null ? null : AccessTools.Property(tVehiclePawn, "CompVehicleLauncher");
                pEventRegistry = tVehiclePawn == null ? null : AccessTools.Property(tVehiclePawn, "EventRegistry");
                fLauncherInFlight = pCompLauncher == null ? null : AccessTools.Field(pCompLauncher.PropertyType, "inFlight");

                pArrivalTile = AccessTools.Property(tSlingArrival, "Tile");
                fArrDest = AccessTools.Field(tSlingArrival, "destination");
                fArrTrade = AccessTools.Field(tSlingArrival, "trade");
                fArrDropOnly = AccessTools.Field(tSlingArrival, "dropOnly");
                fArrEmptyFlight = AccessTools.Field(tSlingArrival, "emptyFlight");
                fArrDrop = AccessTools.Field(tSlingArrival, "drop");
                fArrLand = AccessTools.Field(tSlingArrival, "land");
                fArrDropRot = AccessTools.Field(tSlingArrival, "dropRot");
                fArrLandRot = AccessTools.Field(tSlingArrival, "landRot");
                mMarkEmpty = AccessTools.DeclaredMethod(tSlingArrival, "MarkEmpty");
                cSlingArrival = tSlingArrival.GetConstructors(AccessTools.all).FirstOrDefault(c => c.GetParameters().Length == 4);

                pSlingLoad = AccessTools.Property(tCompSling, "Load");
                pSlingLoadMass = AccessTools.Property(tCompSling, "LoadMass");
                pSlingProfile = AccessTools.Property(tCompSling, "Profile");
                fProfileMaxMass = pSlingProfile == null ? null : AccessTools.Field(pSlingProfile.PropertyType, "maxSlingMass");
                pTrade = AccessTools.Property(tCompSling, "trade") ?? null;
                mAttach = AccessTools.DeclaredMethod(tCompSling, "Attach");
                mPlace = AccessTools.DeclaredMethod(tCompSling, "Place");
                mFinishTrading = AccessTools.DeclaredMethod(tCompSling, "FinishTrading");

                fSfVehicle = AccessTools.Field(tSlingSkyfaller, "vehicle");
                fSfWaiting = AccessTools.Field(tSlingSkyfaller, "waiting");
                fSfFlyAfterDrop = AccessTools.Field(tSlingSkyfaller, "flyAfterDrop");
                fSfOrder = AccessTools.Field(tSlingSkyfaller, "order");
                fSfPromptOnward = AccessTools.Field(tSlingSkyfaller, "promptOnward");
                fSfCargoPlaced = AccessTools.Field(tSlingSkyfaller, "cargoPlaced");
                fSfEmptyArrival = AccessTools.Field(tSlingSkyfaller, "emptyArrival");
                fSfDiverting = AccessTools.Field(tSlingSkyfaller, "diverting");
                fSfPhase = AccessTools.Field(tSlingSkyfaller, "phase");
                fSfElapsed = AccessTools.Field(tSlingSkyfaller, "elapsed");
                fSfDrop = AccessTools.Field(tSlingSkyfaller, "drop");
                fSfDropRot = AccessTools.Field(tSlingSkyfaller, "dropRot");
                fSfLand = AccessTools.Field(tSlingSkyfaller, "land");
                fSfLandRot = AccessTools.Field(tSlingSkyfaller, "landRot");
                fSfSourceRot = AccessTools.Field(tSlingSkyfaller, "sourceRot");
                fSfPlacedCargo = AccessTools.Field(tSlingSkyfaller, "placedCargo");
                pSfCargo = AccessTools.Property(tSlingSkyfaller, "Cargo");
                pSfSling = AccessTools.Property(tSlingSkyfaller, "Sling");
                pSfNeedsChoice = AccessTools.Property(tSlingSkyfaller, "NeedsLandingChoice");
                pSfCanInterrupt = AccessTools.Property(tSlingSkyfaller, "CanInterruptApproach");
                mSfConfigDep = AccessTools.DeclaredMethod(tSlingSkyfaller, "ConfigureDeparture");
                mSfConfigArr = AccessTools.DeclaredMethod(tSlingSkyfaller, "ConfigureArrival");
                mSfConfigCross = AccessTools.DeclaredMethod(tSlingSkyfaller, "ConfigureCrossing");
                mSfDivert = AccessTools.DeclaredMethod(tSlingSkyfaller, "Divert");
                mSfLeaveWithCargo = AccessTools.DeclaredMethod(tSlingSkyfaller, "LeaveWithCargo");
                mSfFlyThroughRot = AccessTools.DeclaredMethod(tSlingSkyfaller, "FlyThroughRotation");
                mSfOpenRoute = AccessTools.DeclaredMethod(tSlingSkyfaller, "OpenRoute");

                mSlingCanLift = tSlingRules == null ? null : AccessTools.DeclaredMethod(tSlingRules, "CanLift");
                mBudgetFailure = tFlightBudget == null ? null : AccessTools.DeclaredMethod(tFlightBudget, "Failure");
                mBudgetEvaluate = tFlightBudget == null ? null : AccessTools.DeclaredMethod(tFlightBudget, "Evaluate");
                mGrossCap = tCapacityPatch == null ? null : AccessTools.DeclaredMethod(tCapacityPatch, "GrossCapacity");
                mContentsMass = tSlingRules == null ? null : AccessTools.DeclaredMethod(tSlingRules, "ContentsMass");
                mMathFits = tSlingMath == null ? null : AccessTools.DeclaredMethod(tSlingMath, "Fits");
                mGetOrMakeAerial = tAerialHelper == null ? null : AccessTools.DeclaredMethod(tAerialHelper, "GetOrMakeAerialVehicle");
                var tAerialInFlight = AccessTools.TypeByName("Vehicles.World.AerialVehicleInFlight");
                mOrderFlyToTiles = tAerialInFlight == null ? null : AccessTools.DeclaredMethod(tAerialInFlight, "OrderFlyToTiles");
                cFlightNode = tFlightNode == null ? null : AccessTools.DeclaredConstructor(tFlightNode, new[] { typeof(PlanetTile) });
                pCaravanDismounted = tVehicleCaravan == null ? null : AccessTools.Property(tVehicleCaravan, "DismountedPawnsListForReading");
                mRememberDelivery = tSlingLandingSite == null ? null : AccessTools.DeclaredMethod(tSlingLandingSite, "RememberDelivery");

                // Row 49: SlingTargeting.Depart
                if (tSlingTargeting != null)
                {
                    mDepart = AccessTools.DeclaredMethod(tSlingTargeting, "Depart");
                    mCarrierOnly = AccessTools.DeclaredMethod(tSlingTargeting, "CarrierOnly");
                    mPositions6 = tSlingTargeting.GetMethods(AccessTools.allDeclared).FirstOrDefault(m => m.Name == "Positions" && m.GetParameters().Length == 6);
                    if (mDepart != null && cSlingArrival != null && pArrivalTile != null)
                    {
                        // Pack IntVec3/Rot4/flags cleanly so <= 9 params (Harmony MethodInvoker limit)
                        MP.RegisterSyncMethod(me, nameof(SyncSlingDepart));
                        h.Patch(mDepart, prefix: new HarmonyMethod(me, nameof(PreDepart)) { priority = Priority.First });
                        patched++;
                    }
                }

                // Row 50: SlingRouteWindow.FromCaravan
                if (tSlingRouteWin != null && mGetOrMakeAerial != null && mOrderFlyToTiles != null && cFlightNode != null && cSlingArrival != null)
                {
                    foreach (var c in tSlingRouteWin.GetConstructors(AccessTools.all))
                    {
                        var ps = c.GetParameters();
                        if (ps.Length == 4) cRouteWinCaravan = c;
                        else if (ps.Length == 7) cRouteWinSkyfaller = c;
                    }
                    var mFromCaravan = AccessTools.DeclaredMethod(tSlingRouteWin, "FromCaravan");
                    if (mFromCaravan != null && cRouteWinCaravan != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCaravanSlingLaunch)).CancelIfAnyArgNull();
                        h.Patch(mFromCaravan, prefix: new HarmonyMethod(me, nameof(PreFromCaravan)) { priority = Priority.First });
                        patched++;
                    }
                }

                // Row 51: SlingTrading.Open + MultiplayerWorldComp.RemoveTradeSession -> FinishTrading
                if (tSlingTrading != null && mFinishTrading != null)
                {
                    mTradingOpen = AccessTools.DeclaredMethod(tSlingTrading, "Open");
                    if (mTradingOpen != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSlingTradeOpen)).CancelIfAnyArgNull();
                        h.Patch(mTradingOpen, prefix: new HarmonyMethod(me, nameof(PreTradingOpen)) { priority = Priority.First });
                        patched++;
                    }
                    var mRemoveTrade = AccessTools.DeclaredMethod("Multiplayer.Client.MultiplayerWorldComp:RemoveTradeSession");
                    if (mRemoveTrade != null)
                    {
                        h.Patch(mRemoveTrade, postfix: new HarmonyMethod(me, nameof(PostRemoveTradeSession)));
                        patched++;
                    }
                }

                // Row 52: SlingSkyfaller.InterruptApproach
                var mInterrupt = AccessTools.DeclaredMethod(tSlingSkyfaller, "InterruptApproach");
                if (mInterrupt != null && pSfCanInterrupt != null && mSfDivert != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncInterruptApproach)).CancelIfAnyArgNull();
                    h.Patch(mInterrupt, prefix: new HarmonyMethod(me, nameof(PreInterruptApproach)) { priority = Priority.First });
                    h.Patch(AccessTools.Method(typeof(UIRoot), nameof(UIRoot.UIRootUpdate)), postfix: new HarmonyMethod(me, nameof(PostSlingUiDrain)));
                    patched++;
                }

                // Row 53: SlingSkyfaller.ChoosePositions & OpenRoute
                var mChoosePos = AccessTools.DeclaredMethod(tSlingSkyfaller, "ChoosePositions");
                if (mChoosePos != null && mSfOpenRoute != null && cRouteWinSkyfaller != null && mCarrierOnly != null && mPositions6 != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncChooseCarrierOnly)).CancelIfAnyArgNull();
                    MP.RegisterSyncMethod(me, nameof(SyncChooseDropAndLand)).CancelIfAnyArgNull();
                    MP.RegisterSyncMethod(me, nameof(SyncOpenRouteConfirm)).CancelIfAnyArgNull();
                    MP.RegisterSyncMethod(me, nameof(SyncClearPromptOnward)).CancelIfAnyArgNull();
                    h.Patch(mChoosePos, prefix: new HarmonyMethod(me, nameof(PreChoosePositions)) { priority = Priority.First });
                    h.Patch(mSfOpenRoute, prefix: new HarmonyMethod(me, nameof(PreOpenRoute)) { priority = Priority.First });
                    patched += 2;
                }

                Log.Message($"{Tag}Patched {patched} Sling Framework hooks (Rows 49–53).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        // --- Row 49: SlingTargeting.Depart ---
        private static bool PreDepart(Pawn carrier, Thing payload, object order)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || carrier == null || order == null) return true;
            var tile = (PlanetTile)pArrivalTile.GetValue(order);
            var dest = fArrDest?.GetValue(order) as MapParent;
            int flags = ((fArrTrade != null && (bool)fArrTrade.GetValue(order)) ? 1 : 0)
                      | ((fArrDropOnly != null && (bool)fArrDropOnly.GetValue(order)) ? 2 : 0)
                      | ((fArrEmptyFlight != null && (bool)fArrEmptyFlight.GetValue(order)) ? 4 : 0);
            var drop = fArrDrop != null ? (IntVec3)fArrDrop.GetValue(order) : IntVec3.Invalid;
            var land = fArrLand != null ? (IntVec3)fArrLand.GetValue(order) : IntVec3.Invalid;
            byte dropRot = fArrDropRot != null ? ((Rot4)fArrDropRot.GetValue(order)).AsByte : (byte)0;
            byte landRot = fArrLandRot != null ? ((Rot4)fArrLandRot.GetValue(order)).AsByte : (byte)0;
            int rotsAndFlags = (flags << 16) | (dropRot << 8) | landRot;
            // <= 9 params (7 total)
            SyncSlingDepart(carrier, payload, tile, dest, drop, land, rotsAndFlags);
            if (carrier.Spawned && carrier.Map != null)
            {
                Current.Game.CurrentMap = carrier.Map;
                CameraJumper.TryHideWorld();
                Find.Selector?.ClearSelection();
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSlingDepart(Pawn carrier, Thing payload, PlanetTile tile, MapParent dest, IntVec3 drop, IntVec3 land, int rotsAndFlags)
        {
            if (carrier == null || carrier.Destroyed || !carrier.Spawned || carrier.Map == null || payload == null || payload.Destroyed) return;
            bool trade = ((rotsAndFlags >> 16) & 1) != 0;
            bool dropOnly = ((rotsAndFlags >> 16) & 2) != 0;
            bool emptyFlight = ((rotsAndFlags >> 16) & 4) != 0;
            var dropRot = new Rot4((byte)((rotsAndFlags >> 8) & 0xFF));
            var landRot = new Rot4((byte)(rotsAndFlags & 0xFF));

            var order = cSlingArrival.Invoke(new object[] { carrier, tile, dest, trade });
            fArrDrop?.SetValue(order, drop);
            fArrLand?.SetValue(order, land);
            fArrDropRot?.SetValue(order, dropRot);
            fArrLandRot?.SetValue(order, landRot);
            fArrDropOnly?.SetValue(order, dropOnly);
            fArrEmptyFlight?.SetValue(order, emptyFlight);

            // Invoke Depart inside MP.IsExecutingSyncCommand; restore camera/map on remote peers?
            // Depart calls Current.Game.CurrentMap = map; CameraJumper.TryHideWorld(); Find.Selector.ClearSelection() at end.
            // Save & restore local UI state on non-issuers so remote camera isn't yanked.
            var prevMap = Current.Game.CurrentMap;
            bool wasWorld = Find.World?.renderer?.wantedMode == WorldRenderMode.Planet;
            mDepart.Invoke(null, new object[] { carrier, payload, order });
            if (!MP.IsExecutingSyncCommandIssuedBySelf)
            {
                if (prevMap != null && Find.Maps.Contains(prevMap))
                    Current.Game.CurrentMap = prevMap;
                if (wasWorld && Find.World?.renderer != null)
                    Find.World.renderer.wantedMode = WorldRenderMode.Planet;
            }
        }

        // --- Row 50: SlingRouteWindow.FromCaravan ---
        private static bool PreFromCaravan(WorldObject caravan, Pawn carrier)
        {
            if (!MP.IsInMultiplayer || caravan == null || carrier == null) return true;
            Find.WorldSelector?.ClearSelection();
            var sling = Track2UiLog.FindCompByType(carrier, tCompSling);
            if (sling == null) return false;
            var load = pSlingLoad?.GetValue(sling) as Thing;
            Action<GlobalTargetInfo, bool> onConfirm = (target, trade) =>
            {
                if (!caravan.Spawned) return;
                Action doSend = () => SyncCaravanSlingLaunch(caravan, carrier.thingIDNumber, target.Tile, trade);
                var dismounted = pCaravanDismounted?.GetValue(caravan) as IList;
                if (dismounted != null && dismounted.Count > 0)
                    Find.WindowStack?.Add(Dialog_MessageBox.CreateConfirmation("VF_PawnsLeftBehindConfirm".Translate(), doSend));
                else
                    doSend();
            };
            var win = cRouteWinCaravan.Invoke(new object[] { carrier, load, onConfirm, caravan }) as Window;
            if (win != null) Find.WindowStack?.Add(win);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCaravanSlingLaunch(WorldObject caravanObj, int carrierThingId, PlanetTile destTile, bool trade)
        {
            if (caravanObj == null || caravanObj.Destroyed || !caravanObj.Spawned) return;
            var caravan = caravanObj as Caravan;
            if (caravan == null) return;
            Pawn carrier = caravan.PawnsListForReading?.FirstOrDefault(p => p != null && p.thingIDNumber == carrierThingId);
            if (carrier == null || carrier.Destroyed) return;

            var launcher = pCompLauncher?.GetValue(carrier);
            var mCanLaunch = launcher == null ? null : AccessTools.Method(launcher.GetType(), "CanLaunchWithCargoCapacity");
            if (mCanLaunch != null)
            {
                var args = new object[] { null };
                if (!(bool)mCanLaunch.Invoke(launcher, args)) return;
            }
            if (mBudgetFailure != null && mBudgetFailure.Invoke(null, new object[] { carrier, new GlobalTargetInfo(destTile) }) != null)
                return;

            var sling = Track2UiLog.FindCompByType(carrier, tCompSling);
            if (sling != null && mGrossCap != null && mContentsMass != null && mMathFits != null && pSlingLoadMass != null)
            {
                float gross = (float)mGrossCap.Invoke(null, new object[] { carrier });
                float contents = (float)mContentsMass.Invoke(null, new object[] { carrier });
                float avail = Math.Max(0f, gross - contents);
                var prof = pSlingProfile?.GetValue(sling);
                if (prof != null && fProfileMaxMass != null)
                {
                    float maxS = (float)fProfileMaxMass.GetValue(prof);
                    if (maxS >= 0f) avail = Math.Min(avail, maxS);
                }
                float loadMass = (float)pSlingLoadMass.GetValue(sling);
                if (!(bool)mMathFits.Invoke(null, new object[] { avail, 0f, loadMass })) return;
            }

            var mp = Find.WorldObjects.MapParentAt(destTile);
            var arrival = cSlingArrival.Invoke(new object[] { carrier, destTile, mp, trade });
            var aerial = mGetOrMakeAerial.Invoke(null, new object[] { carrier });
            if (aerial == null) return;
            var node = cFlightNode.Invoke(new object[] { destTile });
            var listT = typeof(List<>).MakeGenericType(tFlightNode);
            var nodeList = (IList)Activator.CreateInstance(listT);
            nodeList.Add(node);
            mOrderFlyToTiles.Invoke(aerial, new object[] { nodeList, arrival });
        }

        // --- Row 51: SlingTrading.Open + RemoveTradeSession -> FinishTrading ---
        private static bool PreTradingOpen(Pawn carrier, Settlement settlement)
        {
            // Must check MP.InInterface: SlingArrival.Arrived calls SlingTrading.Open during sim tick!
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || carrier == null || settlement == null) return true;
            SyncSlingTradeOpen(carrier, settlement);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSlingTradeOpen(Pawn carrier, Settlement settlement)
        {
            if (carrier == null || carrier.Destroyed || settlement == null || settlement.Destroyed) return;
            mTradingOpen.Invoke(null, new object[] { carrier, settlement });
        }

        private static FieldInfo fTradeNegotiator, fCompSlingTrade;
        private static void PostRemoveTradeSession(object session)
        {
            if (!MP.IsInMultiplayer || session == null || tCompSling == null || mFinishTrading == null) return;
            fTradeNegotiator ??= AccessTools.Field(session.GetType(), "playerNegotiator");
            fCompSlingTrade ??= AccessTools.Field(tCompSling, "trade");
            if (fTradeNegotiator == null || fCompSlingTrade == null) return;
            var neg = fTradeNegotiator.GetValue(session) as Pawn;
            // Spawned pawns are map visitors/orbital traders, never caravan sling traders.
            if (neg == null || neg.Spawned) return;

            var caravan = CaravanUtility.GetCaravan(neg);
            if (caravan != null)
            {
                FinishSlingsOnCaravan(caravan);
                return;
            }
            // Only finish the specific VehicleCaravan that actually holds neg aboard one of its vehicles.
            var allWos = Find.WorldObjects?.AllWorldObjects;
            if (allWos == null) return;
            for (int i = 0; i < allWos.Count; i++)
            {
                if (allWos[i] is Caravan c && CaravanHoldsPawn(c, neg))
                {
                    FinishSlingsOnCaravan(c);
                    return;
                }
            }
        }

        private static bool CaravanHoldsPawn(Caravan c, Pawn target)
        {
            var pawns = c.PawnsListForReading;
            if (pawns == null) return false;
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p == null) continue;
                if (ReferenceEquals(p, target)) return true;
                pAllPawnsAboard ??= AccessTools.Property(p.GetType(), "AllPawnsAboard");
                if (pAllPawnsAboard != null && pAllPawnsAboard.DeclaringType.IsInstanceOfType(p))
                {
                    if (pAllPawnsAboard.GetValue(p) is IEnumerable aboard)
                    {
                        foreach (var ap in aboard)
                            if (ReferenceEquals(ap, target)) return true;
                    }
                }
            }
            return false;
        }

        private static void FinishSlingsOnCaravan(Caravan caravan)
        {
            var pawns = caravan?.PawnsListForReading;
            if (pawns == null) return;
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                var comp = p == null ? null : Track2UiLog.FindCompByType(p, tCompSling);
                if (comp != null && fCompSlingTrade.GetValue(comp) != null)
                    mFinishTrading.Invoke(comp, null);
            }
        }

        // --- Row 52: SlingSkyfaller.InterruptApproach ---
        private static bool PreInterruptApproach(Thing __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            if (!(bool)pSfCanInterrupt.GetValue(__instance)) return false;
            SyncInterruptApproach(__instance);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncInterruptApproach(Thing sf)
        {
            if (sf == null || sf.Destroyed || !sf.Spawned || !tSlingSkyfaller.IsInstanceOfType(sf)) return;
            if (!(bool)pSfCanInterrupt.GetValue(sf)) return;
            fSfWaiting?.SetValue(sf, true);
            fSfFlyAfterDrop?.SetValue(sf, false);
            fSfOrder?.SetValue(sf, null);
            if (MP.IsExecutingSyncCommandIssuedBySelf)
                slingPendingUi.Enqueue(() => { if (!sf.Destroyed && sf.Spawned) mSfDivert?.Invoke(sf, null); });
        }

        private static void PostSlingUiDrain()
        {
            while (slingPendingUi.Count > 0)
            {
                var a = slingPendingUi.Dequeue();
                try { a(); }
                catch (Exception ex) { Log.Error($"{Tag}Deferred Sling UI action failed: {ex}"); }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncClearPromptOnward(Thing sf)
        {
            if (sf != null && !sf.Destroyed && tSlingSkyfaller.IsInstanceOfType(sf))
                fSfPromptOnward?.SetValue(sf, false);
        }

        // --- Row 53: SlingSkyfaller.ChoosePositions & OpenRoute ---
        private static bool PreChoosePositions(Thing __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            if (!__instance.Spawned || !(bool)pSfNeedsChoice.GetValue(__instance) || (bool)fSfDiverting.GetValue(__instance))
                return false;

            var vehicle = fSfVehicle.GetValue(__instance) as Pawn;
            var cargo = pSfCargo?.GetValue(__instance) as Thing;
            bool promptOnward = fSfPromptOnward != null && (bool)fSfPromptOnward.GetValue(__instance);
            if (promptOnward)
            {
                var drop = (IntVec3)fSfDrop.GetValue(__instance);
                var dropRot = (Rot4)fSfDropRot.GetValue(__instance);
                var mClear = AccessTools.DeclaredMethod(tSlingRules, "Clear");
                if (cargo != null && drop.IsValid && mClear != null &&
                    (bool)mClear.Invoke(null, new object[] { cargo, __instance.Map, drop, dropRot, vehicle }))
                {
                    // Do NOT mutate promptOnward locally; synced commit clears it on all peers
                    mSfOpenRoute.Invoke(__instance, new object[] { true, drop, dropRot });
                    return false;
                }
            }

            Action divertCb = () => mSfDivert?.Invoke(__instance, null);
            bool cargoPlaced = fSfCargoPlaced != null && (bool)fSfCargoPlaced.GetValue(__instance);
            if (cargoPlaced)
            {
                Action<IntVec3, Rot4> doneCarrier = (cell, rot) => SyncChooseCarrierOnly(__instance, cell, rot.AsByte);
                mCarrierOnly.Invoke(null, new object[] { vehicle, __instance.Map, doneCarrier, divertCb });
                return false;
            }
            if (cargo == null) return false;

            Action<IntVec3, Rot4, IntVec3, Rot4> doneBoth = (d, dr, l, lr) =>
            {
                SyncChooseDropAndLand(__instance, d, dr.AsByte, l, lr.AsByte);
                Find.Selector?.ClearSelection();
                Find.CameraDriver?.JumpToCurrentMapLoc(d.ToVector3Shifted());
            };
            Action<IntVec3, Rot4> dropOnlyCb = (cell, rot) => mSfOpenRoute.Invoke(__instance, new object[] { true, cell, rot });
            mPositions6.Invoke(null, new object[] { vehicle, cargo, __instance.Map, doneBoth, divertCb, dropOnlyCb });
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncChooseCarrierOnly(Thing sf, IntVec3 landCell, byte landRotByte)
        {
            if (sf == null || sf.Destroyed || !sf.Spawned || !tSlingSkyfaller.IsInstanceOfType(sf)) return;
            if (!(bool)pSfNeedsChoice.GetValue(sf)) return;
            var rot = new Rot4(landRotByte);
            fSfPromptOnward?.SetValue(sf, false);
            fSfLand?.SetValue(sf, landCell);
            fSfLandRot?.SetValue(sf, rot);
            bool emptyArr = fSfEmptyArrival != null && (bool)fSfEmptyArrival.GetValue(sf);
            if (emptyArr)
            {
                mSfConfigArr?.Invoke(sf, new object[] { landCell, rot, landCell, rot });
                mSfConfigCross?.Invoke(sf, new object[] { sf.Map });
            }
            fSfPhase?.SetValue(sf, emptyArr ? 0 : 4);
            fSfElapsed?.SetValue(sf, 0);
            fSfWaiting?.SetValue(sf, false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncChooseDropAndLand(Thing sf, IntVec3 dropCell, byte dropRotByte, IntVec3 landCell, byte landRotByte)
        {
            if (sf == null || sf.Destroyed || !sf.Spawned || !tSlingSkyfaller.IsInstanceOfType(sf)) return;
            if (!(bool)pSfNeedsChoice.GetValue(sf)) return;
            fSfPromptOnward?.SetValue(sf, false);
            fSfFlyAfterDrop?.SetValue(sf, false);
            fSfOrder?.SetValue(sf, null);
            mSfConfigArr?.Invoke(sf, new object[] { dropCell, new Rot4(dropRotByte), landCell, new Rot4(landRotByte) });
            mSfConfigCross?.Invoke(sf, new object[] { sf.Map });
            fSfWaiting?.SetValue(sf, false);
            fSfPhase?.SetValue(sf, 0);
            fSfElapsed?.SetValue(sf, 0);
            sf.Position = dropCell;
        }

        private static bool PreOpenRoute(Thing __instance, bool unload, IntVec3 cell, Rot4 rotation)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            if (!__instance.Spawned || !(bool)pSfNeedsChoice.GetValue(__instance) || (bool)fSfDiverting.GetValue(__instance))
                return false;

            Map from = __instance.Map;
            var vehicle = fSfVehicle.GetValue(__instance) as Pawn;
            var sling = pSfSling?.GetValue(__instance);
            var payload = sling == null ? null : pSlingLoad?.GetValue(sling) as Thing;
            bool cargoPlaced = fSfCargoPlaced != null && (bool)fSfCargoPlaced.GetValue(__instance);

            fSfDiverting.SetValue(__instance, true);
            CameraJumper.TryJump(from.Tile);
            Find.WorldSelector?.ClearSelection();

            bool confirmed = false;
            Action resume = () =>
            {
                fSfDiverting.SetValue(__instance, false);
                if (!confirmed && fSfPromptOnward != null && (bool)fSfPromptOnward.GetValue(__instance) && __instance.Spawned)
                    SyncClearPromptOnward(__instance);
                if (__instance.Spawned && __instance.Map != null)
                {
                    Current.Game.CurrentMap = __instance.Map;
                    CameraJumper.TryHideWorld();
                }
            };
            Func<bool> stillValid = () => __instance.Spawned && (bool)pSfNeedsChoice.GetValue(__instance);
            Action<GlobalTargetInfo, bool> onConfirm = (target, trade) =>
            {
                confirmed = true;
                if (!stillValid())
                {
                    resume();
                    return;
                }
                int flagsAndRot = (unload ? 256 : 0) | (trade ? 512 : 0) | rotation.AsByte;
                SyncOpenRouteConfirm(__instance, cell, target.Tile, flagsAndRot);
                resume();
                if (unload && cell.IsValid)
                    Find.CameraDriver?.JumpToCurrentMapLoc(cell.ToVector3Shifted());
            };

            var win = cRouteWinSkyfaller.Invoke(new object[] { vehicle, payload, from, stillValid, onConfirm, resume, !unload && !cargoPlaced }) as Window;
            if (win != null) Find.WindowStack?.Add(win);
            else resume();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncOpenRouteConfirm(Thing sf, IntVec3 cell, PlanetTile destTile, int flagsAndRot)
        {
            if (sf == null || sf.Destroyed || !sf.Spawned || sf.Map == null || !tSlingSkyfaller.IsInstanceOfType(sf)) return;
            if (!(bool)pSfNeedsChoice.GetValue(sf)) return;

            bool unload = (flagsAndRot & 256) != 0;
            bool trade = (flagsAndRot & 512) != 0;
            var rotation = new Rot4((byte)(flagsAndRot & 0xFF));
            Map from = sf.Map;
            var vehicle = fSfVehicle.GetValue(sf) as Pawn;
            var sling = pSfSling?.GetValue(sf);
            var payload = sling == null ? null : pSlingLoad?.GetValue(sling) as Thing;
            bool cargoPlaced = fSfCargoPlaced != null && (bool)fSfCargoPlaced.GetValue(sf);

            if (mBudgetEvaluate != null)
            {
                var evalArgs = new object[] { vehicle, new GlobalTargetInfo(destTile), null, from.Tile };
                if (mBudgetEvaluate.Invoke(null, evalArgs) != null) return;
            }

            fSfPromptOnward?.SetValue(sf, false);
            var arrival = cSlingArrival.Invoke(new object[] { vehicle, destTile, Find.WorldObjects.MapParentAt(destTile), trade });
            if (unload || cargoPlaced)
                mMarkEmpty?.Invoke(arrival, null);

            if (!unload)
            {
                fSfOrder?.SetValue(sf, arrival);
                if (cargoPlaced && tSlingLandingSite != null && tSlingLandingSite.IsInstanceOfType(from.Parent))
                    mRememberDelivery?.Invoke(from.Parent, new[] { fSfPlacedCargo?.GetValue(sf) });
                mSfLeaveWithCargo?.Invoke(sf, null);
                return;
            }

            var mClear = AccessTools.DeclaredMethod(tSlingRules, "Clear");
            if (payload == null || (mClear != null && !(bool)mClear.Invoke(null, new object[] { payload, from, cell, rotation, vehicle })))
                return;

            var rotArrive = mSfFlyThroughRot != null ? (Rot4)mSfFlyThroughRot.Invoke(sf, new object[] { true }) : Rot4.North;
            var rotLeave = mSfFlyThroughRot != null ? (Rot4)mSfFlyThroughRot.Invoke(sf, new object[] { false }) : Rot4.North;
            mSfConfigArr?.Invoke(sf, new object[] { cell, rotation, IntVec3.Invalid, rotArrive });
            fSfSourceRot?.SetValue(sf, rotLeave);
            mSfConfigCross?.Invoke(sf, new object[] { from });
            fSfOrder?.SetValue(sf, arrival);
            fSfFlyAfterDrop?.SetValue(sf, true);
            fSfWaiting?.SetValue(sf, false);
            fSfPhase?.SetValue(sf, 0);
            fSfElapsed?.SetValue(sf, 0);
            sf.Position = cell;
        }
    }

    // =========================================================================
    // Rows 54, 55, 56. Vehicle Map Framework (oels.vehiclemapframework)
    //   Row 54: CompBuildableUpgrades "Reassign" gunner seat gizmo
    //   Row 55: Dialog_ChooseVehicleRoles.PostClose idempotent sync + peer dialog close
    //   Row 56: CompVehicleLauncherGravshipVehicle.StartChoosingDestination synced
    //           disembark / cancel restore / launchInfo roll & re-seat
    // =========================================================================
    [MpCompatFor("oels.vehiclemapframework")]
    internal class VladL2_VehicleMapFramework
    {
        private const string Tag = "[MPCompat - VladL2 VMF] ";

        // Rows 54 & 55
        private static Type tCompUpgrades, tDialogRoles, tUpgradeBuildable, tRoleUpgrade, tMapParentVehicle;
        private static FieldInfo fHandlerUniqueIds, fDlgVehicle, fDlgRoleUpgrade, fDlgUpgradeBuildable, fDlgTurretIds;
        private static FieldInfo fUpgParent, fUpgRoles, fPropsUpgrades, fRoleKey, fRoleEditKey, fRoleHandlingTypes, fMapParentVehiclePawn;
        private static MethodInfo mUpgRefund, mUpgUnlock, mUpgradeRole;
        private static readonly ConditionalWeakTable<Window, ThingWithComps> roleDlgToCompParent = new();
        [ThreadStatic] private static bool inSyncReassign;
        [ThreadStatic] private static bool suppressRolePostClose;

        // Row 56
        private static Type tCompGravLauncher, tRoleHandlerBuildable;
        private static FieldInfo fVehicleHandlers, fHandlerRole, fHandlerThingOwner, fHandlerUniqueId, fRoleKeyStr;
        private static PropertyInfo pAnyLeftToLoad, pVehicleProp;
        private static MethodInfo mDisembarkPawn, mTryAddPawn, mPredictedQuality, mLauncherSelect, mLauncherLaunch;
        private static FieldInfo fTargeterResultAction, fTargeterResultOptions;
        private static readonly Queue<Action> pendingUiActions = new();

        public VladL2_VehicleMapFramework(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_VehicleMapFramework);
                int patched = 0;

                // Rows 54 & 55
                tCompUpgrades = AccessTools.TypeByName("VehicleMapFramework.CompBuildableUpgrades");
                tDialogRoles = AccessTools.TypeByName("VehicleMapFramework.Dialog_ChooseVehicleRoles");
                tUpgradeBuildable = AccessTools.TypeByName("VehicleMapFramework.VehicleUpgradeBuildable");
                tRoleUpgrade = AccessTools.TypeByName("VehicleMapFramework.RoleUpgradeBuildable");
                tMapParentVehicle = AccessTools.TypeByName("VehicleMapFramework.MapParent_Vehicle");
                fMapParentVehiclePawn = tMapParentVehicle == null ? null : AccessTools.Field(tMapParentVehicle, "vehicle");

                if (tCompUpgrades != null && tDialogRoles != null && tUpgradeBuildable != null)
                {
                    fHandlerUniqueIds = AccessTools.Field(tCompUpgrades, "handlerUniqueIDs");
                    var pProps = AccessTools.Property(tCompUpgrades, "Props");
                    fPropsUpgrades = pProps == null ? null : AccessTools.Field(pProps.PropertyType, "upgrades");
                    fUpgParent = AccessTools.Field(tUpgradeBuildable, "parent");
                    fUpgRoles = AccessTools.Field(tUpgradeBuildable, "roles");
                    mUpgRefund = AccessTools.DeclaredMethod(tUpgradeBuildable, "Refund");
                    mUpgUnlock = AccessTools.DeclaredMethod(tUpgradeBuildable, "Unlock");
                    mUpgradeRole = AccessTools.DeclaredMethod(tUpgradeBuildable, "UpgradeRole");
                    if (tRoleUpgrade != null)
                    {
                        fRoleKey = AccessTools.Field(tRoleUpgrade, "key");
                        fRoleEditKey = AccessTools.Field(tRoleUpgrade, "editKey");
                        fRoleHandlingTypes = AccessTools.Field(tRoleUpgrade, "handlingTypes");
                    }
                    fDlgVehicle = AccessTools.Field(tDialogRoles, "vehicle");
                    fDlgRoleUpgrade = AccessTools.Field(tDialogRoles, "roleUpgrade");
                    fDlgUpgradeBuildable = AccessTools.Field(tDialogRoles, "upgradeBuildable");
                    fDlgTurretIds = AccessTools.Field(tDialogRoles, "turretIds");

                    var mGizmos = AccessTools.DeclaredMethod(tCompUpgrades, "CompGetGizmosExtra");
                    if (mGizmos != null && mUpgRefund != null && mUpgUnlock != null && fPropsUpgrades != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncReassignTurretUpgrades)).CancelIfAnyArgNull();
                        h.Patch(mGizmos, postfix: new HarmonyMethod(me, nameof(PostCompUpgradesGizmos)));
                        h.Patch(AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add)), prefix: new HarmonyMethod(me, nameof(PreWindowStackAddRoleDlg)));
                        patched++;
                    }
                    var mPostClose = AccessTools.DeclaredMethod(tDialogRoles, "PostClose");
                    var dlgCtor = tDialogRoles.GetConstructors(AccessTools.all).FirstOrDefault();
                    if (mPostClose != null && dlgCtor != null && mUpgradeRole != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncChooseVehicleRole));
                        h.Patch(dlgCtor, postfix: new HarmonyMethod(me, nameof(PostRoleDialogCtor)));
                        h.Patch(mPostClose, prefix: new HarmonyMethod(me, nameof(PreRoleDialogPostClose)) { priority = Priority.First });
                        patched++;
                    }
                }

                // Row 56: CompVehicleLauncherGravshipVehicle.StartChoosingDestination
                tCompGravLauncher = AccessTools.TypeByName("VehicleMapFramework.CompVehicleLauncherGravshipVehicle");
                tRoleHandlerBuildable = AccessTools.TypeByName("VehicleMapFramework.VehicleRoleHandlerBuildable");
                var tVehiclePawn = AccessTools.TypeByName("Vehicles.VehiclePawn");
                var tRoleHandler = AccessTools.TypeByName("Vehicles.VehicleRoleHandler");
                if (tCompGravLauncher != null && tRoleHandlerBuildable != null && tVehiclePawn != null && tRoleHandler != null)
                {
                    fVehicleHandlers = AccessTools.Field(tVehiclePawn, "handlers");
                    fHandlerRole = AccessTools.Field(tRoleHandler, "role");
                    fHandlerThingOwner = AccessTools.Field(tRoleHandler, "thingOwner");
                    fHandlerUniqueId = AccessTools.Field(tRoleHandler, "uniqueID");
                    fRoleKeyStr = fHandlerRole == null ? null : AccessTools.Field(fHandlerRole.FieldType, "key");
                    mDisembarkPawn = AccessTools.Method(tVehiclePawn, "DisembarkPawn", new[] { typeof(Pawn) });
                    mTryAddPawn = AccessTools.Method(tVehiclePawn, "TryAddPawn", new[] { typeof(Pawn), tRoleHandler });
                    pAnyLeftToLoad = AccessTools.Property(tCompGravLauncher, "AnyLeftToLoad");
                    pVehicleProp = AccessTools.Property(tCompGravLauncher, "Vehicle");
                    mPredictedQuality = AccessTools.Method(typeof(Dialog_BeginRitual), "PredictedQuality");
                    mLauncherSelect = AccessTools.Method(tCompGravLauncher, "Select");
                    mLauncherLaunch = AccessTools.Method(tCompGravLauncher, "Launch");
                    var mStart = AccessTools.DeclaredMethod(tCompGravLauncher, "StartChoosingDestination");
                    if (mStart != null && fVehicleHandlers != null && fHandlerThingOwner != null && fHandlerUniqueId != null &&
                        mDisembarkPawn != null && mTryAddPawn != null && mPredictedQuality != null && mLauncherSelect != null && mLauncherLaunch != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPrepareGravshipDialog));
                        MP.RegisterSyncMethod(me, nameof(SyncRestoreGravshipSeats));
                        MP.RegisterSyncMethod(me, nameof(SyncCommitGravshipLaunchInfo));
                        h.Patch(mStart, prefix: new HarmonyMethod(me, nameof(PreStartChoosingDestination)) { priority = Priority.First });
                        h.Patch(AccessTools.Method(typeof(UIRoot), nameof(UIRoot.UIRootUpdate)), postfix: new HarmonyMethod(me, nameof(PostUiRootDrain)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched}/3 VMF hooks (Rows 54–56).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        // --- Row 54: Reassign gunner seat ---
        private static IEnumerable<Gizmo> PostCompUpgradesGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null) yield break;
            if (!MP.IsInMultiplayer || __instance?.parent == null)
            {
                foreach (var g in __result) yield return g;
                yield break;
            }
            string reassignLabel = "VMF_Reassign".Translate();
            var parent = __instance.parent;
            foreach (var g in __result)
            {
                if (g is Command_Action ca && ca.defaultLabel == reassignLabel)
                {
                    ca.action = () => SyncReassignTurretUpgrades(parent);
                }
                yield return g;
            }
        }

        private static bool PreWindowStackAddRoleDlg(Window window)
        {
            if (!MP.IsInMultiplayer || !inSyncReassign || window == null || tDialogRoles == null || !tDialogRoles.IsInstanceOfType(window))
                return true;
            // During SyncReassignTurretUpgrades, only open the dialog on the issuing player's PC
            return MP.IsExecutingSyncCommandIssuedBySelf;
        }

        private static Pawn FindVehicleForCompParent(ThingWithComps compParent)
        {
            var mp = compParent?.Map?.Parent;
            if (mp != null && tMapParentVehicle != null && fMapParentVehiclePawn != null && tMapParentVehicle.IsInstanceOfType(mp))
                return fMapParentVehiclePawn.GetValue(mp) as Pawn;
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncReassignTurretUpgrades(ThingWithComps compParent)
        {
            if (compParent == null || compParent.Destroyed || compParent.Map == null) return;
            var comp = Track2UiLog.FindCompByType(compParent, tCompUpgrades);
            if (comp == null) return;
            var vehicle = FindVehicleForCompParent(compParent);
            if (vehicle == null || vehicle.Destroyed) return;
            var upgrades = fPropsUpgrades?.GetValue(comp.props) as IList;
            if (upgrades == null) return;

            inSyncReassign = true;
            try
            {
                var turretUpgrades = new List<object>();
                for (int i = 0; i < upgrades.Count; i++)
                {
                    var u = upgrades[i];
                    if (u == null) continue;
                    var roles = fUpgRoles?.GetValue(u) as IList;
                    if (roles == null) continue;
                    bool hasTurret = false;
                    for (int r = 0; r < roles.Count; r++)
                    {
                        var ru = roles[r];
                        var ht = ru == null || fRoleHandlingTypes == null ? null : fRoleHandlingTypes.GetValue(ru);
                        // Exact CompBuildableUpgrades predicate: (int)r.handlingTypes.GetValueOrDefault() == 2 (HandlingType.Turret)
                        if (ht != null && Convert.ToInt32(ht) == 2)
                        {
                            hasTurret = true;
                            break;
                        }
                    }
                    if (hasTurret) turretUpgrades.Add(u);
                }
                for (int i = 0; i < turretUpgrades.Count; i++)
                {
                    fUpgParent?.SetValue(turretUpgrades[i], comp);
                    mUpgRefund.Invoke(turretUpgrades[i], new object[] { vehicle });
                }
                for (int i = 0; i < turretUpgrades.Count; i++)
                {
                    fUpgParent?.SetValue(turretUpgrades[i], comp);
                    mUpgUnlock.Invoke(turretUpgrades[i], new object[] { vehicle, false });
                }
            }
            finally
            {
                inSyncReassign = false;
            }
        }

        // --- Row 55: Dialog_ChooseVehicleRoles.PostClose ---
        private static void PostRoleDialogCtor(Window __instance)
        {
            if (__instance == null || fDlgUpgradeBuildable == null || fUpgParent == null) return;
            var upg = fDlgUpgradeBuildable.GetValue(__instance);
            var comp = upg == null ? null : fUpgParent.GetValue(upg) as ThingComp;
            if (comp?.parent != null)
            {
                roleDlgToCompParent.Remove(__instance);
                roleDlgToCompParent.Add(__instance, comp.parent);
            }
        }

        private static bool PreRoleDialogPostClose(Window __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            if (suppressRolePostClose) return false;
            if (!roleDlgToCompParent.TryGetValue(__instance, out var compParent) || compParent == null || compParent.Destroyed)
                return false;

            var comp = Track2UiLog.FindCompByType(compParent, tCompUpgrades);
            var upg = fDlgUpgradeBuildable.GetValue(__instance);
            var roleUpg = fDlgRoleUpgrade.GetValue(__instance);
            var upgrades = comp == null ? null : fPropsUpgrades?.GetValue(comp.props) as IList;
            var roles = upg == null ? null : fUpgRoles?.GetValue(upg) as IList;
            int upgIdx = upgrades != null ? upgrades.IndexOf(upg) : -1;
            int roleIdx = roles != null ? roles.IndexOf(roleUpg) : -1;
            if (upgIdx < 0 || roleIdx < 0) return false;

            var tIds = fDlgTurretIds?.GetValue(__instance) as List<string>;
            var copyIds = tIds != null ? new List<string>(tIds) : new List<string>();
            SyncChooseVehicleRole(compParent, upgIdx, roleIdx, copyIds);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncChooseVehicleRole(ThingWithComps compParent, int upgIdx, int roleIdx, List<string> turretIds)
        {
            if (compParent == null || compParent.Destroyed) return;
            var comp = Track2UiLog.FindCompByType(compParent, tCompUpgrades);
            var vehicle = FindVehicleForCompParent(compParent);
            if (comp == null || vehicle == null || vehicle.Destroyed) return;

            var upgrades = fPropsUpgrades?.GetValue(comp.props) as IList;
            if (upgrades == null || upgIdx < 0 || upgIdx >= upgrades.Count) return;
            var upg = upgrades[upgIdx];
            var roles = upg == null ? null : fUpgRoles?.GetValue(upg) as IList;
            if (roles == null || roleIdx < 0 || roleIdx >= roles.Count) return;
            var roleUpg = roles[roleIdx];
            if (roleUpg == null) return;

            // Idempotency guard: UpgradeID stores both key and editKey (confirmed in UpgradeID.cs).
            var rKey = fRoleKey?.GetValue(roleUpg) as string;
            var rEditKey = fRoleEditKey?.GetValue(roleUpg) as string;
            var existingIds = fHandlerUniqueIds?.GetValue(comp) as IList;
            if (existingIds != null)
            {
                for (int i = 0; i < existingIds.Count; i++)
                {
                    var uid = existingIds[i];
                    if (uid == null) continue;
                    var uKey = AccessTools.Field(uid.GetType(), "key")?.GetValue(uid) as string;
                    var uEditKey = AccessTools.Field(uid.GetType(), "editKey")?.GetValue(uid) as string;
                    if (string.Equals(uKey, rKey, StringComparison.Ordinal) && string.Equals(uEditKey, rEditKey, StringComparison.Ordinal))
                    {
                        CloseMatchingRoleDialogs(compParent, roleUpg);
                        return;
                    }
                }
            }

            fUpgParent?.SetValue(upg, comp);
            mUpgradeRole.Invoke(upg, new object[] { vehicle, roleUpg, false, false, turretIds ?? new List<string>() });
            CloseMatchingRoleDialogs(compParent, roleUpg);
        }

        private static void CloseMatchingRoleDialogs(ThingWithComps compParent, object roleUpg)
        {
            var wins = Find.WindowStack?.Windows;
            if (wins == null) return;
            for (int i = wins.Count - 1; i >= 0; i--)
            {
                var w = wins[i];
                if (w != null && tDialogRoles.IsInstanceOfType(w) &&
                    roleDlgToCompParent.TryGetValue(w, out var p) && ReferenceEquals(p, compParent) &&
                    ReferenceEquals(fDlgRoleUpgrade.GetValue(w), roleUpg))
                {
                    suppressRolePostClose = true;
                    try { w.Close(false); }
                    finally { suppressRolePostClose = false; }
                }
            }
        }

        // --- Row 56: CompVehicleLauncherGravshipVehicle.StartChoosingDestination ---
        private static bool PreStartChoosingDestination(ThingComp __instance, Pawn vehicle, Building_GravEngine engine, ThingComp console, Pawn pilot, Pawn copilot)
        {
            if (!MP.IsInMultiplayer || __instance == null || vehicle == null || engine == null || console == null || pilot == null)
                return true;

            Action beginFlow = () => SyncPrepareGravshipDialog(__instance, vehicle, engine, console.parent, pilot.thingIDNumber, copilot?.thingIDNumber ?? -1);
            if (pAnyLeftToLoad != null && (bool)pAnyLeftToLoad.GetValue(__instance))
                Find.WindowStack?.Add(Dialog_MessageBox.CreateConfirmation("ConfirmSendNotCompletelyLoadedPods".Translate(vehicle.LabelCapNoCount), beginFlow));
            else
                beginFlow();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncPrepareGravshipDialog(ThingComp launcher, Pawn vehicle, Building_GravEngine engine, ThingWithComps consoleParent, int pilotId, int copilotId)
        {
            if (launcher == null || vehicle == null || vehicle.Destroyed || engine == null || engine.Destroyed || consoleParent == null || consoleParent.Destroyed)
                return;

            var restorePawnIds = new List<int>();
            var restoreHandlerIds = new List<int>();
            var handlers = fVehicleHandlers.GetValue(vehicle) as IList;
            if (handlers != null)
            {
                for (int i = 0; i < handlers.Count; i++)
                {
                    var hnd = handlers[i];
                    if (hnd == null || !tRoleHandlerBuildable.IsInstanceOfType(hnd)) continue;
                    int hid = (int)fHandlerUniqueId.GetValue(hnd);
                    var owner = fHandlerThingOwner.GetValue(hnd) as ThingOwner<Pawn>;
                    if (owner == null) continue;
                    for (int j = owner.Count - 1; j >= 0; j--)
                    {
                        var p = owner[j];
                        if (p == null) continue;
                        restorePawnIds.Add(p.thingIDNumber);
                        restoreHandlerIds.Add(hid);
                        mDisembarkPawn.Invoke(vehicle, new object[] { p });
                    }
                }
            }

            if (MP.IsExecutingSyncCommandIssuedBySelf)
                pendingUiActions.Enqueue(() => OpenLocalGravshipRitualDialog(launcher, vehicle, engine, consoleParent, pilotId, copilotId, restorePawnIds, restoreHandlerIds));
        }

        private static void PostUiRootDrain()
        {
            while (pendingUiActions.Count > 0)
            {
                var a = pendingUiActions.Dequeue();
                try { a(); }
                catch (Exception ex) { Log.Error($"{Tag}Deferred UI action failed: {ex}"); }
            }
        }

        private static void OpenLocalGravshipRitualDialog(ThingComp launcher, Pawn vehicle, Building_GravEngine engine, ThingWithComps consoleParent, int pilotId, int copilotId, List<int> restorePawnIds, List<int> restoreHandlerIds)
        {
            if (vehicle == null || vehicle.Destroyed || engine == null || engine.Destroyed || consoleParent == null || consoleParent.Destroyed) return;
            Pawn pilot = FindPawnById(engine.Map, pilotId);
            Pawn copilot = copilotId >= 0 ? FindPawnById(engine.Map, copilotId) : null;
            if (pilot == null || pilot.Ideo == null)
            {
                SyncRestoreGravshipSeats(vehicle, restorePawnIds, restoreHandlerIds);
                return;
            }

            var ritual = (Precept_Ritual)pilot.Ideo.GetPrecept(PreceptDefOf.GravshipLaunch);
            if (ritual == null)
            {
                SyncRestoreGravshipSeats(vehicle, restorePawnIds, restoreHandlerIds);
                return;
            }
            var obligation = ritual.activeObligations?.FirstOrDefault(o => ritual.obligationTargetFilter.CanUseTarget(consoleParent, o).canUse);
            var outcomeDef = DefDatabase<RitualOutcomeEffectDef>.GetNamed("GravshipLaunch");
            var forced = new Dictionary<string, Pawn> { ["pilot"] = pilot };
            if (copilot != null) forced["copilot"] = copilot;

            bool confirmed = false;
            Dialog_BeginRitual dlg = null;
            Rand.PushState();
            try
            {
                dlg = new Dialog_BeginRitual(
                    ritual.LabelCap, ritual, consoleParent, engine.Map,
                    assignment =>
                    {
                        confirmed = true;
                        var qual = (FloatRange)mPredictedQuality.Invoke(dlg, new object[] { null });
                        int chosenCopilotId = assignment?.FirstAssignedPawn("copilot")?.thingIDNumber ?? -1;
                        SyncCommitGravshipLaunchInfo(vehicle, engine, pilotId, copilotId, chosenCopilotId, qual.min, qual.max, restorePawnIds, restoreHandlerIds);
                        StartLocalGravshipTilePicker(launcher, vehicle, engine);
                        return true;
                    },
                    pilot, obligation,
                    (pawn2, voluntary, allowOtherIdeos) =>
                        pawn2.GetLord() == null &&
                        (!pawn2.RaceProps.Animal || ritual.behavior.def.roles.Any(r => r.AppliesToPawn(pawn2, out var _, consoleParent, null, null, null, skipReason: true))) &&
                        !pawn2.IsSubhuman &&
                        (((!ritual.ritualOnlyForIdeoMembers || ritual.def.allowSpectatorsFromOtherIdeos || pawn2.Ideo == ritual.ideo || !voluntary) | allowOtherIdeos) ||
                         pawn2.IsPrisonerOfColony || pawn2.RaceProps.Animal || forced.ContainsValue(pawn2)),
                    null, null, forced, outcomeDef);
            }
            finally
            {
                Rand.PopState();
            }

            if (dlg != null)
            {
                var tracked = new TrackedRitualRestore { vehicle = vehicle, pawnIds = restorePawnIds, handlerIds = restoreHandlerIds, isConfirmed = () => confirmed };
                trackedGravRituals.Add(dlg, tracked);
                EnsureRitualClosePatched();
                Find.WindowStack?.Add(dlg);
            }
        }

        private sealed class TrackedRitualRestore { public Pawn vehicle; public List<int> pawnIds, handlerIds; public Func<bool> isConfirmed; }
        private static readonly ConditionalWeakTable<Window, TrackedRitualRestore> trackedGravRituals = new();
        private static bool ritualClosePatched;

        private static void EnsureRitualClosePatched()
        {
            if (ritualClosePatched) return;
            ritualClosePatched = true;
            var mClose = AccessTools.Method(typeof(Window), nameof(Window.PostClose));
            if (mClose != null)
                MpCompat.harmony.Patch(mClose, postfix: new HarmonyMethod(typeof(VladL2_VehicleMapFramework), nameof(PostWindowCloseRestore)));
        }

        private static void PostWindowCloseRestore(Window __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (!trackedGravRituals.TryGetValue(__instance, out var tr)) return;
            trackedGravRituals.Remove(__instance);
            if (!tr.isConfirmed() && tr.vehicle != null && !tr.vehicle.Destroyed)
                SyncRestoreGravshipSeats(tr.vehicle, tr.pawnIds, tr.handlerIds);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRestoreGravshipSeats(Pawn vehicle, List<int> pawnIds, List<int> handlerIds)
        {
            if (vehicle == null || vehicle.Destroyed || pawnIds == null || handlerIds == null) return;
            var handlers = fVehicleHandlers.GetValue(vehicle) as IList;
            if (handlers == null) return;
            int n = Math.Min(pawnIds.Count, handlerIds.Count);
            for (int i = 0; i < n; i++)
            {
                var p = FindPawnById(vehicle.Map, pawnIds[i]);
                var hnd = FindHandlerById(handlers, handlerIds[i]);
                if (p != null && !p.Destroyed && hnd != null)
                    mTryAddPawn.Invoke(vehicle, new object[] { p, hnd });
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCommitGravshipLaunchInfo(Pawn vehicle, Building_GravEngine engine, int pilotId, int origCopilotId, int chosenCopilotId, float qualMin, float qualMax, List<int> restorePawnIds, List<int> restoreHandlerIds)
        {
            if (vehicle == null || vehicle.Destroyed || engine == null || engine.Destroyed) return;
            var pilot = FindPawnById(engine.Map, pilotId);
            var origCopilot = origCopilotId >= 0 ? FindPawnById(engine.Map, origCopilotId) : null;
            float quality = new FloatRange(qualMin, qualMax).RandomInRange;
            engine.launchInfo = new LaunchInfo
            {
                pilot = pilot,
                copilot = origCopilot,
                quality = quality,
                doNegativeOutcome = Rand.Chance(GravshipUtility.NegativeLandingOutcomeFromQuality(quality)),
            };

            var handlers = fVehicleHandlers.GetValue(vehicle) as IList;
            object copilotHnd = null;
            int copilotHndId = -1;
            if (handlers != null)
            {
                for (int i = 0; i < handlers.Count; i++)
                {
                    var hnd = handlers[i];
                    if (hnd == null || !tRoleHandlerBuildable.IsInstanceOfType(hnd)) continue;
                    var role = fHandlerRole?.GetValue(hnd);
                    if (role != null && string.Equals(fRoleKeyStr?.GetValue(role) as string, "copilot", StringComparison.Ordinal))
                    {
                        copilotHnd = hnd;
                        copilotHndId = (int)fHandlerUniqueId.GetValue(hnd);
                        break;
                    }
                }
            }

            // Skip restoring chosenCopilotId into a different seat so it isn't seated twice.
            if (restorePawnIds != null && restoreHandlerIds != null && handlers != null)
            {
                int n = Math.Min(restorePawnIds.Count, restoreHandlerIds.Count);
                for (int i = 0; i < n; i++)
                {
                    if (chosenCopilotId >= 0 && copilotHnd != null && restorePawnIds[i] == chosenCopilotId && restoreHandlerIds[i] != copilotHndId)
                        continue;
                    var p = FindPawnById(vehicle.Map, restorePawnIds[i]);
                    var hnd = FindHandlerById(handlers, restoreHandlerIds[i]);
                    if (p != null && !p.Destroyed && hnd != null)
                        mTryAddPawn.Invoke(vehicle, new object[] { p, hnd });
                }
            }

            if (chosenCopilotId >= 0 && copilotHnd != null)
            {
                var chosen = FindPawnById(engine.Map, chosenCopilotId);
                var copilotOwner = fHandlerThingOwner.GetValue(copilotHnd) as ThingOwner<Pawn>;
                if (chosen != null && !chosen.Destroyed && (copilotOwner == null || !copilotOwner.Contains(chosen)))
                    mTryAddPawn.Invoke(vehicle, new object[] { chosen, copilotHnd });
            }
        }

        private static void StartLocalGravshipTilePicker(ThingComp launcher, Pawn vehicle, Building_GravEngine engine)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null) return;
            CameraJumper.TryJump(CameraJumper.GetWorldTarget(vehicle));
            Find.WorldSelector?.ClearSelection();
            PlanetTile curTile = vehicle.Map.Tile;

            Find.TilePicker.StartTargeting_NewTemp(
                tile =>
                {
                    if (!GravshipUtility.TryGetPathFuelCost(curTile, tile, out var cost, out var distance, 10f, engine.FuelUseageFactor) && !DebugSettings.ignoreGravshipRange)
                    {
                        Messages.Message("CannotLaunchDestination".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                        return false;
                    }
                    if (!engine.HasSignalJammer && Find.WorldObjects.TryGetWorldObjectAt<MapParent>(tile, out var wo) && wo.RequiresSignalJammerToReach)
                    {
                        Messages.Message("TransportPodDestinationRequiresSignalJammer".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                        return false;
                    }
                    if (cost > engine.TotalFuel && !DebugSettings.ignoreGravshipRange)
                    {
                        Messages.Message("CannotLaunchNotEnoughFuel".Translate().CapitalizeFirst(), MessageTypeDefOf.RejectInput, historical: false);
                        return false;
                    }
                    int maxDist = Mathf.FloorToInt((float)engine.MaxLaunchDistance / tile.Layer.Def.rangeDistanceFactor);
                    if (distance > maxDist && !DebugSettings.ignoreGravshipRange)
                    {
                        Messages.Message("TransportPodDestinationBeyondMaximumRange".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                        return false;
                    }
                    if (tile != launcher.parent.Tile || vehicle.Map.listerThings.AnyThingWithDef(ThingDefOf.GravAnchor))
                        return true;
                    Messages.Message("CannotLandOnSameTile".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                    return false;
                },
                tile =>
                {
                    MapParent mp = Find.World.worldObjects.MapParentAt(tile);
                    GlobalTargetInfo gti = mp != null ? (GlobalTargetInfo)mp : new GlobalTargetInfo(tile);
                    var res = mLauncherSelect.Invoke(launcher, new object[] { gti });
                    if (res == null) return;
                    fTargeterResultAction ??= AccessTools.Field(res.GetType(), "action");
                    fTargeterResultOptions ??= AccessTools.Field(res.GetType(), "options");
                    int act = fTargeterResultAction != null ? Convert.ToInt32(fTargeterResultAction.GetValue(res)) : 0;
                    if (act == 1) { SoundDefOf.CancelMode.PlayOneShotOnCamera(); return; }
                    if (act == 2) { SoundDefOf.ClickReject.PlayOneShotOnCamera(); return; }
                    if (act == 3 || act == 4)
                    {
                        var opts = fTargeterResultOptions?.GetValue(res) as IList;
                        if (opts == null || opts.Count == 0) return;
                        var tdType = AccessTools.TypeByName("SmashTools.Targeting.TargetData`1")?.MakeGenericType(typeof(GlobalTargetInfo));
                        if (tdType == null) return;
                        var targetData = Activator.CreateInstance(tdType);
                        var fTargets = AccessTools.Field(tdType, "targets");
                        (fTargets?.GetValue(targetData) as IList)?.Add(gti);

                        Action<object> chooseOpt = opt =>
                        {
                            var fArrAct = AccessTools.Field(opt.GetType(), "arrivalAction");
                            var fContinue = AccessTools.Field(opt.GetType(), "continueWith");
                            var cont = fContinue?.GetValue(opt) as Action;
                            if (cont != null) cont();
                            else mLauncherLaunch.Invoke(launcher, new object[] { targetData, fArrAct?.GetValue(opt) });
                        };
                        if (opts.Count == 1) chooseOpt(opts[0]);
                        else
                        {
                            var menu = new List<FloatMenuOption>();
                            for (int i = 0; i < opts.Count; i++)
                            {
                                var opt = opts[i];
                                string lbl = AccessTools.Field(opt.GetType(), "label")?.GetValue(opt) as string ?? "Launch";
                                menu.Add(new FloatMenuOption(lbl, () => chooseOpt(opt)));
                            }
                            Find.WindowStack?.Add(new FloatMenu(menu));
                        }
                    }
                });
        }

        private static Pawn FindPawnById(Map map, int id)
        {
            if (id < 0) return null;
            if (map?.mapPawns?.AllPawns != null)
            {
                foreach (var p in map.mapPawns.AllPawns)
                    if (p != null && p.thingIDNumber == id) return p;
            }
            foreach (var p in PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive)
                if (p != null && p.thingIDNumber == id) return p;
            return null;
        }

        private static object FindHandlerById(IList handlers, int id)
        {
            for (int i = 0; i < handlers.Count; i++)
            {
                if (handlers[i] != null && (int)fHandlerUniqueId.GetValue(handlers[i]) == id)
                    return handlers[i];
            }
            return null;
        }
    }

    // =========================================================================
    // Rows 58 & 59. Shuttle Dock (salvador143.shuttledock)
    //   Row 58: CompDockLink.TryConnectNearestDock & Disconnect(bool)
    //   Row 59: CompDockLink.SetDockIndicatorColor(bool, ColorInt) +
    //           OpenDockColorPicker & Dialog_DockIndicatorColorPicker.SaveColor traps
    // =========================================================================
    [MpCompatFor("salvador143.shuttledock")]
    internal class VladL2_ShuttleDock
    {
        private const string Tag = "[MPCompat - VladL2 ShuttleDock] ";
        private static Type tCompDockLink, tDialogPicker;
        private static FieldInfo fOpenColor, fClosedColor, fPickerOwner, fPickerEditingOpen, fColorBaseColor, fColorBaseOldColor;
        private static MethodInfo mSetDockColor;
        private static ConstructorInfo cDialogPicker;

        public VladL2_ShuttleDock(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_ShuttleDock);
                tCompDockLink = AccessTools.TypeByName("MThings.ShuttleDock.CompDockLink");
                tDialogPicker = AccessTools.TypeByName("MThings.ShuttleDock.Dialog_DockIndicatorColorPicker");
                if (tCompDockLink == null) return;

                int patched = 0;
                var mConnect = AccessTools.DeclaredMethod(tCompDockLink, "TryConnectNearestDock");
                var mDisconnect = AccessTools.DeclaredMethod(tCompDockLink, "Disconnect", new[] { typeof(bool) });
                mSetDockColor = AccessTools.DeclaredMethod(tCompDockLink, "SetDockIndicatorColor", new[] { typeof(bool), typeof(ColorInt) });
                if (mConnect != null) { MP.RegisterSyncMethod(mConnect); patched++; }
                if (mDisconnect != null) { MP.RegisterSyncMethod(mDisconnect); patched++; }
                if (mSetDockColor != null) { MP.RegisterSyncMethod(mSetDockColor); patched++; }

                // Row 59 interaction traps: OpenDockColorPicker mutates CompGlower.GlowColor before dialog opens,
                // and Dialog_DockIndicatorColorPicker.SaveColor reads stale GlowColor after deferred SetGlowColorInternal.
                if (tDialogPicker != null && mSetDockColor != null)
                {
                    fOpenColor = AccessTools.Field(tCompDockLink, "openColor");
                    fClosedColor = AccessTools.Field(tCompDockLink, "closedColor");
                    fPickerOwner = AccessTools.Field(tDialogPicker, "owner");
                    fPickerEditingOpen = AccessTools.Field(tDialogPicker, "editingOpenColor");
                    fColorBaseColor = AccessTools.Field(typeof(Dialog_ColorPickerBase), "color");
                    fColorBaseOldColor = AccessTools.Field(typeof(Dialog_ColorPickerBase), "oldColor");
                    cDialogPicker = tDialogPicker.GetConstructors(AccessTools.all).FirstOrDefault(c => c.GetParameters().Length == 6);

                    var mOpenPicker = AccessTools.DeclaredMethod(tCompDockLink, "OpenDockColorPicker", new[] { typeof(bool) });
                    var mSaveColor = AccessTools.DeclaredMethod(tDialogPicker, "SaveColor", new[] { typeof(Color) });
                    if (mOpenPicker != null && cDialogPicker != null && fOpenColor != null && fClosedColor != null && fColorBaseColor != null && fColorBaseOldColor != null)
                    {
                        h.Patch(mOpenPicker, prefix: new HarmonyMethod(me, nameof(PreOpenDockColorPicker)) { priority = Priority.First });
                        patched++;
                    }
                    if (mSaveColor != null && fPickerOwner != null && fPickerEditingOpen != null)
                    {
                        h.Patch(mSaveColor, prefix: new HarmonyMethod(me, nameof(PreSaveDockColor)) { priority = Priority.First });
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/5 ShuttleDock hooks (Rows 58 & 59).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreOpenDockColorPicker(ThingComp __instance, bool isOpenColor)
        {
            if (!MP.IsInMultiplayer || __instance?.parent == null) return true;
            var glower = __instance.parent.TryGetComp<CompGlower>();
            if (glower == null)
            {
                Messages.Message("MThings_ShuttleDock_NoGlower".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            var targetColInt = (ColorInt)(isOpenColor ? fOpenColor.GetValue(__instance) : fClosedColor.GetValue(__instance));
            var dlg = cDialogPicker.Invoke(new object[]
            {
                __instance, glower, new List<CompGlower>(),
                CompGlower.visibleColorTextfields, CompGlower.editableColorTextfields, isOpenColor
            }) as Window;
            if (dlg != null)
            {
                Color.RGBToHSV(targetColInt.ToColor, out float h, out float s, out _);
                Color c = Color.HSVToRGB(h, s, 1f);
                fColorBaseColor.SetValue(dlg, c);
                fColorBaseOldColor.SetValue(dlg, c);
                Find.WindowStack?.Add(dlg);
            }
            return false;
        }

        private static bool PreSaveDockColor(Window __instance, Color color)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var owner = fPickerOwner.GetValue(__instance) as ThingComp;
            if (owner?.parent == null) return false;
            var glower = owner.parent.TryGetComp<CompGlower>();
            if (glower == null) return false;
            Color.RGBToHSV(color, out float h, out float s, out _);
            ColorInt picked = glower.GlowColor;
            picked.SetHueSaturation(h, s);
            bool editingOpen = (bool)fPickerEditingOpen.GetValue(__instance);
            mSetDockColor.Invoke(owner, new object[] { editingOpen, picked });
            return false;
        }
    }
}
