using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Proactive Radar Wave 2 (2026-12-31)
    // Covers 11 remaining P0s + 11 remaining P1s + Host Runtime Metadata Dumper
    // (Dead-gate EnhancedVatLearning & P0 #12 ApparelSwitch patched in place;
    //  MechanoidSkins already covered by VladHq_MechanoidSkins.)
    // =========================================================================

    // =========================================================================
    // 0. Host Runtime Metadata Dumper (local tooling only, zero sim impact)
    //    Writes SaveData\host_metadata.txt on Sea's machine so Scanner 3 sees
    //    100% of live runtime Harmony patches (including imperative harmony.Patch).
    // =========================================================================
    [StaticConstructorOnStartup]
    internal static class FieldV2HostMetadataDump
    {
        static FieldV2HostMetadataDump()
        {
            try
            {
                if (!Directory.Exists(@"S:\claude-temp\overnight_20261227"))
                    return;
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    Task.Run(() =>
                    {
                        try
                        {
                            var genM = AccessTools.Method("Multiplayer.Client.Desyncs.MetadataGenerator:Generate");
                            if (genM == null) return;
                            var text = genM.Invoke(null, null) as string;
                            if (string.IsNullOrEmpty(text)) return;
                            var path = Path.Combine(GenFilePaths.SaveDataFolderPath, "host_metadata.txt");
                            File.WriteAllText(path, text);
                        }
                        catch { /* diagnostic dump only */ }
                    });
                });
            }
            catch { /* diagnostic dump only */ }
        }
    }

    // =========================================================================
    // P0 #1. MIM 40k Core (emitbreaker.mim.wh40k.core)
    //        CompMachineSpirit.EnsureVenerability / EnsureTemperament lazily roll
    //        and save combat quirks/resistance/volatility from ITab_VehicleCrew.
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    internal class ProactiveW2_MimMachineSpirit
    {
        private const string Tag = "[MPCompat - ProactiveW2 MachineSpirit] ";
        private static MethodInfo mEnsureVen, mEnsureTemp;
        private static PropertyInfo pSpiritsEnabled;

        public ProactiveW2_MimMachineSpirit(ModContentPack mod)
        {
            try
            {
                var compT = AccessTools.TypeByName("MIM40kFactions.MachineSpirit.CompMachineSpirit");
                var featT = AccessTools.TypeByName("MIM40kFactions.FeatureSettings");
                if (compT == null) return;
                mEnsureVen = AccessTools.DeclaredMethod(compT, "EnsureVenerability");
                mEnsureTemp = AccessTools.DeclaredMethod(compT, "EnsureTemperament");
                pSpiritsEnabled = featT == null ? null : AccessTools.Property(featT, "Spirits");

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_MimMachineSpirit);
                int patched = 0;

                var mPostMake = AccessTools.DeclaredMethod(compT, "PostPostMake");
                var mPostSpawn = AccessTools.DeclaredMethod(compT, "PostSpawnSetup");
                if (mPostMake != null) { h.Patch(mPostMake, postfix: new HarmonyMethod(me, nameof(PostEagerInit))); patched++; }
                if (mPostSpawn != null) { h.Patch(mPostSpawn, postfix: new HarmonyMethod(me, nameof(PostEagerInit))); patched++; }

                var pre = new HarmonyMethod(me, nameof(PreDeterministicUiRand));
                var fin = new HarmonyMethod(me, nameof(FinPopRand));
                if (mEnsureVen != null) { h.Patch(mEnsureVen, prefix: pre, finalizer: fin); patched++; }
                if (mEnsureTemp != null) { h.Patch(mEnsureTemp, prefix: pre, finalizer: fin); patched++; }

                Log.Message($"{Tag}Patched {patched} CompMachineSpirit eager-init & UI-Rand guard hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostEagerInit(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (pSpiritsEnabled != null && pSpiritsEnabled.GetValue(null) is bool en && !en) return;
            mEnsureTemp?.Invoke(__instance, null);
            mEnsureVen?.Invoke(__instance, null);
        }

        private static void PreDeterministicUiRand(ThingComp __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance?.parent == null) return;
            Rand.PushState(Gen.HashCombineInt(__instance.parent.thingIDNumber, 0x51A7BEEF));
            __state = true;
        }

        private static void FinPopRand(bool __state)
        {
            if (__state) Rand.PopState();
        }
    }

    // =========================================================================
    // P0 #2 + P1 #8. Trauma & Integrity (ferny.traumaandintegrity)
    //        - InteractionWorker_RecruitAttempt_DoRecruit_Patch.Prefix opens
    //          unsynced confirmation modal & branches on per-PC hideIntegrityUI.
    //        - TraumaBiotabUI.DrawDebugGizmos mutates trauma/integrity & rolls
    //          RollBetrayal() unsynced in UI.
    // =========================================================================
    [MpCompatFor("ferny.traumaandintegrity")]
    internal class ProactiveW2_TraumaAndIntegrity
    {
        private const string Tag = "[MPCompat - ProactiveW2 TraumaAndIntegrity] ";
        private static MethodInfo mGetData;
        private static FieldInfo fEnableIntegrity, fHideUi, fIntegrity, fHasWarned;

        public ProactiveW2_TraumaAndIntegrity(ModContentPack mod)
        {
            try
            {
                var patchT = AccessTools.TypeByName("TraumaAndIntegrity.InteractionWorker_RecruitAttempt_DoRecruit_Patch");
                var extT = AccessTools.TypeByName("TraumaAndIntegrity.Pawn_ExposeData_Patch");
                var setT = AccessTools.TypeByName("TraumaAndIntegrity.TraumaAndIntegritySettings");
                var dataT = AccessTools.TypeByName("TraumaAndIntegrity.TraumaIntegrityData");
                var uiT = AccessTools.TypeByName("TraumaAndIntegrity.TraumaBiotabUI");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_TraumaAndIntegrity);
                int patched = 0;

                mGetData = extT == null ? null : AccessTools.DeclaredMethod(extT, "GetTraumaIntegrityData", new[] { typeof(Pawn) });
                fEnableIntegrity = setT == null ? null : AccessTools.Field(setT, "enableIntegrity");
                fHideUi = setT == null ? null : AccessTools.Field(setT, "hideIntegrityUI");
                fIntegrity = dataT == null ? null : AccessTools.Field(dataT, "integrity");
                fHasWarned = dataT == null ? null : AccessTools.Field(dataT, "hasWarnedIntegrity");

                var mDoRecruitPre = patchT == null ? null : AccessTools.DeclaredMethod(patchT, "Prefix");
                if (mDoRecruitPre != null)
                {
                    h.Patch(mDoRecruitPre, prefix: new HarmonyMethod(me, nameof(PreDoRecruitPatch)) { priority = Priority.First });
                    patched++;
                }

                var mDebugGizmos = uiT == null ? null : AccessTools.DeclaredMethod(uiT, "DrawDebugGizmos");
                if (mDebugGizmos != null)
                {
                    h.Patch(mDebugGizmos, prefix: new HarmonyMethod(me, nameof(PreSuppressDebugGizmos)) { priority = Priority.First });
                    patched++;
                }

                Log.Message($"{Tag}Patched {patched} TraumaAndIntegrity hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreDoRecruitPatch(Pawn recruiter, Pawn recruitee, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            // Deterministic in MP: never open an unsynced confirmation modal or branch on per-PC hideIntegrityUI.
            // Mark hasWarnedIntegrity identically on all peers and let DoRecruit proceed; show local toast if desired.
            if (recruiter != null && recruitee != null && recruiter.Faction == Faction.OfPlayer
                && (fEnableIntegrity == null || (bool)fEnableIntegrity.GetValue(null))
                && mGetData != null && fIntegrity != null && fHasWarned != null)
            {
                var data = mGetData.Invoke(null, new object[] { recruitee });
                if (data != null && (float)fIntegrity.GetValue(data) < 0.8f && !(bool)fHasWarned.GetValue(data))
                {
                    fHasWarned.SetValue(data, true);
                    bool hide = fHideUi != null && (bool)fHideUi.GetValue(null);
                    if (!hide)
                    {
                        Messages.Message("TI_LowIntegrityWarning".Translate(recruitee.LabelShort), recruitee, MessageTypeDefOf.CautionInput, historical: false);
                    }
                }
            }
            __result = true;
            return false;
        }

        private static bool PreSuppressDebugGizmos()
        {
            return !MP.IsInMultiplayer;
        }
    }

    // =========================================================================
    // P0 #3. Fortified Framework (aoba.framework)
    //        WorldObject_OutgoingMissile.OnArrived opens unsynced Targeter in sim
    //        whose callbacks call group.SetAim & SpawnIncoming locally.
    // =========================================================================
    [MpCompatFor("aoba.framework")]
    internal class ProactiveW2_FortifiedMissileTargeter
    {
        private const string Tag = "[MPCompat - ProactiveW2 FortifiedMissile] ";
        private static readonly Dictionary<int, WorldObject> PendingStrikes = new();
        private static readonly HashSet<int> ResolvedStrikes = new();
        private static readonly Queue<Action> TargeterQueue = new();
        private static Action activeOpen;
        private static Type outgoingT, missileT, mirvGroupT, strikeReportsT, strikeOutcomeT, timersT, impactUtilT, worldUtilT;
        private static FieldInfo fConfig, fState, fMirvGroupId, fWaitingForAim, fWaitMap, fWaitStartTick, fAimPending, fAimMap, fTimersDict, fDestinationTile, fTargetParent;
        private static PropertyInfo pIncomingThingDef, pMirvWarheadGroup, pPlayerChoosesTarget, pPenetratesThickRoof, pJamDenied, pStateProp;
        private static FieldInfo fJamDenied;
        private static MethodInfo mReportStrike, mHasAim, mSetAim, mSpawnIncoming, mUnderThickRoof, mResolveArrivalMap, mOnArrivedMethod;
        private static FieldInfo fAimCell;

        public ProactiveW2_FortifiedMissileTargeter(ModContentPack mod)
        {
            try
            {
                outgoingT = AccessTools.TypeByName("Fortified.WorldObject_OutgoingMissile");
                missileT = AccessTools.TypeByName("Fortified.WorldObject_Missile");
                mirvGroupT = AccessTools.TypeByName("Fortified.MirvGroup");
                strikeReportsT = AccessTools.TypeByName("Fortified.WorldComponent_StrikeReports");
                strikeOutcomeT = AccessTools.TypeByName("Fortified.StrikeOutcome");
                timersT = AccessTools.TypeByName("Fortified.GameComponent_StrikeMapTimers");
                impactUtilT = AccessTools.TypeByName("Fortified.MissileImpactUtility");
                worldUtilT = AccessTools.TypeByName("Fortified.MissileWorldUtility");
                if (outgoingT == null || missileT == null) return;

                fConfig = AccessTools.Field(missileT, "config");
                fState = AccessTools.Field(missileT, "State") ?? AccessTools.Property(missileT, "State")?.DeclaringType?.GetField("state", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                fMirvGroupId = AccessTools.Field(missileT, "mirvGroupId");
                fDestinationTile = AccessTools.Field(missileT, "destinationTile");
                fTargetParent = AccessTools.Field(missileT, "targetParent");
                fWaitingForAim = AccessTools.Field(outgoingT, "waitingForAim");
                fWaitMap = AccessTools.Field(outgoingT, "waitMap");
                fWaitStartTick = AccessTools.Field(outgoingT, "waitStartTick");
                pIncomingThingDef = AccessTools.Property(outgoingT, "IncomingThingDef");
                pMirvWarheadGroup = AccessTools.Property(missileT, "MirvWarheadGroup");
                if (fConfig != null)
                {
                    pPlayerChoosesTarget = AccessTools.Property(fConfig.FieldType, "PlayerChoosesTarget");
                    pPenetratesThickRoof = AccessTools.Property(fConfig.FieldType, "PenetratesThickRoof");
                }
                pStateProp = AccessTools.Property(missileT, "State");
                if (pStateProp != null) pJamDenied = AccessTools.Property(pStateProp.PropertyType, "jamDenied");
                var stateT = pStateProp?.PropertyType ?? fState?.FieldType;
                if (stateT != null && pJamDenied == null) fJamDenied = AccessTools.Field(stateT, "jamDenied");

                if (mirvGroupT != null)
                {
                    mHasAim = AccessTools.Method(mirvGroupT, "HasAim", new[] { typeof(Map) });
                    mSetAim = AccessTools.Method(mirvGroupT, "SetAim");
                    fAimPending = AccessTools.Field(mirvGroupT, "aimPending");
                    fAimMap = AccessTools.Field(mirvGroupT, "aimMap");
                    fAimCell = AccessTools.Field(mirvGroupT, "aimCell");
                }
                if (timersT != null) fTimersDict = AccessTools.Field(timersT, "times");
                mReportStrike = AccessTools.DeclaredMethod(outgoingT, "ReportStrike");
                mSpawnIncoming = AccessTools.DeclaredMethod(outgoingT, "SpawnIncoming", new[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(bool) });
                mUnderThickRoof = impactUtilT == null ? null : AccessTools.Method(impactUtilT, "UnderThickRoof", new[] { typeof(IntVec3), typeof(Map) });
                mResolveArrivalMap = worldUtilT == null ? null : AccessTools.Method(worldUtilT, "ResolveArrivalMap");

                mOnArrivedMethod = AccessTools.DeclaredMethod(outgoingT, "OnArrived", new[] { typeof(Map) });
                var mTickWhileArrived = AccessTools.DeclaredMethod(outgoingT, "TickWhileArrived");
                if (mOnArrivedMethod == null || mSpawnIncoming == null || pIncomingThingDef == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_FortifiedMissileTargeter);
                MP.RegisterSyncMethod(me, nameof(SyncMissileAim)).CancelIfAnyArgNull();
                h.Patch(mOnArrivedMethod, prefix: new HarmonyMethod(me, nameof(PreOnArrived)) { priority = Priority.First });
                if (mTickWhileArrived != null)
                    h.Patch(mTickWhileArrived, postfix: new HarmonyMethod(me, nameof(PostTickWhileArrived)));
                h.Patch(AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootUpdate)), postfix: new HarmonyMethod(me, nameof(DrainTargeterQueue)));
                h.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), postfix: new HarmonyMethod(me, nameof(ClearCaches)));
                Log.Message($"{Tag}Patched WorldObject_OutgoingMissile.OnArrived targeter sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void ClearCaches()
        {
            PendingStrikes.Clear();
            ResolvedStrikes.Clear();
            TargeterQueue.Clear();
            activeOpen = null;
        }

        private static void PostTickWhileArrived(WorldObject __instance)
        {
            // After a save/load while awaiting aim, PendingStrikes was cleared but the missile stayed alive.
            // Reset aimPending on MIRV group if no aim was locked yet, then re-enter OnArrived so host re-opens the targeter.
            if (!MP.IsInMultiplayer || __instance == null || __instance.Destroyed) return;
            if (PendingStrikes.ContainsKey(__instance.ID) || ResolvedStrikes.Contains(__instance.ID)) return;
            if (fWaitingForAim != null && (bool)fWaitingForAim.GetValue(__instance)) return;
            if (mResolveArrivalMap == null || fDestinationTile == null) return;
            var map = mResolveArrivalMap.Invoke(null, new object[] { fDestinationTile.GetValue(__instance), fTargetParent?.GetValue(__instance), true }) as Map;
            if (map == null) return;
            var group = pMirvWarheadGroup?.GetValue(__instance);
            if (group != null && mHasAim != null && !(bool)mHasAim.Invoke(group, new object[] { map }))
                fAimPending?.SetValue(group, false);
            mOnArrivedMethod.Invoke(__instance, new object[] { map });
        }

        private static void DrainTargeterQueue()
        {
            if (!MP.IsInMultiplayer || !MP.IsHosting || Find.Targeter == null || Find.Targeter.IsTargeting) return;
            if (activeOpen == null && TargeterQueue.Count > 0) activeOpen = TargeterQueue.Dequeue();
            activeOpen?.Invoke();
        }

        private static bool PreOnArrived(WorldObject __instance, Map map)
        {
            if (!MP.IsInMultiplayer || __instance == null || map == null) return true;
            if (PendingStrikes.ContainsKey(__instance.ID) || ResolvedStrikes.Contains(__instance.ID)) return false;

            var cfg = fConfig?.GetValue(__instance);
            if (cfg == null || pPlayerChoosesTarget == null || !(bool)pPlayerChoosesTarget.GetValue(cfg)) return true;
            var st = pStateProp != null ? pStateProp.GetValue(__instance) : fState?.GetValue(__instance);
            bool jamDenied = st != null && ((pJamDenied != null && (bool)pJamDenied.GetValue(st)) || (fJamDenied != null && (bool)fJamDenied.GetValue(st)));
            if (jamDenied) return true;

            if (mReportStrike != null && strikeOutcomeT != null)
                mReportStrike.Invoke(__instance, new[] { Enum.Parse(strikeOutcomeT, "Arrived") });

            var mapFaction = map.Parent?.Faction;
            if (mapFaction != null && !mapFaction.IsPlayer && mapFaction.RelationKindWith(Faction.OfPlayer) != FactionRelationKind.Hostile)
                mapFaction.TryAffectGoodwillWith(Faction.OfPlayer, mapFaction.GoodwillToMakeHostile(Faction.OfPlayer));

            if (timersT != null && fTimersDict != null)
            {
                var comp = Current.Game?.GetComponent(timersT);
                if (comp != null && fTimersDict.GetValue(comp) is IDictionary dict)
                    dict[map] = Find.TickManager.TicksGame + 120000;
            }

            var incomingDef = pIncomingThingDef.GetValue(__instance) as ThingDef;
            var group = pMirvWarheadGroup?.GetValue(__instance);
            if (group != null)
            {
                if (mHasAim != null && (bool)mHasAim.Invoke(group, new object[] { map }))
                {
                    var aimCell = (IntVec3)fAimCell.GetValue(group);
                    mSpawnIncoming.Invoke(__instance, new object[] { incomingDef, aimCell, map, false });
                    __instance.Destroy();
                    return false;
                }
                if (fAimPending != null && (bool)fAimPending.GetValue(group))
                {
                    fWaitingForAim?.SetValue(__instance, true);
                    fWaitMap?.SetValue(__instance, map);
                    fWaitStartTick?.SetValue(__instance, Find.TickManager.TicksGame);
                    return false;
                }
                fAimPending?.SetValue(group, true);
                fAimMap?.SetValue(group, map);
            }

            // Keep missile alive until SyncMissileAim executes so mid-targeting reload/rejoin never loses the strike.
            int missileId = __instance.ID;
            PendingStrikes[missileId] = __instance;

            // Only host opens the targeter (Faction.OfPlayer is shared in sim, so faction checks open on every peer).
            // Never open BeginTargeting inside another targeter callback; enqueue and drain from UIRoot_Play.UIRootUpdate.
            if (MP.IsHosting)
            {
                bool penetrates = pPenetratesThickRoof != null && (bool)pPenetratesThickRoof.GetValue(cfg);
                TargeterQueue.Enqueue(() =>
                {
                    if (!PendingStrikes.ContainsKey(missileId) || !Find.Maps.Contains(map))
                    {
                        activeOpen = null;
                        return;
                    }
                    bool launched = false;
                    if (Find.CurrentMap == map)
                        CameraJumper.TryJump(Find.CameraDriver.MapPosition, map, CameraJumper.MovementMode.Cut);
                    else
                        CameraJumper.TryJump(map.Center, map, CameraJumper.MovementMode.Cut);

                    Find.Targeter.BeginTargeting(new TargetingParameters
                    {
                        canTargetLocations = true,
                        canTargetItems = false,
                        validator = t => penetrates || mUnderThickRoof == null || !(bool)mUnderThickRoof.Invoke(null, new object[] { t.Cell, map })
                    }, t =>
                    {
                        launched = true;
                        activeOpen = null;
                        SyncMissileAim(missileId, map, t.Cell);
                    }, null, null, null, () =>
                    {
                        activeOpen = null;
                        if (!launched) SyncMissileAim(missileId, map, map.Center);
                    }, null, playSoundOnAction: true);
                });
            }
            return false;
        }

        private static void SyncMissileAim(int missileId, Map map, IntVec3 cell)
        {
            if (map == null || !Find.Maps.Contains(map)) return;
            if (!ResolvedStrikes.Add(missileId)) return;
            if (!PendingStrikes.TryGetValue(missileId, out var missile) || missile == null) return;
            PendingStrikes.Remove(missileId);

            var incomingDef = pIncomingThingDef.GetValue(missile) as ThingDef;
            var group = pMirvWarheadGroup?.GetValue(missile);
            if (group != null && mSetAim != null)
                mSetAim.Invoke(group, new object[] { map, cell, false });
            mSpawnIncoming.Invoke(missile, new object[] { incomingDef, cell, map, false });
            if (!missile.Destroyed) missile.Destroy();
        }
    }

    // =========================================================================
    // P0 #4. EBSG Framework (ebsg.framework)
    //        CompAbilityEffect_Launch.Apply opens Dialog_NodeTree even when cast
    //        from a caravan (MapContext == null), bypassing MP17 PersistentDialogs.
    // =========================================================================
    [MpCompatFor("ebsg.framework")]
    internal class ProactiveW2_EbsgLaunch
    {
        private const string Tag = "[MPCompat - ProactiveW2 EBSG Launch] ";
        private static readonly HashSet<long> ResolvedCasts = new();
        private static Type launchT;
        private static MethodInfo mDropOptions, mTryLaunch, mRefund;

        public ProactiveW2_EbsgLaunch(ModContentPack mod)
        {
            try
            {
                launchT = AccessTools.TypeByName("EBSGFramework.CompAbilityEffect_Launch");
                if (launchT == null) return;
                mDropOptions = AccessTools.DeclaredMethod(launchT, "DropOptions");
                mTryLaunch = AccessTools.DeclaredMethod(launchT, "TryLaunch");
                var utilT = AccessTools.TypeByName("EBSGFramework.EBSGUtilities");
                mRefund = utilT == null ? null : AccessTools.Method(utilT, "Refund", new[] { typeof(Ability) });
                var mApply = AccessTools.DeclaredMethod(launchT, "Apply", new[] { typeof(GlobalTargetInfo) });
                if (mApply == null || mDropOptions == null || mTryLaunch == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_EbsgLaunch);
                MP.RegisterSyncMethod(me, nameof(SyncEbsgLaunchChoice)).CancelIfAnyArgNull();
                h.Patch(mApply, prefix: new HarmonyMethod(me, nameof(PreApply)) { priority = Priority.First });
                h.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), postfix: new HarmonyMethod(me, nameof(ClearCaches)));
                Log.Message($"{Tag}Patched CompAbilityEffect_Launch.Apply world-level synced choice.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void ClearCaches() => ResolvedCasts.Clear();

        private static Action<PlanetTile, TransportersArrivalAction> MakeTryLaunchDelegate(CompAbilityEffect comp)
        {
            return (dest, act) => mTryLaunch.Invoke(comp, new object[] { dest, act });
        }

        private static bool PreApply(CompAbilityEffect __instance, GlobalTargetInfo target)
        {
            if (!MP.IsInMultiplayer || __instance?.parent?.pawn == null) return true;
            // Map casts run in a tick and are already handled by MP17 PersistentDialogs (MapContext != null).
            // Only intercept caravan casts where MapHeld == null (MapContext == null).
            if (__instance.parent.pawn.MapHeld != null) return true;
            var diaNode = mDropOptions.Invoke(__instance, new object[] { target.Tile, MakeTryLaunchDelegate(__instance) }) as DiaNode;
            if (diaNode == null) return true;

            if (diaNode.options.Count <= 1)
            {
                mRefund?.Invoke(null, new object[] { __instance.parent });
                return false;
            }
            if (!Find.WorldObjects.ObjectsAt(target.Tile).Any() && target.Tile.LayerDef.canFormCaravans)
            {
                diaNode.options[0].action?.Invoke();
                return false;
            }

            // World-level synced choice: only issuing player sees the dialog; chosen (optIdx, subIdx) executes once on all peers.
            if (MP.IsExecutingSyncCommandIssuedBySelf)
            {
                var pawn = __instance.parent.pawn;
                var abDef = __instance.parent.def;
                var destTile = target.Tile;
                long castKey = ((long)pawn.thingIDNumber << 32) ^ (uint)Find.TickManager.TicksGame;
                for (int i = 0; i < diaNode.options.Count; i++)
                {
                    int optIdx = i;
                    var opt = diaNode.options[i];
                    if (opt.link != null && opt.link.options != null)
                    {
                        for (int j = 0; j < opt.link.options.Count; j++)
                        {
                            int subIdx = j;
                            var sub = opt.link.options[j];
                            if (sub.action != null)
                                sub.action = () => SyncEbsgLaunchChoice(pawn, abDef, destTile, optIdx, subIdx, castKey);
                        }
                    }
                    else if (opt.action != null)
                    {
                        opt.action = () => SyncEbsgLaunchChoice(pawn, abDef, destTile, optIdx, -1, castKey);
                    }
                }
                Find.WindowStack.Add(new Dialog_NodeTree(diaNode));
            }
            return false;
        }

        private static void SyncEbsgLaunchChoice(Pawn pawn, AbilityDef abDef, PlanetTile destTile, int optIdx, int subIdx, long castKey)
        {
            if (pawn == null || pawn.Destroyed || abDef == null) return;
            if (!ResolvedCasts.Add(castKey)) return;
            var ability = pawn.abilities?.GetAbility(abDef);
            var comp = ability?.comps?.FirstOrDefault(c => launchT.IsInstanceOfType(c)) as CompAbilityEffect;
            if (comp == null) return;

            var diaNode = mDropOptions.Invoke(comp, new object[] { destTile, MakeTryLaunchDelegate(comp) }) as DiaNode;
            if (diaNode == null || optIdx < 0 || optIdx >= diaNode.options.Count)
            {
                mRefund?.Invoke(null, new object[] { ability });
                return;
            }
            var opt = diaNode.options[optIdx];
            if (subIdx >= 0)
            {
                if (opt.link?.options != null && subIdx < opt.link.options.Count)
                    opt.link.options[subIdx].action?.Invoke();
                else
                    mRefund?.Invoke(null, new object[] { ability });
            }
            else
            {
                opt.action?.Invoke();
            }
        }
    }

    // =========================================================================
    // P0 #5. Smarter Visitors (mlie.smartervisitors)
    //        Trigger_TicksPassed_ActivateOn opens unsynced 3-button modal in sim,
    //        hashes lord.GetHashCode() + reasons.RawText.GetHashCode(), and reads
    //        per-PC Settings.CheckForDanger.
    // =========================================================================
    [MpCompatFor("mlie.smartervisitors")]
    internal class ProactiveW2_SmarterVisitors
    {
        private const string Tag = "[MPCompat - ProactiveW2 SmarterVisitors] ";
        private static readonly HashSet<long> PendingPrompts = new();
        private static readonly HashSet<long> ResolvedDecisions = new();
        private static Type svType, compType, triggerPatchT;
        private static FieldInfo fTimeToLeaveLords, fLordReasonHashes, fLordDelaysDict;
        private static MethodInfo mGetDelayValue, mSetDelayValue, mCheckCanGo, mCheckTime, mCheckHealth;

        public ProactiveW2_SmarterVisitors(ModContentPack mod)
        {
            try
            {
                svType = AccessTools.TypeByName("SmarterVisitors.SmarterVisitors");
                compType = AccessTools.TypeByName("SmarterVisitors.GameComponent_ApprovedLords");
                triggerPatchT = AccessTools.TypeByName("SmarterVisitors.Trigger_TicksPassed_ActivateOn");
                if (svType == null || compType == null || triggerPatchT == null) return;

                fTimeToLeaveLords = AccessTools.Field(svType, "TimeToLeaveLords");
                fLordReasonHashes = AccessTools.Field(compType, "LordReasonHashes");
                fLordDelaysDict = AccessTools.Field(compType, "LordDelaysDictionary");
                mGetDelayValue = AccessTools.Method(svType, "GetDelayValue", new[] { typeof(Lord) });
                mSetDelayValue = AccessTools.Method(svType, "SetDelayValue", new[] { typeof(Lord), typeof(int) });
                mCheckCanGo = AccessTools.Method(svType, "CheckCanGo");
                mCheckTime = AccessTools.Method(svType, "CheckIfOkTimeOfDay", new[] { typeof(Lord) });
                mCheckHealth = AccessTools.Method(svType, "CheckIfOkHealth", new[] { typeof(Lord) });

                var mPre = AccessTools.DeclaredMethod(triggerPatchT, "Prefix");
                if (mPre == null || mCheckCanGo == null || mSetDelayValue == null || mGetDelayValue == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_SmarterVisitors);
                MP.RegisterSyncMethod(me, nameof(SyncVisitorDecision));
                h.Patch(mPre, prefix: new HarmonyMethod(me, nameof(PreActivateOnPatch)) { priority = Priority.First });
                h.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), postfix: new HarmonyMethod(me, nameof(ClearCaches)));
                Log.Message($"{Tag}Patched Trigger_TicksPassed_ActivateOn deterministic hash & synced decision.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void ClearCaches() { PendingPrompts.Clear(); ResolvedDecisions.Clear(); }

        private static long StableKey(Lord lord, string rawReason)
        {
            return ((long)lord.loadID << 32) ^ (uint)GenText.StableStringHash(rawReason ?? "");
        }

        private static bool PreActivateOnPatch(object[] __args, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            // __args = [ref Trigger_TicksPassed __instance, Lord lord, TriggerSignal signal, ref bool activateResult]
            // __result = return value of SmarterVisitors.Trigger_TicksPassed_ActivateOn.Prefix (true = run vanilla ActivateOn)
            if (__args == null || __args.Length < 4 || __args[0] is not Trigger_TicksPassed trig) return true;
            var lord = __args[1] as Lord;
            var signal = __args[2] is TriggerSignal sig ? sig : default;

            var ttl = fTimeToLeaveLords?.GetValue(null) as List<Lord>;
            if (ttl != null && lord != null && ttl.Contains(lord))
            {
                __args[3] = true;
                __result = false;
                return false;
            }
            __args[3] = false;
            if (signal.type != TriggerSignalType.Tick)
            {
                __result = false;
                return false;
            }
            if (lord == null || lord.LordJob == null || !lord.LordJob.GetType().Name.EndsWith("LordJob_VisitColony"))
            {
                __result = true; // let vanilla Trigger_TicksPassed.ActivateOn run
                return false;
            }
            if (!(trig.data is TriggerData_TicksPassed))
                BackCompatibility.TriggerDataTicksPassedNull(trig);

            var comp = Current.Game?.GetComponent(compType);
            if (comp == null)
            {
                __result = true;
                return false;
            }
            var hashes = fLordReasonHashes.GetValue(comp) as List<long>;
            if (hashes == null)
            {
                hashes = new List<long>();
                fLordReasonHashes.SetValue(comp, hashes);
            }
            var data = trig.Data;
            int delayValue = (int)mGetDelayValue.Invoke(null, new object[] { lord });
            if (data.ticksPassed > trig.duration + 2500 && delayValue > 0)
                trig.duration += delayValue;
            if (data.ticksPassed > trig.duration)
            {
                __args[3] = true;
                __result = false;
                return false;
            }
            data.ticksPassed++;
            if (data.ticksPassed <= trig.duration)
            {
                __result = false;
                return false;
            }

            object[] checkArgs = new object[] { lord.Map, lord.faction, null };
            bool canGo = (bool)mCheckCanGo.Invoke(null, checkArgs);
            TaggedString reasons = checkArgs[2] is TaggedString ts ? ts : default;
            if (canGo)
            {
                bool okTime = mCheckTime == null || (bool)mCheckTime.Invoke(null, new object[] { lord });
                bool okHealth = mCheckHealth == null || (bool)mCheckHealth.Invoke(null, new object[] { lord });
                if (!okTime || !okHealth)
                {
                    trig.duration += 2500;
                    __result = false;
                    return false;
                }
                __args[3] = true;
                __result = false;
                return false;
            }

            long stableId = StableKey(lord, reasons.RawText);
            if (hashes.Contains(stableId))
            {
                __args[3] = true;
                __result = false;
                return false;
            }

            // Hold ticksPassed below duration deterministically on all peers while awaiting host's choice
            // (otherwise next tick hits ticksPassed > duration and leaves immediately because MP ignores forcePause).
            data.ticksPassed = Math.Max(0, trig.duration - 250);
            long decisionKey = stableId ^ ((long)trig.duration << 17);

            // Show prompt only on host (Faction.OfPlayer in sim is shared across co-op peers).
            if (MP.IsHosting && PendingPrompts.Add(decisionKey))
            {
                int mapId = lord.Map?.uniqueID ?? -1;
                int lordId = lord.loadID;
                var win = new Dialog_MessageBox(
                    "SV.VisitorsLeaving".Translate(reasons),
                    "SV.Allow".Translate(), () => SyncVisitorDecision(mapId, lordId, stableId, decisionKey, 1),
                    "SV.Deny".Translate(), () => SyncVisitorDecision(mapId, lordId, stableId, decisionKey, 2),
                    "SV.VisitorsLeavingTitle".Translate(lord.faction))
                {
                    buttonCAction = () => SyncVisitorDecision(mapId, lordId, stableId, decisionKey, 3),
                    buttonCText = "SV.WaitALittle".Translate(),
                    closeOnCancel = false
                };
                Find.WindowStack.Add(win);
            }
            __result = false;
            return false;
        }

        private static void SyncVisitorDecision(int mapId, int lordLoadId, long stableId, long decisionKey, int choice)
        {
            PendingPrompts.Remove(decisionKey);
            if (!ResolvedDecisions.Add(decisionKey)) return;
            var map = Find.Maps?.FirstOrDefault(m => m.uniqueID == mapId);
            var lord = map?.lordManager?.lords?.FirstOrDefault(l => l.loadID == lordLoadId);
            var comp = Current.Game?.GetComponent(compType);
            if (lord == null || comp == null) return;

            var hashes = fLordReasonHashes.GetValue(comp) as List<long>;
            if (hashes == null)
            {
                hashes = new List<long>();
                fLordReasonHashes.SetValue(comp, hashes);
            }

            Trigger_TicksPassed trig = null;
            if (lord.Graph?.transitions != null)
            {
                foreach (var tr in lord.Graph.transitions)
                {
                    if (tr?.triggers == null) continue;
                    foreach (var t in tr.triggers)
                    {
                        if (t is Trigger_TicksPassed tp) { trig = tp; break; }
                    }
                    if (trig != null) break;
                }
            }

            if (choice == 1) // Allow (+60000)
            {
                if (trig != null) trig.duration += 60000;
                mSetDelayValue.Invoke(null, new object[] { lord, 60000 });
            }
            else if (choice == 3) // Wait (+2500)
            {
                if (trig != null) trig.duration += 2500;
                mSetDelayValue.Invoke(null, new object[] { lord, 2500 });
            }
            else if (choice == 2) // Deny (leave now)
            {
                if (!hashes.Contains(stableId)) hashes.Add(stableId);
                if (fLordDelaysDict?.GetValue(comp) is IDictionary dict && dict.Contains(lord))
                    dict.Remove(lord);
                var ttl = fTimeToLeaveLords?.GetValue(null) as List<Lord>;
                if (ttl != null && !ttl.Contains(lord)) ttl.Add(lord);
            }
        }
    }

    // =========================================================================
    // P0 #6. VFE Classical No Auto Research (machado.vfeclassicalnoautoresearch)
    //        AutoResearchToggle.DrawToggle writes local Settings.AutoResearchEnabled
    //        which Profectus_TickLong_Patch reads in simulation.
    //        Keep session value in saved game state; never overwrite peer XML via Write().
    // =========================================================================
    [MpCompatFor("machado.vfeclassicalnoautoresearch")]
    internal class ProactiveW2_VfeClassicalNoAutoResearch
    {
        private const string Tag = "[MPCompat - ProactiveW2 VFEClassicalNoAutoResearch] ";
        private static bool sessionAutoResearch = true;
        private static bool hasSessionValue;
        private static PropertyInfo pSettings;
        private static FieldInfo fAutoResearchEnabled, fIconFull, fIconEmpty;

        public ProactiveW2_VfeClassicalNoAutoResearch(ModContentPack mod)
        {
            try
            {
                var modT = AccessTools.TypeByName("VFEClassicalNoAutoResearch.PatchMod");
                var setT = AccessTools.TypeByName("VFEClassicalNoAutoResearch.Settings");
                var togT = AccessTools.TypeByName("VFEClassicalNoAutoResearch.AutoResearchToggle");
                var tickT = AccessTools.TypeByName("VFEClassicalNoAutoResearch.HarmonyPatches.VFEC.Profectus_TickLong_Patch");
                if (modT == null || setT == null || togT == null) return;

                pSettings = AccessTools.Property(modT, "Settings");
                fAutoResearchEnabled = AccessTools.Field(setT, "AutoResearchEnabled");
                fIconFull = AccessTools.Field(togT, "IconFull");
                fIconEmpty = AccessTools.Field(togT, "IconEmpty");
                var mDraw = AccessTools.DeclaredMethod(togT, "DrawToggle", new[] { typeof(WidgetRow) });
                var mTickPre = tickT == null ? null : AccessTools.DeclaredMethod(tickT, "Prefix");
                if (pSettings == null || fAutoResearchEnabled == null || mDraw == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_VfeClassicalNoAutoResearch);
                MP.RegisterSyncMethod(me, nameof(SyncSetAutoResearch));
                h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreDrawToggle)) { priority = Priority.First });
                if (mTickPre != null)
                    h.Patch(mTickPre, prefix: new HarmonyMethod(me, nameof(PreTickSyncSetting)) { priority = Priority.First });
                h.Patch(AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"), postfix: new HarmonyMethod(me, nameof(PostGameExposeData)));
                h.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), postfix: new HarmonyMethod(me, nameof(PostFinalizeInit)));
                Log.Message($"{Tag}Patched AutoResearchToggle & Profectus_TickLong_Patch session sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostFinalizeInit()
        {
            if (!MP.IsInMultiplayer) { hasSessionValue = false; return; }
            if (!hasSessionValue)
            {
                var s = pSettings.GetValue(null);
                sessionAutoResearch = s != null && (bool)fAutoResearchEnabled.GetValue(s);
                hasSessionValue = true;
            }
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.Saving && !hasSessionValue)
            {
                var s = pSettings?.GetValue(null);
                if (s != null) { sessionAutoResearch = (bool)fAutoResearchEnabled.GetValue(s); hasSessionValue = true; }
            }
            Scribe_Values.Look(ref sessionAutoResearch, "MPCompat_VFEClassical_AutoResearchEnabled", true);
            Scribe_Values.Look(ref hasSessionValue, "MPCompat_VFEClassical_HasSessionValue", false);
            if (Scribe.mode == LoadSaveMode.LoadingVars && hasSessionValue)
            {
                var s = pSettings?.GetValue(null);
                if (s != null) fAutoResearchEnabled.SetValue(s, sessionAutoResearch);
            }
        }

        private static void PreTickSyncSetting()
        {
            if (!MP.IsInMultiplayer || !hasSessionValue) return;
            var s = pSettings.GetValue(null);
            if (s != null) fAutoResearchEnabled.SetValue(s, sessionAutoResearch);
        }

        private static bool PreDrawToggle(WidgetRow row)
        {
            if (!MP.IsInMultiplayer) return true;
            if (!hasSessionValue) PostFinalizeInit();
            bool toggleable = sessionAutoResearch;
            bool before = toggleable;
            var tex = (toggleable ? fIconFull?.GetValue(null) : fIconEmpty?.GetValue(null)) as Texture2D;
            row.ToggleableIcon(ref toggleable, tex, "VFEC_NAR_ToggleTip".Translate());
            if (toggleable != before)
                SyncSetAutoResearch(toggleable);
            return false;
        }

        private static void SyncSetAutoResearch(bool enabled)
        {
            sessionAutoResearch = enabled;
            hasSessionValue = true;
            var s = pSettings.GetValue(null);
            if (s != null) fAutoResearchEnabled.SetValue(s, enabled);
        }
    }

    // =========================================================================
    // P0 #7–#9. Ferny Storyteller Settings (ChesterChoose, RominaReady, VictorVeto)
    //           In-game Dialog_*Settings writes ModSettings read in Storyteller.TryFire.
    //           Host-only edit in MP; broadcast full snapshot on dialog PostClose
    //           without overwriting peer local XML; persist in Game.ExposeData for rejoin.
    // =========================================================================
    [MpCompatFor("ferny.chesterchoose")]
    internal class ProactiveW2_ChesterSettings
    {
        private const string Tag = "[MPCompat - ProactiveW2 ChesterSettings] ";
        private static FieldInfo fSettings;
        private static Type setT, dlgType;
        private static readonly string[] BoolFields =
        {
            "drawBadEvents", "drawOtherEvents", "badEventsInAllHands", "randomDeck",
            "allowSameEventTwice", "allowRedraws", "blindDraws", "showEventPointScores", "allowRedrawingBlindDraws"
        };
        private static readonly string[] IntFields = { "cardDrawAmount", "redrawAmount", "blindDrawAmount" };
        private static bool[] savedBools, draftBools;
        private static int[] savedInts, draftInts;
        private static bool hasSession, hasDraft;

        public ProactiveW2_ChesterSettings(ModContentPack mod)
        {
            try
            {
                var modT = AccessTools.TypeByName("ChesterChoose.ChesterChooseMod");
                dlgType = AccessTools.TypeByName("ChesterChoose.Dialog_ChesterSettings");
                setT = AccessTools.TypeByName("ChesterChoose.ChesterChooseSettings");
                if (modT == null || dlgType == null || setT == null) return;
                fSettings = AccessTools.Field(modT, "settings");
                if (fSettings == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_ChesterSettings);
                MP.RegisterSyncMethod(me, nameof(SyncSnapshot));
                h.Patch(AccessTools.DeclaredMethod(dlgType, "DoWindowContents"),
                    prefix: new HarmonyMethod(me, nameof(PreDialogDraw)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(me, nameof(FinDialogDraw)));
                h.Patch(AccessTools.DeclaredMethod(typeof(Window), nameof(Window.PostClose)), postfix: new HarmonyMethod(me, nameof(PostDialogClose)));
                h.Patch(AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"), postfix: new HarmonyMethod(me, nameof(PostGameExposeData)));
                Log.Message($"{Tag}Patched Dialog_ChesterSettings draft-isolated host sync & rejoin persistence.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void CaptureLive(out bool[] bs, out int[] isArr)
        {
            var s = fSettings?.GetValue(null);
            bs = new bool[BoolFields.Length];
            isArr = new int[IntFields.Length];
            if (s == null) return;
            for (int i = 0; i < BoolFields.Length; i++) bs[i] = (bool)AccessTools.Field(setT, BoolFields[i]).GetValue(s);
            for (int i = 0; i < IntFields.Length; i++) isArr[i] = (int)AccessTools.Field(setT, IntFields[i]).GetValue(s);
        }

        private static void WriteToLive(bool[] bs, int[] isArr)
        {
            var s = fSettings?.GetValue(null);
            if (s == null || bs == null || isArr == null) return;
            for (int i = 0; i < BoolFields.Length; i++) AccessTools.Field(setT, BoolFields[i]).SetValue(s, bs[i]);
            for (int i = 0; i < IntFields.Length; i++) AccessTools.Field(setT, IntFields[i]).SetValue(s, isArr[i]);
        }

        private static bool PreDialogDraw(Window __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer) return true;
            if (!MP.IsHosting)
            {
                Messages.Message("Storyteller settings can only be changed by the host in multiplayer.", MessageTypeDefOf.RejectInput, historical: false);
                __instance.Close(false);
                return false;
            }
            if (!hasSession) { CaptureLive(out savedBools, out savedInts); hasSession = true; }
            if (!hasDraft) { draftBools = (bool[])savedBools.Clone(); draftInts = (int[])savedInts.Clone(); hasDraft = true; }
            WriteToLive(draftBools, draftInts);
            __state = true;
            return true;
        }

        private static void FinDialogDraw(bool __state)
        {
            if (!__state) return;
            CaptureLive(out draftBools, out draftInts);
            WriteToLive(savedBools, savedInts);
        }

        private static void PostDialogClose(Window __instance)
        {
            if (__instance == null || __instance.GetType() != dlgType) return;
            if (!MP.IsInMultiplayer || !MP.IsHosting || !hasDraft) return;
            int mask = 0;
            for (int i = 0; i < BoolFields.Length; i++) if (draftBools[i]) mask |= (1 << i);
            int i0 = draftInts[0], i1 = draftInts[1], i2 = draftInts[2];
            hasDraft = false;
            SyncSnapshot(mask, i0, i1, i2);
        }

        private static void SyncSnapshot(int boolMask, int cardDraw, int redraw, int blindDraw)
        {
            savedBools = new bool[BoolFields.Length];
            for (int i = 0; i < BoolFields.Length; i++) savedBools[i] = (boolMask & (1 << i)) != 0;
            savedInts = new[] { cardDraw, redraw, blindDraw };
            hasSession = true;
            WriteToLive(savedBools, savedInts);
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.Saving && !hasSession) { CaptureLive(out savedBools, out savedInts); hasSession = true; }
            Scribe_Values.Look(ref hasSession, "MPCompat_Chester_HasSession", false);
            int mask = 0, i0 = 3, i1 = 1, i2 = 1;
            if (Scribe.mode == LoadSaveMode.Saving && hasSession && savedBools != null && savedInts != null)
            {
                for (int i = 0; i < BoolFields.Length; i++) if (savedBools[i]) mask |= (1 << i);
                i0 = savedInts[0]; i1 = savedInts[1]; i2 = savedInts[2];
            }
            Scribe_Values.Look(ref mask, "MPCompat_Chester_BoolMask", 0);
            Scribe_Values.Look(ref i0, "MPCompat_Chester_I0", 3);
            Scribe_Values.Look(ref i1, "MPCompat_Chester_I1", 1);
            Scribe_Values.Look(ref i2, "MPCompat_Chester_I2", 1);
            if (Scribe.mode == LoadSaveMode.LoadingVars && hasSession)
            {
                savedBools = new bool[BoolFields.Length];
                for (int i = 0; i < BoolFields.Length; i++) savedBools[i] = (mask & (1 << i)) != 0;
                savedInts = new[] { i0, i1, i2 };
                hasDraft = false;
                WriteToLive(savedBools, savedInts);
            }
        }
    }

    [MpCompatFor("ferny.rominaready")]
    internal class ProactiveW2_RominaSettings
    {
        private const string Tag = "[MPCompat - ProactiveW2 RominaSettings] ";
        private static FieldInfo fSettings;
        private static Type setT, dlgType;
        private static bool hasSession, hasDraft, b0, b1, b2, d0, d1, d2;

        public ProactiveW2_RominaSettings(ModContentPack mod)
        {
            try
            {
                var modT = AccessTools.TypeByName("RominaReady.RominaReadyMod");
                dlgType = AccessTools.TypeByName("RominaReady.Dialog_RominaReadySettings");
                setT = AccessTools.TypeByName("RominaReady.RominaReadySettings");
                if (modT == null || dlgType == null || setT == null) return;
                fSettings = AccessTools.Field(modT, "settings");
                if (fSettings == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_RominaSettings);
                MP.RegisterSyncMethod(me, nameof(SyncSnapshot));
                h.Patch(AccessTools.DeclaredMethod(dlgType, "DoWindowContents"),
                    prefix: new HarmonyMethod(me, nameof(PreDialogDraw)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(me, nameof(FinDialogDraw)));
                h.Patch(AccessTools.DeclaredMethod(typeof(Window), nameof(Window.PostClose)), postfix: new HarmonyMethod(me, nameof(PostDialogClose)));
                h.Patch(AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"), postfix: new HarmonyMethod(me, nameof(PostGameExposeData)));
                Log.Message($"{Tag}Patched Dialog_RominaReadySettings draft-isolated host sync & rejoin persistence.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void CaptureLive(out bool x0, out bool x1, out bool x2)
        {
            var s = fSettings?.GetValue(null);
            x0 = s != null && (bool)AccessTools.Field(setT, "allowSmallThreats").GetValue(s);
            x1 = s != null && (bool)AccessTools.Field(setT, "pauseButtonStyle").GetValue(s);
            x2 = s != null && (bool)AccessTools.Field(setT, "randomStyleEvents").GetValue(s);
        }

        private static void WriteToLive(bool x0, bool x1, bool x2)
        {
            var s = fSettings?.GetValue(null);
            if (s == null) return;
            AccessTools.Field(setT, "allowSmallThreats").SetValue(s, x0);
            AccessTools.Field(setT, "pauseButtonStyle").SetValue(s, x1);
            AccessTools.Field(setT, "randomStyleEvents").SetValue(s, x2);
        }

        private static bool PreDialogDraw(Window __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer) return true;
            if (!MP.IsHosting)
            {
                Messages.Message("Storyteller settings can only be changed by the host in multiplayer.", MessageTypeDefOf.RejectInput, historical: false);
                __instance.Close(false);
                return false;
            }
            if (!hasSession) { CaptureLive(out b0, out b1, out b2); hasSession = true; }
            if (!hasDraft) { d0 = b0; d1 = b1; d2 = b2; hasDraft = true; }
            WriteToLive(d0, d1, d2);
            __state = true;
            return true;
        }

        private static void FinDialogDraw(bool __state)
        {
            if (!__state) return;
            CaptureLive(out d0, out d1, out d2);
            WriteToLive(b0, b1, b2);
        }

        private static void PostDialogClose(Window __instance)
        {
            if (__instance == null || __instance.GetType() != dlgType) return;
            if (!MP.IsInMultiplayer || !MP.IsHosting || !hasDraft) return;
            bool c0 = d0, c1 = d1, c2 = d2;
            hasDraft = false;
            SyncSnapshot(c0, c1, c2);
        }

        private static void SyncSnapshot(bool allowSmall, bool pauseStyle, bool randomStyle)
        {
            b0 = allowSmall; b1 = pauseStyle; b2 = randomStyle; hasSession = true;
            WriteToLive(b0, b1, b2);
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.Saving && !hasSession) { CaptureLive(out b0, out b1, out b2); hasSession = true; }
            Scribe_Values.Look(ref hasSession, "MPCompat_Romina_HasSession", false);
            Scribe_Values.Look(ref b0, "MPCompat_Romina_B0", false);
            Scribe_Values.Look(ref b1, "MPCompat_Romina_B1", false);
            Scribe_Values.Look(ref b2, "MPCompat_Romina_B2", false);
            if (Scribe.mode == LoadSaveMode.LoadingVars && hasSession) { hasDraft = false; WriteToLive(b0, b1, b2); }
        }
    }

    [MpCompatFor("ferny.victorveto")]
    internal class ProactiveW2_VictorSettings
    {
        private const string Tag = "[MPCompat - ProactiveW2 VictorSettings] ";
        private static FieldInfo fSettings;
        private static Type setT, dlgType;
        private static bool hasSession, hasDraft, b0, b1, b2, b3, b4, db0, db1, db2, db3, db4;
        private static float f0 = 0.5f, f1 = 0.5f, f2 = 0.5f, df0 = 0.5f, df1 = 0.5f, df2 = 0.5f;

        public ProactiveW2_VictorSettings(ModContentPack mod)
        {
            try
            {
                var modT = AccessTools.TypeByName("VictorVeto.VictorVetoMod");
                dlgType = AccessTools.TypeByName("VictorVeto.Dialog_VictorVetoSettings");
                setT = AccessTools.TypeByName("VictorVeto.VictorVetoSettings");
                if (modT == null || dlgType == null || setT == null) return;
                fSettings = AccessTools.Field(modT, "settings");
                if (fSettings == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_VictorSettings);
                MP.RegisterSyncMethod(me, nameof(SyncSnapshot));
                h.Patch(AccessTools.DeclaredMethod(dlgType, "DoWindowContents"),
                    prefix: new HarmonyMethod(me, nameof(PreDialogDraw)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(me, nameof(FinDialogDraw)));
                h.Patch(AccessTools.DeclaredMethod(typeof(Window), nameof(Window.PostClose)), postfix: new HarmonyMethod(me, nameof(PostDialogClose)));
                h.Patch(AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"), postfix: new HarmonyMethod(me, nameof(PostGameExposeData)));
                Log.Message($"{Tag}Patched Dialog_VictorVetoSettings draft-isolated host sync & rejoin persistence.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void CaptureLive(out bool x0, out bool x1, out bool x2, out float y0, out bool x3, out float y1, out bool x4, out float y2)
        {
            var s = fSettings?.GetValue(null);
            x0 = s == null || (bool)AccessTools.Field(setT, "allowPassingBadEvents").GetValue(s);
            x1 = s != null && (bool)AccessTools.Field(setT, "allowPassingOtherEvents").GetValue(s);
            x2 = s != null && (bool)AccessTools.Field(setT, "revengeMode").GetValue(s);
            y0 = s == null ? 0.5f : (float)AccessTools.Field(setT, "revengeChance").GetValue(s);
            x3 = s != null && (bool)AccessTools.Field(setT, "furyMode").GetValue(s);
            y1 = s == null ? 0.5f : (float)AccessTools.Field(setT, "furyChance").GetValue(s);
            x4 = s != null && (bool)AccessTools.Field(setT, "stackMode").GetValue(s);
            y2 = s == null ? 0.5f : (float)AccessTools.Field(setT, "stackChance").GetValue(s);
        }

        private static void WriteToLive(bool x0, bool x1, bool x2, float y0, bool x3, float y1, bool x4, float y2)
        {
            var s = fSettings?.GetValue(null);
            if (s == null) return;
            AccessTools.Field(setT, "allowPassingBadEvents").SetValue(s, x0);
            AccessTools.Field(setT, "allowPassingOtherEvents").SetValue(s, x1);
            AccessTools.Field(setT, "revengeMode").SetValue(s, x2);
            AccessTools.Field(setT, "revengeChance").SetValue(s, y0);
            AccessTools.Field(setT, "furyMode").SetValue(s, x3);
            AccessTools.Field(setT, "furyChance").SetValue(s, y1);
            AccessTools.Field(setT, "stackMode").SetValue(s, x4);
            AccessTools.Field(setT, "stackChance").SetValue(s, y2);
        }

        private static bool PreDialogDraw(Window __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer) return true;
            if (!MP.IsHosting)
            {
                Messages.Message("Storyteller settings can only be changed by the host in multiplayer.", MessageTypeDefOf.RejectInput, historical: false);
                __instance.Close(false);
                return false;
            }
            if (!hasSession) { CaptureLive(out b0, out b1, out b2, out f0, out b3, out f1, out b4, out f2); hasSession = true; }
            if (!hasDraft) { db0 = b0; db1 = b1; db2 = b2; df0 = f0; db3 = b3; df1 = f1; db4 = b4; df2 = f2; hasDraft = true; }
            WriteToLive(db0, db1, db2, df0, db3, df1, db4, df2);
            __state = true;
            return true;
        }

        private static void FinDialogDraw(bool __state)
        {
            if (!__state) return;
            CaptureLive(out db0, out db1, out db2, out df0, out db3, out df1, out db4, out df2);
            WriteToLive(b0, b1, b2, f0, b3, f1, b4, f2);
        }

        private static void PostDialogClose(Window __instance)
        {
            if (__instance == null || __instance.GetType() != dlgType) return;
            if (!MP.IsInMultiplayer || !MP.IsHosting || !hasDraft) return;
            bool c0 = db0, c1 = db1, c2 = db2, c3 = db3, c4 = db4;
            float r0 = df0, r1 = df1, r2 = df2;
            hasDraft = false;
            SyncSnapshot(c0, c1, c2, r0, c3, r1, c4, r2);
        }

        private static void SyncSnapshot(bool bad, bool other, bool rev, float revC, bool fury, float furyC, bool stack, float stackC)
        {
            b0 = bad; b1 = other; b2 = rev; f0 = revC; b3 = fury; f1 = furyC; b4 = stack; f2 = stackC; hasSession = true;
            WriteToLive(b0, b1, b2, f0, b3, f1, b4, f2);
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.Saving && !hasSession) { CaptureLive(out b0, out b1, out b2, out f0, out b3, out f1, out b4, out f2); hasSession = true; }
            Scribe_Values.Look(ref hasSession, "MPCompat_Victor_HasSession", false);
            Scribe_Values.Look(ref b0, "MPCompat_Victor_B0", true);
            Scribe_Values.Look(ref b1, "MPCompat_Victor_B1", false);
            Scribe_Values.Look(ref b2, "MPCompat_Victor_B2", false);
            Scribe_Values.Look(ref f0, "MPCompat_Victor_F0", 0.5f);
            Scribe_Values.Look(ref b3, "MPCompat_Victor_B3", false);
            Scribe_Values.Look(ref f1, "MPCompat_Victor_F1", 0.5f);
            Scribe_Values.Look(ref b4, "MPCompat_Victor_B4", false);
            Scribe_Values.Look(ref f2, "MPCompat_Victor_F2", 0.5f);
            if (Scribe.mode == LoadSaveMode.LoadingVars && hasSession) { hasDraft = false; WriteToLive(b0, b1, b2, f0, b3, f1, b4, f2); }
        }
    }

    // =========================================================================
    // P0 #10. VFE Props and Decor (vanillaexpanded.vfepropsanddecor)
    //         Building_SubstractsSilver.CheckSilverInMap / RemoveSilverFromMap
    //         read Find.CurrentMap instead of __instance.Map (cross-map desync
    //         & world-view NRE). Also keep costMultiplier synced via SyncConfigs.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vfepropsanddecor")]
    internal class ProactiveW2_VfePropsSilver
    {
        private const string Tag = "[MPCompat - ProactiveW2 VFEProps] ";

        public ProactiveW2_VfePropsSilver(ModContentPack mod)
        {
            try
            {
                var bldT = AccessTools.TypeByName("VFEProps.Building_SubstractsSilver");
                if (bldT == null) return;
                var mCheck = AccessTools.DeclaredMethod(bldT, "CheckSilverInMap", new[] { typeof(int) });
                var mRem = AccessTools.DeclaredMethod(bldT, "RemoveSilverFromMap", new[] { typeof(int) });
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_VfePropsSilver);
                int patched = 0;
                if (mCheck != null) { h.Patch(mCheck, prefix: new HarmonyMethod(me, nameof(PreCheckSilver)) { priority = Priority.First }); patched++; }
                if (mRem != null) { h.Patch(mRem, prefix: new HarmonyMethod(me, nameof(PreRemoveSilver)) { priority = Priority.First }); patched++; }
                Log.Message($"{Tag}Patched {patched} Building_SubstractsSilver map-scoped silver hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreCheckSilver(Building __instance, int cost, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            var map = __instance?.Map;
            if (map == null) { __result = false; return false; }
            int total = 0;
            var groups = map.haulDestinationManager.AllGroupsListForReading;
            for (int i = 0; i < groups.Count; i++)
            {
                foreach (var held in groups[i].HeldThings)
                {
                    var inner = held.GetInnerIfMinified();
                    if (inner.def.CountAsResource && inner.def == ThingDefOf.Silver)
                        total += inner.stackCount;
                }
            }
            __result = total >= cost;
            return false;
        }

        private static bool PreRemoveSilver(Building __instance, int cost)
        {
            if (!MP.IsInMultiplayer) return true;
            var map = __instance?.Map;
            if (map == null) return false;
            int rem = cost;
            var groups = map.haulDestinationManager.AllGroupsListForReading;
            for (int i = 0; i < groups.Count && rem > 0; i++)
            {
                foreach (var held in groups[i].HeldThings.ToList())
                {
                    var inner = held.GetInnerIfMinified();
                    if (inner.def.CountAsResource && inner.def == ThingDefOf.Silver)
                    {
                        int take = Math.Min(rem, inner.stackCount);
                        inner.SplitOff(take).Destroy();
                        rem -= take;
                        if (rem <= 0) break;
                    }
                }
            }
            return false;
        }
    }

    // =========================================================================
    // P0 #11. Faction Territories 2 / Hegemony (jaeger972.factionterritories2)
    //         SettlementSales.Commit & Cancel invoked directly from UI clicks.
    //         Send explicit Settlement/Faction/MapParent/quote fields and let
    //         Commit revalidate QuoteBlock atomically on all peers.
    // =========================================================================
    [MpCompatFor("jaeger972.factionterritories2")]
    internal class ProactiveW2_HegemonySettlementSales
    {
        private const string Tag = "[MPCompat - ProactiveW2 HegemonySales] ";
        private static Type salesT, quoteT, compT;
        private static PropertyInfo pSalesCurrent, pCompCurrent;
        private static MethodInfo mCommit, mCancel, mExistingState;
        private static FieldInfo fqWorld, fqId, fqTown, fqPayer, fqReceiver, fqColony, fqBuyer, fqNative, fqSeller, fqGoodwill, fqPrice, fqCost, fStateSettlement;

        public ProactiveW2_HegemonySettlementSales(ModContentPack mod)
        {
            try
            {
                salesT = AccessTools.TypeByName("FactionTerritories2.SettlementSales");
                quoteT = AccessTools.TypeByName("FactionTerritories2.SettlementSaleQuote");
                compT = AccessTools.TypeByName("FactionTerritories2.Component");
                var stateT = AccessTools.TypeByName("FactionTerritories2.SettlementState");
                if (salesT == null || quoteT == null || compT == null || stateT == null) return;

                pSalesCurrent = AccessTools.Property(salesT, "Current");
                pCompCurrent = AccessTools.Property(compT, "Current");
                mCommit = AccessTools.DeclaredMethod(salesT, "Commit");
                mCancel = AccessTools.DeclaredMethod(salesT, "Cancel");
                mExistingState = AccessTools.Method(compT, "ExistingState", new[] { typeof(Settlement) });
                fStateSettlement = AccessTools.Field(stateT, "settlement");

                fqWorld = AccessTools.Field(quoteT, "world");
                fqId = AccessTools.Field(quoteT, "id");
                fqTown = AccessTools.Field(quoteT, "town");
                fqPayer = AccessTools.Field(quoteT, "payer");
                fqReceiver = AccessTools.Field(quoteT, "receiver");
                fqColony = AccessTools.Field(quoteT, "colony");
                fqBuyer = AccessTools.Field(quoteT, "buyer");
                fqNative = AccessTools.Field(quoteT, "native");
                fqSeller = AccessTools.Field(quoteT, "seller");
                fqGoodwill = AccessTools.Field(quoteT, "goodwill");
                fqPrice = AccessTools.Field(quoteT, "price");
                fqCost = AccessTools.Field(quoteT, "cost");

                if (mCommit == null || mCancel == null || mExistingState == null || fStateSettlement == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_HegemonySettlementSales);
                MP.RegisterSyncMethod(me, nameof(SyncCommitSale));
                MP.RegisterSyncMethod(me, nameof(SyncCancelSale));
                h.Patch(mCommit, prefix: new HarmonyMethod(me, nameof(PreCommit)) { priority = Priority.First });
                h.Patch(mCancel, prefix: new HarmonyMethod(me, nameof(PreCancel)) { priority = Priority.First });
                Log.Message($"{Tag}Patched SettlementSales.Commit & Cancel sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreCommit(object quote, ref string reason, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || quote == null) return true;
            var townState = fqTown.GetValue(quote);
            var payerState = fqPayer.GetValue(quote);
            var recvState = fqReceiver.GetValue(quote);
            var townSett = townState == null ? null : fStateSettlement.GetValue(townState) as Settlement;
            var payerSett = payerState == null ? null : fStateSettlement.GetValue(payerState) as Settlement;
            var recvSett = recvState == null ? null : fStateSettlement.GetValue(recvState) as Settlement;
            if (townSett == null || payerSett == null)
            {
                reason = "Invalid sale settlement.";
                __result = false;
                return false;
            }

            SyncCommitSale(
                fqId.GetValue(quote) as string ?? "",
                townSett,
                payerSett,
                recvSett,
                fqColony.GetValue(quote) as MapParent,
                fqBuyer.GetValue(quote) as Faction,
                fqNative.GetValue(quote) as Faction,
                fqSeller.GetValue(quote) as Faction,
                (int)fqGoodwill.GetValue(quote),
                (int)fqPrice.GetValue(quote),
                (int)fqCost.GetValue(quote));
            reason = null;
            __result = true; // let confirmation dialog close cleanly
            return false;
        }

        private static bool PreCancel(string id, ref string reason, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || string.IsNullOrEmpty(id)) return true;
            SyncCancelSale(id);
            reason = null;
            __result = true;
            return false;
        }

        private static void SyncCommitSale(string id, Settlement townSett, Settlement payerSett, Settlement recvSett, MapParent colony, Faction buyer, Faction native, Faction seller, int goodwill, int price, int cost)
        {
            var sales = pSalesCurrent?.GetValue(null);
            var comp = pCompCurrent?.GetValue(null);
            if (sales == null || comp == null || townSett == null || payerSett == null) return;

            var quote = Activator.CreateInstance(quoteT);
            fqWorld.SetValue(quote, Find.World);
            fqId.SetValue(quote, id);
            fqTown.SetValue(quote, mExistingState.Invoke(comp, new object[] { townSett }));
            fqPayer.SetValue(quote, mExistingState.Invoke(comp, new object[] { payerSett }));
            fqReceiver.SetValue(quote, recvSett == null ? null : mExistingState.Invoke(comp, new object[] { recvSett }));
            fqColony.SetValue(quote, colony);
            fqBuyer.SetValue(quote, buyer);
            fqNative.SetValue(quote, native);
            fqSeller.SetValue(quote, seller);
            fqGoodwill.SetValue(quote, goodwill);
            fqPrice.SetValue(quote, price);
            fqCost.SetValue(quote, cost);

            object[] args = new object[] { quote, null };
            mCommit.Invoke(sales, args);
        }

        private static void SyncCancelSale(string id)
        {
            var sales = pSalesCurrent?.GetValue(null);
            if (sales == null || string.IsNullOrEmpty(id)) return;
            object[] args = new object[] { id, null };
            mCancel.Invoke(sales, args);
        }
    }

    // =========================================================================
    // P1 #1. Trader Ships (automatic.traderships)
    //        CompShip.Sprite lazily runs CreateSprite() on PostDraw using Verse.Rand
    //        and saves sprite in PostExposeData. Seed from parent.thingIDNumber.
    // =========================================================================
    [MpCompatFor("automatic.traderships")]
    internal class ProactiveW2_TraderShips
    {
        private const string Tag = "[MPCompat - ProactiveW2 TraderShips] ";
        private static PropertyInfo pSprite;

        public ProactiveW2_TraderShips(ModContentPack mod)
        {
            try
            {
                var compT = AccessTools.TypeByName("TraderShips.CompShip");
                if (compT == null) return;
                pSprite = AccessTools.Property(compT, "Sprite");
                var getM = pSprite?.GetGetMethod(true);
                if (getM == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_TraderShips);
                h.Patch(getM, prefix: new HarmonyMethod(me, nameof(PreSeedRand)), finalizer: new HarmonyMethod(me, nameof(FinPopRand)));
                Log.Message($"{Tag}Patched CompShip.get_Sprite deterministic seeded PushState.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreSeedRand(ThingComp __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance?.parent == null) return;
            Rand.PushState(Gen.HashCombineInt(__instance.parent.thingIDNumber, 0x54524144));
            __state = true;
        }

        private static void FinPopRand(bool __state) { if (__state) Rand.PopState(); }
    }

    // =========================================================================
    // P1 #2. Vanilla Christmas Expanded (ve.vanillachristmasexpanded)
    //        FestivePresent.StoreGraphics rolls texturePaths.RandomElement() from
    //        get_Graphic & ExecuteWhenFinished and saves cachedGraphicPath.
    // =========================================================================
    [MpCompatFor("ve.vanillachristmasexpanded")]
    internal class ProactiveW2_ChristmasPresent
    {
        private const string Tag = "[MPCompat - ProactiveW2 ChristmasPresent] ";

        public ProactiveW2_ChristmasPresent(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VanillaChristmasExpanded.FestivePresent");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "StoreGraphics");
                if (m == null) return;
                var me = typeof(ProactiveW2_ChristmasPresent);
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(me, nameof(PreSeedRand)), finalizer: new HarmonyMethod(me, nameof(FinPopRand)));
                Log.Message($"{Tag}Patched FestivePresent.StoreGraphics deterministic seeded PushState.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreSeedRand(Thing __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            Rand.PushState(Gen.HashCombineInt(__instance.thingIDNumber, 0x584D4153));
            __state = true;
        }

        private static void FinPopRand(bool __state) { if (__state) Rand.PopState(); }
    }

    // =========================================================================
    // P1 #3. HoloDancers (ucp.holodancers)
    //        Building_HoloDancer caches animation paths in filesystem/HashSet order
    //        and rolls ChooseNewAnimation() from get_Graphic. Sort + seed by thingIDNumber.
    // =========================================================================
    [MpCompatFor("ucp.holodancers")]
    internal class ProactiveW2_HoloDancers
    {
        private const string Tag = "[MPCompat - ProactiveW2 HoloDancers] ";
        private static FieldInfo fAnimMap;

        public ProactiveW2_HoloDancers(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("HoloDancers.Building_HoloDancer");
                if (t == null) return;
                fAnimMap = AccessTools.Field(t, "animationPathsByFolder");
                var mCache = AccessTools.DeclaredMethod(t, "CacheAnimationPathsFor");
                var mChoose = AccessTools.DeclaredMethod(t, "ChooseNewAnimation");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_HoloDancers);
                int patched = 0;
                if (mCache != null && fAnimMap != null) { h.Patch(mCache, postfix: new HarmonyMethod(me, nameof(PostSortAnimPaths))); patched++; }
                if (mChoose != null) { h.Patch(mChoose, prefix: new HarmonyMethod(me, nameof(PreSeedRand)), finalizer: new HarmonyMethod(me, nameof(FinPopRand))); patched++; }
                Log.Message($"{Tag}Patched {patched} Building_HoloDancer sort & deterministic seed hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostSortAnimPaths(string baseFolder)
        {
            if (fAnimMap?.GetValue(null) is Dictionary<string, List<string>> dict && dict.TryGetValue(baseFolder ?? "", out var list) && list != null)
                list.Sort(StringComparer.Ordinal);
        }

        private static void PreSeedRand(Thing __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            Rand.PushState(Gen.HashCombineInt(__instance.thingIDNumber, 0x484F4C4F));
            __state = true;
        }

        private static void FinPopRand(bool __state) { if (__state) Rand.PopState(); }
    }

    // =========================================================================
    // P1 #5. More Door Variants (local.moredoorvariants)
    //        CompSingleDoorAppearance.EnsureInitialized rolls Rand.Range(0,5)
    //        from FrontGraphic on legacy/minified -1 doors. Seed by thingIDNumber.
    // =========================================================================
    [MpCompatFor("local.moredoorvariants")]
    internal class ProactiveW2_MoreDoorVariants
    {
        private const string Tag = "[MPCompat - ProactiveW2 MoreDoorVariants] ";

        public ProactiveW2_MoreDoorVariants(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("MoreDoorVariants.CompSingleDoorAppearance");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "EnsureInitialized");
                if (m == null) return;
                var me = typeof(ProactiveW2_MoreDoorVariants);
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(me, nameof(PreSeedRand)), finalizer: new HarmonyMethod(me, nameof(FinPopRand)));
                Log.Message($"{Tag}Patched CompSingleDoorAppearance.EnsureInitialized deterministic seed.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreSeedRand(ThingComp __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance?.parent == null) return;
            Rand.PushState(Gen.HashCombineInt(__instance.parent.thingIDNumber, 0x444F4F52));
            __state = true;
        }

        private static void FinPopRand(bool __state) { if (__state) Rand.PopState(); }
    }

    // =========================================================================
    // P1 #6. Vanilla Genetics Expanded (vanillaexpanded.vgeneticse)
    //        GeneticRim.Core.GetHybrid called every OnGUI frame in
    //        Window_DesignateGrowthCell; fallback failures.RandomElement() drains Rand.
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vgeneticse")]
    internal class ProactiveW2_VgeHybridUiRand
    {
        private const string Tag = "[MPCompat - ProactiveW2 VGE] ";

        public ProactiveW2_VgeHybridUiRand(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("GeneticRim.Core");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "GetHybrid");
                if (m == null) return;
                var me = typeof(ProactiveW2_VgeHybridUiRand);
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(me, nameof(PreUiRand)), finalizer: new HarmonyMethod(me, nameof(FinPopRand)));
                Log.Message($"{Tag}Patched GeneticRim.Core.GetHybrid UI PushState guard.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreUiRand(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !MP.InInterface) return;
            Rand.PushState(0x4752494D);
            __state = true;
        }

        private static void FinPopRand(bool __state) { if (__state) Rand.PopState(); }
    }

    // =========================================================================
    // P1 #7. VEF Monsters (oskarpotocki.vanillafactionsexpanded.core)
    //        CompMonsterWithAttributes.get_Description lazily runs MonsterDescriptionUtility
    //        on Verse.Rand and saves generatedDescription from ITab_MonsterAttributes.
    // =========================================================================
    [MpCompatFor("oskarpotocki.vanillafactionsexpanded.core")]
    internal class ProactiveW2_VefMonsterDesc
    {
        private const string Tag = "[MPCompat - ProactiveW2 VEF MonsterDesc] ";

        public ProactiveW2_VefMonsterDesc(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VEF.Monsters.CompMonsterWithAttributes");
                var m = t == null ? null : AccessTools.PropertyGetter(t, "Description");
                if (m == null) return;
                var me = typeof(ProactiveW2_VefMonsterDesc);
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(me, nameof(PreSeedRand)), finalizer: new HarmonyMethod(me, nameof(FinPopRand)));
                Log.Message($"{Tag}Patched CompMonsterWithAttributes.get_Description deterministic seed.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreSeedRand(ThingComp __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            Rand.PushState(Gen.HashCombineInt(__instance.parent?.thingIDNumber ?? 1, 0x4D4F4E53));
            __state = true;
        }

        private static void FinPopRand(bool __state) { if (__state) Rand.PopState(); }
    }

    // =========================================================================
    // P1 #9. Crypto Coffins Forked (echotidefish.cryptocoffinsforked)
    //        Dialog_CryptoCoffinItemSelector / CryptoCoffinSettingsUI mutate
    //        sim-read settings mid-session. Lock settings edits while in MP.
    // =========================================================================
    [MpCompatFor("echotidefish.cryptocoffinsforked")]
    internal class ProactiveW2_CryptoCoffinSettingsLock
    {
        private const string Tag = "[MPCompat - ProactiveW2 CryptoCoffinSettings] ";

        public ProactiveW2_CryptoCoffinSettingsLock(ModContentPack mod)
        {
            try
            {
                var setT = AccessTools.TypeByName("CC_CryptoCoffin.CryptoCoffinSettings");
                var uiT = AccessTools.TypeByName("CC_CryptoCoffin.CryptoCoffinSettingsUI");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_CryptoCoffinSettingsLock);
                int patched = 0;

                var mSetItem = setT == null ? null : AccessTools.DeclaredMethod(setT, "SetSelectedItem");
                var mApply = setT == null ? null : AccessTools.DeclaredMethod(setT, "ApplyRuntimeChanges");
                var mDraw = uiT == null ? null : AccessTools.DeclaredMethod(uiT, "Draw");
                if (mSetItem != null) { h.Patch(mSetItem, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First }); patched++; }
                if (mApply != null) { h.Patch(mApply, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First }); patched++; }
                if (mDraw != null) { h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreDrawLocked)) { priority = Priority.First }); patched++; }

                Log.Message($"{Tag}Patched {patched} CryptoCoffinSettings MP lock hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool BlockInMp()
        {
            return !MP.IsInMultiplayer;
        }

        private static bool PreDrawLocked(Rect inRect)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(inRect, "Crypto Coffins settings are locked during an active multiplayer session to prevent desyncs.");
            return false;
        }
    }

    // =========================================================================
    // P1 #10. Harvest Organs Post Mortem (smuffle.harvestorganspostmortem)
    //         Autopsy.NewMedicalRecipesUtility.DamageHarvested aborts a Rand +
    //         DamagePart loop on wall-clock (DateTime.Now - now).TotalSeconds > 1.0.
    //         Replace with a deterministic fixed iteration cap (64) in MP.
    // =========================================================================
    [MpCompatFor("smuffle.harvestorganspostmortem")]
    internal class ProactiveW2_AutopsyNoWallClock
    {
        private const string Tag = "[MPCompat - ProactiveW2 Autopsy] ";
        private static MethodInfo mDamagePart;

        public ProactiveW2_AutopsyNoWallClock(ModContentPack mod)
        {
            try
            {
                var utilT = AccessTools.TypeByName("Autopsy.NewMedicalRecipesUtility");
                if (utilT == null) return;
                var mDmgHarv = AccessTools.DeclaredMethod(utilT, "DamageHarvested", new[] { typeof(Pawn), typeof(BodyPartRecord) });
                mDamagePart = AccessTools.DeclaredMethod(utilT, "DamagePart", new[] { typeof(Pawn), typeof(int), typeof(BodyPartRecord) });
                if (mDmgHarv == null || mDamagePart == null) return;

                MpCompat.harmony.Patch(mDmgHarv, prefix: new HarmonyMethod(typeof(ProactiveW2_AutopsyNoWallClock), nameof(PreDamageHarvested)) { priority = Priority.First });
                Log.Message($"{Tag}Patched DamageHarvested deterministic iteration cap (no DateTime.Now).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreDamageHarvested(Pawn p, BodyPartRecord part)
        {
            if (!MP.IsInMultiplayer) return true;
            if (p?.health?.hediffSet == null || part == null) return false;

            var list = p.health.hediffSet.GetNotMissingParts().Where(pa => part.parent == pa).ToList();
            float partHealth = p.health.hediffSet.GetPartHealth(part);
            if (partHealth >= float.Epsilon)
                mDamagePart.Invoke(null, new object[] { p, Mathf.CeilToInt(partHealth), part });

            int remaining = Rand.Range(5, 10);
            for (int iter = 0; iter < 64 && remaining > 0 && list.Count > 0; iter++)
            {
                if (!list.TryRandomElementByWeight(x => x.coverageAbs, out var chosen))
                    break;
                partHealth = p.health.hediffSet.GetPartHealth(chosen);
                if (partHealth < float.Epsilon)
                {
                    list.Remove(chosen);
                    continue;
                }
                int dmg = Rand.Range(1, 3);
                mDamagePart.Invoke(null, new object[] { p, dmg, chosen });
                remaining -= dmg;
            }
            return false;
        }
    }

    // =========================================================================
    // P1 #11. Pawn Target Fix (fed1splay.pawntargetfix)
    //         TargetScoringCache static _lastTick/_hitChance/_cover never cleared
    //         on load/rejoin, and misses map key under async time.
    // =========================================================================
    [MpCompatFor("fed1splay.pawntargetfix")]
    internal class ProactiveW2_PawnTargetFixCache
    {
        private const string Tag = "[MPCompat - ProactiveW2 PawnTargetFix] ";
        private static FieldInfo fLastTick, fHitChance, fCover;
        private static int lastMapId = -1;

        public ProactiveW2_PawnTargetFixCache(ModContentPack mod)
        {
            try
            {
                var cacheT = AccessTools.TypeByName("PawnTargetFix.TargetScoringCache");
                if (cacheT == null) return;
                fLastTick = AccessTools.Field(cacheT, "_lastTick");
                fHitChance = AccessTools.Field(cacheT, "_hitChance");
                fCover = AccessTools.Field(cacheT, "_cover");
                if (fLastTick == null || fHitChance == null || fCover == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW2_PawnTargetFixCache);
                h.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), postfix: new HarmonyMethod(me, nameof(ClearCache)));
                foreach (var name in new[] { "TryGetHitChance", "StoreHitChance", "TryGetCover", "StoreCover" })
                {
                    var m = AccessTools.DeclaredMethod(cacheT, name);
                    if (m != null) h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreCheckMapSwitch)));
                }
                Log.Message($"{Tag}Patched TargetScoringCache load-reset & async-time map isolation.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void ClearCache()
        {
            (fHitChance?.GetValue(null) as IDictionary)?.Clear();
            (fCover?.GetValue(null) as IDictionary)?.Clear();
            fLastTick?.SetValue(null, -1);
            lastMapId = -1;
        }

        private static void PreCheckMapSwitch(Thing shooter)
        {
            if (!MP.IsInMultiplayer) return;
            int mapId = shooter?.Map?.uniqueID ?? -1;
            if (mapId != lastMapId)
            {
                ClearCache();
                lastMapId = mapId;
            }
        }
    }

    // =========================================================================
    // P1 #12. Imperial Knights of the Rim (toxicbuckle565.imperialknightsoftherim)
    //         LIK.MapComponent_KnightAutoMode.lastSwap cooldown dict has no
    //         ExposeData(), causing mid-combat rejoin drift. Filter by exact type
    //         on MapComponent.ExposeData.
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    internal class ProactiveW2_ImperialKnightsCooldown
    {
        private const string Tag = "[MPCompat - ProactiveW2 ImperialKnights] ";
        private static Type compT;
        private static FieldInfo fLastSwap;

        public ProactiveW2_ImperialKnightsCooldown(ModContentPack mod)
        {
            try
            {
                compT = AccessTools.TypeByName("LIK.MapComponent_KnightAutoMode");
                if (compT == null) return;
                fLastSwap = AccessTools.Field(compT, "lastSwap");
                if (fLastSwap == null) return;

                MpCompat.harmony.Patch(
                    AccessTools.Method(typeof(MapComponent), nameof(MapComponent.ExposeData)),
                    postfix: new HarmonyMethod(typeof(ProactiveW2_ImperialKnightsCooldown), nameof(PostExposeData)));
                Log.Message($"{Tag}Patched MapComponent_KnightAutoMode.lastSwap ExposeData persistence.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostExposeData(MapComponent __instance)
        {
            if (__instance == null || __instance.GetType() != compT) return;
            var dict = fLastSwap.GetValue(__instance) as Dictionary<int, int>;
            Scribe_Collections.Look(ref dict, "MPCompat_LIK_lastSwap", LookMode.Value, LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                if (dict == null) dict = new Dictionary<int, int>();
                if (fLastSwap.GetValue(__instance) is Dictionary<int, int> existing)
                {
                    existing.Clear();
                    foreach (var kv in dict) existing[kv.Key] = kv.Value;
                }
                else
                {
                    fLastSwap.SetValue(__instance, dict);
                }
            }
        }
    }
}
