using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Phase 3 Fix Wave 1 — Category 3 Gore/Mote/Draw-Rand + Category 9 Wall-Clock
    // + ForceDoJob + SQUISHY Melee (2026-12-27)
    // =========================================================================

    // ---- 1. dubwise.dubspaintshop — skip camera-gated SubEffecter_Painter motes in MP ----
    [MpCompatFor("dubwise.dubspaintshop")]
    internal class FieldV2DubsPaintShop
    {
        private const string Tag = "[MPCompat - DubsPaintShop] ";

        public FieldV2DubsPaintShop(ModContentPack mod)
        {
            var m = AccessTools.DeclaredMethod("DubRoss.SubEffecter_Painter:SubEffectTick",
                new[] { typeof(TargetInfo), typeof(TargetInfo) });
            if (Track2SMF.Patch(m, typeof(FieldV2DubsPaintShop), prefix: nameof(SkipInMp),
                prefixPriority: Priority.First, label: "DubsPaintShop SubEffecter_Painter.SubEffectTick"))
                Log.Message(Tag + "skipped camera-gated SubEffecter_Painter.SubEffectTick in MP.");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }

    // ---- 2. longwater.smartstockpilecreation — isolate UI Blueprint MakeThing in RenderHighlight ----
    [MpCompatFor("longwater.smartstockpilecreation")]
    internal class FieldV2SmartStockpileCreation
    {
        private const string Tag = "[MPCompat - SmartStockpileCreation] ";

        public FieldV2SmartStockpileCreation(ModContentPack mod)
        {
            var m = AccessTools.DeclaredMethod("SmartStockpileCreation.RimObjs.DesignatorBulkBuild:RenderHighlight",
                new[] { typeof(List<IntVec3>) });
            if (Track2SMF.Patch(m, typeof(FieldV2SmartStockpileCreation),
                prefix: nameof(PreRenderHighlight), finalizer: nameof(FinRenderHighlight),
                prefixPriority: Priority.First, label: "SmartStockpileCreation DesignatorBulkBuild.RenderHighlight"))
                Log.Message(Tag + "isolated DesignatorBulkBuild.RenderHighlight UI ThingMaker/Rand in MP.");
        }

        private static void PreRenderHighlight(out Wave2Helpers.RandAndIdState __state)
            => Wave2Helpers.EnterIsolatedUiSim(out __state);

        private static void FinRenderHighlight(Wave2Helpers.RandAndIdState __state)
            => Wave2Helpers.ExitIsolatedUiSim(__state);
    }

    // ---- 3. forcedojob.kv.rw — single-domain AsyncWorldTimeComp.worldTicks timer + synced selfTend
    //         + ExposeData scribing + ChoicesForPawn cleanup + static resets (replaces FullForceDoJob/FullCust2) ----
    [MpCompatFor("forcedojob.kv.rw")]
    internal class FieldV2ForceDoJob
    {
        private const string Tag = "[MPCompat - ForceDoJob] ";
        private const long UpdateIntervalTicks = 60L;   // 1s -> 60 world ticks
        private const long SelfTendDurationTicks = 300L; // 5s -> 300 world ticks

        private static FieldInfo fChoicesForPawn;
        private static FieldInfo fWithinGetPriority;
        private static FieldInfo fSelfTendTimer;
        private static FieldInfo fAllowSelfTend;
        private static FieldInfo fAllowAllJobs;
        private static FieldInfo fWorldCompLastUpdate;
        private static Type worldCompType;

        // Scribe scratch buffers across LoadingVars -> ResolvingCrossRefs -> PostLoadInit
        private static List<Pawn> loadingTimerKeys;
        private static List<long> loadingTimerVals;

        public FieldV2ForceDoJob(ModContentPack mod)
        {
            try
            {
                var mainT = AccessTools.TypeByName("ForceDoJob.Main");
                var settingsT = AccessTools.TypeByName("ForceDoJob.Settings");
                worldCompType = AccessTools.TypeByName("ForceDoJob.WorldComp");
                var floatPatchT = AccessTools.TypeByName("ForceDoJob.Patch_FloatMenuMakerMap_ChoicesAtFor");
                if (mainT == null || settingsT == null || worldCompType == null || floatPatchT == null)
                {
                    Log.Warning(Tag + "ForceDoJob types not found; skipped.");
                    return;
                }

                fChoicesForPawn = AccessTools.DeclaredField(mainT, "ChoicesForPawn");
                fWithinGetPriority = AccessTools.DeclaredField(mainT, "WithinGetPriority");
                fSelfTendTimer = AccessTools.DeclaredField(mainT, "SelfTendTimer");
                fAllowSelfTend = AccessTools.DeclaredField(settingsT, "allowPawnsToSelfTend");
                fAllowAllJobs = AccessTools.DeclaredField(settingsT, "allowPawnsToDoAllJobs");
                fWorldCompLastUpdate = AccessTools.DeclaredField(worldCompType, "lastUpdate");

                var me = typeof(FieldV2ForceDoJob);
                MP.RegisterSyncMethod(me, nameof(SyncForceSelfTend)).CancelIfAnyArgNull();

                int patched = 0;
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(worldCompType, "WorldComponentTick", Type.EmptyTypes),
                    me, prefix: nameof(PreWorldComponentTick), prefixPriority: Priority.First, label: "ForceDoJob WorldComp.WorldComponentTick"))
                    patched++;

                if (Track2SMF.Patch(AccessTools.DeclaredMethod(floatPatchT, "Prefix", new[] { typeof(List<Pawn>) }),
                    me, prefix: nameof(PreFloatMenuChoices), prefixPriority: Priority.First, label: "ForceDoJob Patch_FloatMenuMakerMap_ChoicesAtFor.Prefix"))
                    patched++;

                if (Track2SMF.Patch(AccessTools.Method(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions)),
                    me, finalizer: nameof(ClearChoices), label: "ForceDoJob FloatMenuMakerMap.GetOptions"))
                    patched++;

                if (Track2SMF.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)),
                    me, prefix: nameof(ClearChoices), label: "ForceDoJob TickManager.DoSingleTick"))
                    patched++;

                // ForceDoJob.WorldComp does not override ExposeData; hook base WorldComponent.ExposeData and filter by type.
                if (Track2SMF.Patch(AccessTools.DeclaredMethod(typeof(WorldComponent), nameof(WorldComponent.ExposeData), Type.EmptyTypes),
                    me, postfix: nameof(PostWorldCompExposeData), label: "ForceDoJob WorldComponent.ExposeData"))
                    patched++;

                Track2SMF.RegisterReset(ResetStatics);
                Log.Message($"{Tag}patched {patched}/5 sites (AsyncWorldTimeComp.worldTicks timer, synced selfTend, ExposeData scribe, ChoicesForPawn cleanup, static resets).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        // Single world-tick clock valid in BOTH Map AsyncTime (SyncForceSelfTend) and World AsyncTime (WorldComponentTick).
        // Note: TickManager.TicksAbs shifts with mapTicks inside Multiplayer's TimeSnapshot, so AsyncWorldTimeComp.worldTicks
        // (via TribalsEraTick.FireClock) is the single invariant clock domain across both contexts.
        private static long WorldClockTicks() => TribalsEraTick.FireClock();

        private static void ClearChoices()
        {
            if (fChoicesForPawn != null)
                fChoicesForPawn.SetValue(null, null);
        }

        private static bool PreFloatMenuChoices(List<Pawn> selectedPawns)
        {
            if (!MP.IsInMultiplayer)
                return true;

            Pawn pawn = (selectedPawns != null && selectedPawns.Count > 0) ? selectedPawns[0] : null;
            fChoicesForPawn?.SetValue(null, pawn);

            if (pawn != null && pawn.playerSettings != null && !pawn.playerSettings.selfTend
                && fAllowSelfTend != null && (bool)fAllowSelfTend.GetValue(null))
            {
                bool allowAll = fAllowAllJobs != null && (bool)fAllowAllJobs.GetValue(null);
                bool canSelfTend = allowAll || (pawn.story != null && !pawn.WorkTypeIsDisabled(WorkTypeDefOf.Doctor));
                if (canSelfTend)
                    SyncForceSelfTend(pawn);
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncForceSelfTend(Pawn pawn)
        {
            if (pawn == null || pawn.Destroyed || pawn.playerSettings == null)
                return;
            if (fSelfTendTimer?.GetValue(null) is Dictionary<Pawn, long> timer)
                timer[pawn] = WorldClockTicks();
            pawn.playerSettings.selfTend = true;
        }

        private static bool PreWorldComponentTick(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            // Entries are only added via SyncForceSelfTend (gated by clicking peer's allowPawnsToSelfTend) or ExposeData.
            // Do NOT gate expiry on local per-client Settings.allowPawnsToSelfTend: if Peer A enabled self-tend while
            // Peer B has the mod setting off, Peer B must still expire synced entries identically (and when off on all
            // peers, timer.Count == 0 returns immediately).
            if (fSelfTendTimer?.GetValue(null) is not Dictionary<Pawn, long> timer || timer.Count <= 0)
                return false;

            long nowTicks = WorldClockTicks();
            long lastUpdate = fWorldCompLastUpdate != null ? (long)fWorldCompLastUpdate.GetValue(__instance) : -1L;
            if (lastUpdate >= 0 && nowTicks >= lastUpdate && nowTicks - lastUpdate <= UpdateIntervalTicks)
                return false;

            fWorldCompLastUpdate?.SetValue(__instance, nowTicks);

            var expired = new List<Pawn>();
            foreach (var kv in timer)
            {
                Pawn p = kv.Key;
                bool due = (nowTicks - kv.Value > SelfTendDurationTicks) || (nowTicks < kv.Value);
                if (p == null || p.Destroyed || (due && (p.health == null || !p.health.HasHediffsNeedingTend())))
                    expired.Add(p);
            }

            if (expired.Count > 0)
            {
                expired.Sort((a, b) => (a?.thingIDNumber ?? -1).CompareTo(b?.thingIDNumber ?? -1));
                for (int i = 0; i < expired.Count; i++)
                {
                    Pawn p = expired[i];
                    if (p != null && p.playerSettings != null)
                        p.playerSettings.selfTend = false;
                    timer.Remove(p);
                }
            }
            return false;
        }

        private static void PostWorldCompExposeData(WorldComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __instance.GetType() != worldCompType)
                return;

            if (fSelfTendTimer?.GetValue(null) is not Dictionary<Pawn, long> timer)
                return;

            long lastUpdate = fWorldCompLastUpdate != null ? (long)fWorldCompLastUpdate.GetValue(__instance) : -1L;
            Scribe_Values.Look(ref lastUpdate, "mp_forceDoJobLastUpdate", -1L);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fWorldCompLastUpdate?.SetValue(__instance, lastUpdate);

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var entries = new List<KeyValuePair<Pawn, long>>(timer.Count);
                foreach (var kv in timer)
                {
                    if (kv.Key != null && !kv.Key.Destroyed)
                        entries.Add(kv);
                }
                entries.Sort((a, b) => a.Key.thingIDNumber.CompareTo(b.Key.thingIDNumber));
                var saveKeys = new List<Pawn>(entries.Count);
                var saveVals = new List<long>(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    saveKeys.Add(entries[i].Key);
                    saveVals.Add(entries[i].Value);
                }
                Scribe_Collections.Look(ref saveKeys, "mp_forceDoJobSelfTendKeys", LookMode.Reference);
                Scribe_Collections.Look(ref saveVals, "mp_forceDoJobSelfTendVals", LookMode.Value);
            }
            else
            {
                Scribe_Collections.Look(ref loadingTimerKeys, "mp_forceDoJobSelfTendKeys", LookMode.Reference);
                Scribe_Collections.Look(ref loadingTimerVals, "mp_forceDoJobSelfTendVals", LookMode.Value);
                if (Scribe.mode == LoadSaveMode.PostLoadInit)
                {
                    timer.Clear();
                    if (loadingTimerKeys != null && loadingTimerVals != null)
                    {
                        int n = Math.Min(loadingTimerKeys.Count, loadingTimerVals.Count);
                        for (int i = 0; i < n; i++)
                        {
                            var p = loadingTimerKeys[i];
                            if (p != null && !p.Destroyed)
                                timer[p] = loadingTimerVals[i];
                        }
                    }
                    loadingTimerKeys = null;
                    loadingTimerVals = null;
                }
            }
        }

        private static void ResetStatics()
        {
            Track2SMF.ClearFieldCollection(fSelfTendTimer);
            loadingTimerKeys = null;
            loadingTimerVals = null;
            try { fChoicesForPawn?.SetValue(null, null); } catch { }
            try { fWithinGetPriority?.SetValue(null, false); } catch { }
            try
            {
                if (worldCompType != null && fWorldCompLastUpdate != null && Find.World != null)
                {
                    var wc = Find.World.GetComponent(worldCompType);
                    if (wc != null)
                        fWorldCompLastUpdate.SetValue(wc, -1L);
                }
            }
            catch { }
        }
    }

    // ---- 4. local.gunrecoil.melee (SQUISHY Melee) — UnityEngine.Random -> isolated Verse.Rand,
    //         disable unsaved/per-client-settings ShieldGuard.Apply in MP, static cache resets ----
    [MpCompatFor("local.gunrecoil.melee")]
    internal class FieldV2SquishyMelee
    {
        private const string Tag = "[MPCompat - SquishyMelee] ";

        private static FieldInfo fGuards;
        private static FieldInfo fReflecting;
        private static FieldInfo fChains;

        public FieldV2SquishyMelee(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SquishyMelee);
                int unityRandPatched = 0;

                // Because ShieldGuard.Apply is disabled in MP (unsaved guards dict + per-client MeleeSettings
                // shieldGuard/shieldBlockMul/shieldReflect/shieldChance), ShieldSupport.Decide drives visual
                // animation only and MUST use push/pop Rand so differing per-client shieldChance never shifts sim Rand.
                var unityRandTargets = new[]
                {
                    "SquishyMelee.ShieldSupport:Decide",
                    "SquishyMelee.MeleeLookup:PickFlag",
                    "SquishyMelee.MeleePlanner:Pick",
                    "SquishyMelee.Patch_Verb_MeleeAttack:PlayDodge",
                    "SquishyMelee.Patch_Pawn_PostApplyDamage:Postfix",
                };
                for (int i = 0; i < unityRandTargets.Length; i++)
                {
                    var m = AccessTools.DeclaredMethod(unityRandTargets[i]);
                    if (m != null)
                    {
                        PatchingUtilities.PatchUnityRand(m, patchPushPop: true);
                        unityRandPatched++;
                    }
                    else
                    {
                        Log.Warning(Tag + "Method not found for UnityRand patch: " + unityRandTargets[i]);
                    }
                }

                // Disable ShieldGuard.Apply damage absorption/reflection in MP (prefix returns true to original
                // Pawn.PreApplyDamage -> zero damage alteration, zero unsaved-guards mid-join desync, zero
                // per-client MeleeSettings combat divergence). Also skip ShieldGuard.Begin in MP.
                var shieldGuardT = AccessTools.TypeByName("SquishyMelee.ShieldGuard");
                bool guardDisabled = false;
                if (shieldGuardT != null)
                {
                    fGuards = AccessTools.DeclaredField(shieldGuardT, "guards");
                    fReflecting = AccessTools.DeclaredField(shieldGuardT, "reflecting");

                    var applyM = AccessTools.DeclaredMethod(shieldGuardT, "Apply");
                    if (Track2SMF.Patch(applyM, me, prefix: nameof(PreShieldGuardApply),
                        prefixPriority: Priority.First, label: "SquishyMelee ShieldGuard.Apply"))
                        guardDisabled = true;

                    var beginM = AccessTools.DeclaredMethod(shieldGuardT, "Begin");
                    Track2SMF.Patch(beginM, me, prefix: nameof(SkipInMp),
                        prefixPriority: Priority.First, label: "SquishyMelee ShieldGuard.Begin");
                }

                var verbPatchT = AccessTools.TypeByName("SquishyMelee.Patch_Verb_MeleeAttack");
                fChains = verbPatchT == null ? null : AccessTools.DeclaredField(verbPatchT, "chains");

                Track2SMF.RegisterReset(ResetStatics);
                Log.Message($"{Tag}patched {unityRandPatched}/5 UnityEngine.Random sites, ShieldGuard.Apply disabled in MP={guardDisabled}, static resets registered.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool PreShieldGuardApply(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = true; // Let Pawn.PreApplyDamage run normally (not absorbed)
            return false;
        }

        private static void ResetStatics()
        {
            Track2SMF.ClearFieldCollection(fGuards);
            try { fReflecting?.SetValue(null, false); } catch { }
            Track2SMF.ClearFieldCollection(fChains);
        }
    }

    // ---- 5. Cat 9 Wall-Clock + Cat 3 Draw-Rand: toxicbuckle565.imperialknightsoftherim ----
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    internal class FieldV2ImperialKnights
    {
        private const string Tag = "[MPCompat - ImperialKnights] ";
        private static readonly MethodInfo TimeFrameCountGetter = AccessTools.PropertyGetter(typeof(Time), nameof(Time.frameCount));
        private static readonly MethodInfo DeterministicFrameOrTicksM = AccessTools.Method(typeof(FieldV2ImperialKnights), nameof(FrameCountOrTicksInMp));

        public FieldV2ImperialKnights(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2ImperialKnights);

            // Cat 9: Building_LandingPad.get_Away uses Time.frameCount cache -> replace with TicksGame & force fresh check in MP
            var padT = AccessTools.TypeByName("LIK.Building_LandingPad");
            var awayGetter = padT == null ? null : AccessTools.DeclaredPropertyGetter(padT, "Away");
            if (Track2SMF.Patch(awayGetter, me, prefix: nameof(PreGetAway), transpiler: nameof(TranspileFrameCountToTicks),
                prefixPriority: Priority.First, label: "LIK Building_LandingPad.get_Away"))
                patched++;

            // Cat 3: Unpushed Rand in Draw methods
            var drawTargets = new[]
            {
                "LIK.Building_KnightHangar:DrawLaunch",
                "LIK.KnightDropFaller:DrawAt",
                "LIK.ThunderhawkSupport:DrawAt",
                "LIK.ThunderhawkSupport:DrawCraft",
            };
            for (int i = 0; i < drawTargets.Length; i++)
            {
                if (Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(drawTargets[i]), "LIK " + drawTargets[i]))
                    patched++;
            }

            Log.Message($"{Tag}patched {patched}/5 sites (get_Away wall-clock + 4 Draw Rand isolations).");
        }

        private static void PreGetAway(ref int ___checkedFrame)
        {
            if (MP.IsInMultiplayer)
                ___checkedFrame = -1;
        }

        internal static int FrameCountOrTicksInMp()
            => MP.IsInMultiplayer ? (Find.TickManager?.TicksGame ?? 0) : Time.frameCount;

        private static IEnumerable<CodeInstruction> TranspileFrameCountToTicks(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (TimeFrameCountGetter != null && ci.Calls(TimeFrameCountGetter))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = DeterministicFrameOrTicksM;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning(Tag + "TranspileFrameCountToTicks replaced 0 Time.frameCount calls in Building_LandingPad.get_Away.");
        }
    }

    // ---- 6. Cat 9 Wall-Clock: emitbreaker.mim.wh40k.core ----
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    internal class FieldV2MimWh40kWallClock
    {
        private const string Tag = "[MPCompat - MIM40k WallClock] ";
        private static MethodInfo mBlocksWork;

        public FieldV2MimWh40kWallClock(ModContentPack mod)
        {
            var ordersT = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleBoardingUtility+BoardingOrders");
            mBlocksWork = ordersT == null ? null : AccessTools.DeclaredMethod(ordersT, "BlocksWork", new[] { typeof(Pawn) });
            var displayM = AccessTools.DeclaredMethod("MIM40kFactions.VehiclePawn.CompVehicleOccupants:BoardingBlocksWorkForDisplay", Type.EmptyTypes);
            if (mBlocksWork != null && Track2SMF.Patch(displayM, typeof(FieldV2MimWh40kWallClock),
                prefix: nameof(PreBoardingBlocksWorkForDisplay), prefixPriority: Priority.First,
                label: "MIM40k CompVehicleOccupants.BoardingBlocksWorkForDisplay"))
            {
                Log.Message(Tag + "bypassed Time.realtimeSinceStartup display cache in BoardingBlocksWorkForDisplay in MP.");
            }
            else
            {
                Log.Warning(Tag + "CompVehicleOccupants.BoardingBlocksWorkForDisplay or BoardingOrders.BlocksWork not found.");
            }
        }

        private static bool PreBoardingBlocksWorkForDisplay(ThingComp __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var vehicle = __instance?.parent as Pawn;
            if (vehicle == null || mBlocksWork == null)
            {
                __result = false;
                return false;
            }
            __result = (bool)mBlocksWork.Invoke(null, new object[] { vehicle });
            return false;
        }
    }

    // ---- 7. Cat 9 Wall-Clock: asunib.gravshipfleet ----
    [MpCompatFor("asunib.gravshipfleet")]
    internal class FieldV2GravshipFleetClock
    {
        private const string Tag = "[MPCompat - GravshipFleet Clock] ";
        private static long mpStampCounter;

        public FieldV2GravshipFleetClock(ModContentPack mod)
        {
            int patched = 0;
            var me = typeof(FieldV2GravshipFleetClock);
            var indexStamp = AccessTools.DeclaredMethod("GravshipFleet.FleetRegistry+Index:Stamp", Type.EmptyTypes);
            if (Track2SMF.Patch(indexStamp, me, prefix: nameof(PreStamp), prefixPriority: Priority.First,
                label: "GravshipFleet FleetRegistry+Index.Stamp"))
                patched++;

            var resolverStamp = AccessTools.DeclaredMethod("GravshipFleet.ShipResolver:Stamp", Type.EmptyTypes);
            if (Track2SMF.Patch(resolverStamp, me, prefix: nameof(PreStamp), prefixPriority: Priority.First,
                label: "GravshipFleet ShipResolver.Stamp"))
                patched++;

            Log.Message($"{Tag}patched {patched}/2 Stamp methods to monotonic counter in MP (always revalidate StillValid).");
        }

        private static bool PreStamp(ref long __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            // Strictly monotonic stamp so StillValid() always revalidates on every call and UI can never stale-hit sim on the same tick.
            __result = Interlocked.Increment(ref mpStampCounter);
            return false;
        }
    }

    // ---- 8. Cat 9 Wall-Clock: tarantio85.medievalsonganddance ----
    [MpCompatFor("tarantio85.medievalsonganddance")]
    internal class FieldV2MedievalSongAndDance
    {
        private const string Tag = "[MPCompat - MedievalSongAndDance] ";

        public FieldV2MedievalSongAndDance(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("Minstrels.MusicAnimation");
            var secGetter = t == null ? null : AccessTools.DeclaredPropertyGetter(t, "Seconds");
            if (Track2SMF.Patch(secGetter, typeof(FieldV2MedievalSongAndDance), prefix: nameof(PreGetSeconds),
                prefixPriority: Priority.First, label: "Minstrels MusicAnimation.get_Seconds"))
            {
                Log.Message(Tag + "replaced Stopwatch MusicAnimation.get_Seconds with TicksGame / 60.0 in MP.");
            }
        }

        private static bool PreGetSeconds(ref double __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = (double)(Find.TickManager?.TicksGame ?? 0) / 60.0;
            return false;
        }
    }

    // =========================================================================
    // Category 3 — Unpushed Rand in Draw / Audio / UI (18 remaining mods;
    // ImperialKnights handled above in FieldV2ImperialKnights; VFE Classical
    // already patched in Source_Referenced/VanillaFactionsClassical.cs)
    // =========================================================================

    [MpCompatFor("zal.musicmanager")]
    internal class FieldV2MusicManagerRand
    {
        public FieldV2MusicManagerRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("MusicManager.Patches.MusicManagerPlay_ChooseNextSong:Prefix"),
                "MusicManager ChooseNextSong.Prefix");

            var me = typeof(FieldV2MusicManagerRand);
            var pre = new HarmonyMethod(me, nameof(PreMusicRand)) { priority = 801 };
            var fin = new HarmonyMethod(me, nameof(FinMusicRand)) { priority = -2 };
            int n = 0;
            foreach (var name in new[] { "MusicUpdate", "CheckTransitions", "Stop", "PlayNextSongInSequence", "StartNewSong", "ChooseNextSong" })
            {
                var m = AccessTools.DeclaredMethod(typeof(MusicManagerPlay), name, Type.EmptyTypes);
                if (m != null)
                {
                    MpCompat.harmony.Patch(m, prefix: pre, finalizer: fin);
                    n++;
                }
            }
            Log.Message($"[MPCompat - Cat3Rand] MusicManager: wrapped {n}/6 MusicManagerPlay methods with Priority 801/-2 Rand isolation.");
        }

        private static void PreMusicRand(out bool __state)
        {
            if (MP.IsInMultiplayer && UnityData.IsInMainThread)
            {
                Rand.PushState();
                __state = true;
            }
            else
            {
                __state = false;
            }
        }

        private static void FinMusicRand(bool __state)
        {
            if (__state)
                Rand.PopState();
        }
    }

    [MpCompatFor("yuexiatingsong.sunandmoonbeams")]
    internal class FieldV2SunAndMoonBeamsRand
    {
        public FieldV2SunAndMoonBeamsRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("SunAndMoonBeams.SubEffecter_SunLightBeam:SubEffectTickCore",
                    new[] { typeof(TargetInfo), typeof(TargetInfo) }),
                "SunAndMoonBeams SubEffectTickCore");
        }
    }

    [MpCompatFor("phonicmas.rimdark.frameworkcore")]
    internal class FieldV2RimdarkFrameworkCoreRand
    {
        public FieldV2RimdarkFrameworkCoreRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("Core40k.Comp_ConversionField:DrawField", Type.EmptyTypes),
                "Core40k Comp_ConversionField.DrawField");
        }
    }

    [MpCompatFor("oskarpotocki.vanillafactionsexpanded.core")]
    internal class FieldV2VefDrawRand
    {
        public FieldV2VefDrawRand(ModContentPack mod)
        {
            int n = 0;
            foreach (var target in new[]
            {
                "VEF.Apparels.CompShieldBubble:Draw",
                "VEF.Apparels.CompShieldField:Draw",
                "VEF.Graphics.SubEffecter_SlideTowardsTarget:MakeMote",
                "VEF.Hediffs.HediffComp_Shield:DrawAt",
                "VEF.Weapons.LaserBeamGraphic:DrawAt",
            })
            {
                if (Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(target), "VEF " + target))
                    n++;
            }
            Log.Message($"[MPCompat - Cat3Rand] VEF: isolated MP Rand in {n}/5 draw/mote methods.");
        }
    }

    [MpCompatFor("ebsg.framework")]
    internal class FieldV2EbsgFrameworkRand
    {
        public FieldV2EbsgFrameworkRand(ModContentPack mod)
        {
            int n = 0;
            if (Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("EBSGFramework.CompShieldEquipment:Draw", Type.EmptyTypes),
                "EBSG CompShieldEquipment.Draw"))
                n++;
            if (Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("EBSGFramework.HediffComp_Shield:Draw", new[] { typeof(Vector3) }),
                "EBSG HediffComp_Shield.Draw"))
                n++;
            Log.Message($"[MPCompat - Cat3Rand] EBSGFramework: isolated MP Rand in {n}/2 shield draw methods.");
        }
    }

    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    internal class FieldV2CvnMechWarfareRand
    {
        public FieldV2CvnMechWarfareRand(ModContentPack mod)
        {
            int n = 0;
            if (Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("Haloshields.CompShieldBubble:Draw", Type.EmptyTypes),
                "CVN Haloshields.CompShieldBubble.Draw"))
                n++;
            if (Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("Eclairbeam.Verb_ShootBeam:DrawHighlight", new[] { typeof(LocalTargetInfo) }),
                "CVN Eclairbeam.Verb_ShootBeam.DrawHighlight"))
                n++;

            var fmT = AccessTools.TypeByName("CornStarchAdditionOne.FleckMaker_cy");
            if (fmT != null)
            {
                if (Track2SMF.PatchPushPopRandMp(
                    AccessTools.DeclaredMethod(fmT, "Static", new[] { typeof(Vector3), typeof(Map), typeof(FleckDef), typeof(float), typeof(Color?) }),
                    "CVN FleckMaker_cy.Static"))
                    n++;
                if (Track2SMF.PatchPushPopRandMp(
                    AccessTools.DeclaredMethod(fmT, "ThrowRotationFleck", new[] { typeof(Vector3), typeof(Map), typeof(FleckDef), typeof(float), typeof(Color?), typeof(Quaternion?) }),
                    "CVN FleckMaker_cy.ThrowRotationFleck(Vector3)"))
                    n++;
                if (Track2SMF.PatchPushPopRandMp(
                    AccessTools.DeclaredMethod(fmT, "ThrowRotationFleck", new[] { typeof(IntVec3), typeof(Map), typeof(FleckDef), typeof(float), typeof(Color?), typeof(Quaternion?) }),
                    "CVN FleckMaker_cy.ThrowRotationFleck(IntVec3)"))
                    n++;
            }
            else
            {
                Log.Warning("[MPCompat - Cat3Rand] CornStarchAdditionOne.FleckMaker_cy not found.");
            }

            Log.Message($"[MPCompat - Cat3Rand] CVNMechanoidWarfareCore: isolated MP Rand in {n}/5 draw/fleck methods.");
        }
    }

    [MpCompatFor("mortis.apexmechanoids")]
    internal class FieldV2ApexMechanoidsRand
    {
        public FieldV2ApexMechanoidsRand(ModContentPack mod)
        {
            int n = 0;
            foreach (var target in new[]
            {
                "ApexMechanoids.Building_GazerEmplacement:DrawBeamHighlightField",
                "ApexMechanoids.Verb_ShootSunBeam:DrawHighlight",
                "ApexMechanoids.Verb_ShootSunBeamAbility:DrawHighlight",
            })
            {
                if (Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(target, new[] { typeof(LocalTargetInfo) }), "ApexMechanoids " + target))
                    n++;
            }
            Log.Message($"[MPCompat - Cat3Rand] ApexMechanoids: isolated MP Rand in {n}/3 highlight draw methods.");
        }
    }

    [MpCompatFor("dubwise.dubsbadhygiene")]
    [MpCompatFor("farxmai2.dbh.expanded")]
    internal class FieldV2DubsBadHygieneRand
    {
        private static bool initialized;

        public FieldV2DubsBadHygieneRand(ModContentPack mod)
        {
            if (initialized) return;
            initialized = true;

            var m = AccessTools.DeclaredMethod("DubsBadHygiene.Building_TowelRail:Print", new[] { typeof(SectionLayer) });
            if (m != null)
            {
                PatchingUtilities.PatchUnityRand(m, patchPushPop: true);
                Log.Message("[MPCompat - Cat3Rand] DubsBadHygiene: patched UnityEngine.Random + PushPopRand on Building_TowelRail.Print.");
            }
            else
            {
                Log.Warning("[MPCompat - Cat3Rand] DubsBadHygiene.Building_TowelRail:Print not found.");
            }
        }
    }

    [MpCompatFor("dubwise.rimatomics")]
    internal class FieldV2RimatomicsRand
    {
        public FieldV2RimatomicsRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("Rimatomics.Building_Marauder:DrawAt", new[] { typeof(Vector3), typeof(bool) }),
                "Rimatomics Building_Marauder.DrawAt");
        }
    }

    [MpCompatFor("erdelf.humanoidalienraces")]
    internal class FieldV2AlienRaceRenderRand
    {
        public FieldV2AlienRaceRenderRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("AlienRace.AlienRenderTreePatches:TrySetupGraphIfNeededPrefix", new[] { typeof(PawnRenderTree) }),
                "AlienRace TrySetupGraphIfNeededPrefix");
        }
    }

    [MpCompatFor("gogatio.mechanoidupgrades")]
    internal class FieldV2MechanoidUpgradesRand
    {
        public FieldV2MechanoidUpgradesRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("MU.UpgradeComp_Shield:PostDraw", Type.EmptyTypes),
                "MechanoidUpgrades UpgradeComp_Shield.PostDraw");
        }
    }

    [MpCompatFor("mlie.starwarstheforce")]
    internal class FieldV2StarWarsTheForceRand
    {
        public FieldV2StarWarsTheForceRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("ProjectJedi.HediffComp_Shield:DrawWornExtras", Type.EmptyTypes),
                "StarWarsTheForce HediffComp_Shield.DrawWornExtras");
        }
    }

    [MpCompatFor("sarg.alphamechs")]
    internal class FieldV2AlphaMechsRand
    {
        public FieldV2AlphaMechsRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("AlphaMechs.AlphaMechs_CompShield_Draw_Patch:ChangeShieldColour"),
                "AlphaMechs ChangeShieldColour");
        }
    }

    [MpCompatFor("vanillaexpanded.backgrounds")]
    internal class FieldV2VanillaBackgroundsRand
    {
        public FieldV2VanillaBackgroundsRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("VBE.BackgroundController:DrawTransition", Type.EmptyTypes),
                "VBE BackgroundController.DrawTransition");
        }
    }

    [MpCompatFor("veltaris.mechanoidskins")]
    internal class FieldV2MechanoidSkinsRand
    {
        public FieldV2MechanoidSkinsRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("AV_MechanoidSkins.Dialog_ShowSkinChangeWindow:DrawRandomSkinOption",
                    new[] { typeof(Rect), typeof(bool) }),
                "MechanoidSkins Dialog_ShowSkinChangeWindow.DrawRandomSkinOption");
        }
    }

    [MpCompatFor("haplo.miscellaneous.training")]
    internal class FieldV2MiscTrainingRand
    {
        public FieldV2MiscTrainingRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("TrainingFacility.Graphic_RandomMote:DrawWorker",
                    new[] { typeof(Vector3), typeof(Rot4), typeof(ThingDef), typeof(Thing), typeof(float) }),
                "MiscTraining Graphic_RandomMote.DrawWorker");
        }
    }

    [MpCompatFor("ferny.progressionstorytellers")]
    internal class FieldV2ProgressionStorytellersRand
    {
        public FieldV2ProgressionStorytellersRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("ProgressionStorytellers.Page_StorytellerRoster:DrawRandomTile", new[] { typeof(Rect) }),
                "ProgressionStorytellers Page_StorytellerRoster.DrawRandomTile");
        }
    }

    [MpCompatFor("vanillaexpanded.gravship")]
    internal class FieldV2VanillaGravshipRand
    {
        public FieldV2VanillaGravshipRand(ModContentPack mod)
        {
            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("VanillaGravshipExpanded.GameCondition_Comet:ThrowCometGlow",
                    new[] { typeof(IntVec3), typeof(Map), typeof(float) }),
                "VanillaGravshipExpanded GameCondition_Comet.ThrowCometGlow");
        }
    }
}
