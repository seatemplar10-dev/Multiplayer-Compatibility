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
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Proactive Radar Wave 3 (2026-12-31)
    // Exhaustive Batch 2 burn-down across T1B, T1C, T1D, T2, and T1E top 100.
    // Covers 10 P0s + 13 P1s (PetoProgression & ChesterChoose patched in place).
    // =========================================================================

    // =========================================================================
    // P0 #1. Mojave Mask (ferny.mojavemask)
    //        - Dialog_MojaveSettings edits live ModSettings + externalHosts in-game
    //        - State.Tick / DoSwap branch on per-PC Find.WindowStack
    //        - Dialog_ChooseMask -> ApplyMask, EngageExternalHost, DisengageExternalHost,
    //          and Window_BlindSwapButton -> DoSwap(true) all run unsynced locally.
    // =========================================================================
    [MpCompatFor("ferny.mojavemask")]
    internal class ProactiveW3_MojaveMask
    {
        private const string Tag = "[MPCompat - ProactiveW3 MojaveMask] ";
        private static Type modT, setT, stateT, dlgSetT, dlgMaskT;
        private static FieldInfo fSettings, fBtnPos, fPendingSwap, fPendingBlind;
        private static MethodInfo mApplyMask, mEngage, mDisengage, mDoSwap, mCheckTimeSwap;
        private static PropertyInfo pIsEngineActive;
        private static bool inSyncApply, inSyncEngage, inSyncDisengage, inSyncSwap;

        public ProactiveW3_MojaveMask(ModContentPack mod)
        {
            try
            {
                modT = AccessTools.TypeByName("MojaveMask.MojaveMaskMod");
                setT = AccessTools.TypeByName("MojaveMask.MojaveSettings");
                stateT = AccessTools.TypeByName("MojaveMask.State");
                dlgSetT = AccessTools.TypeByName("MojaveMask.Dialog_MojaveSettings");
                dlgMaskT = AccessTools.TypeByName("MojaveMask.Dialog_ChooseMask");
                if (modT == null || stateT == null) return;

                fSettings = AccessTools.Field(modT, "settings");
                fBtnPos = AccessTools.Field(stateT, "buttonWindowPosition");
                fPendingSwap = AccessTools.Field(stateT, "pendingSwap");
                fPendingBlind = AccessTools.Field(stateT, "pendingSwapBlind");
                pIsEngineActive = AccessTools.Property(stateT, "IsEngineActive");
                mApplyMask = AccessTools.DeclaredMethod(stateT, "ApplyMask", new[] { typeof(StorytellerDef) });
                mEngage = AccessTools.DeclaredMethod(stateT, "EngageExternalHost", new[] { typeof(string) });
                mDisengage = AccessTools.DeclaredMethod(stateT, "DisengageExternalHost");
                mDoSwap = AccessTools.DeclaredMethod(stateT, "DoSwap", new[] { typeof(bool) });
                mCheckTimeSwap = AccessTools.DeclaredMethod(stateT, "CheckTimeSwap");

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_MojaveMask);
                int patched = 0;

                MP.RegisterSyncMethod(me, nameof(SyncApplyMask));
                MP.RegisterSyncMethod(me, nameof(SyncEngageExternal));
                MP.RegisterSyncMethod(me, nameof(SyncDisengageExternal));
                MP.RegisterSyncMethod(me, nameof(SyncDoSwap));

                // 1) Lock Dialog_MojaveSettings in MP so neither peer mutates live ModSettings mid-session
                if (dlgSetT != null)
                {
                    var mDraw = AccessTools.DeclaredMethod(dlgSetT, "DoWindowContents");
                    if (mDraw != null) { h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreLockSettingsDialog)) { priority = Priority.First }); patched++; }
                }
                // 2) Host-only Dialog_ChooseMask (peers close duplicate; host pick syncs ApplyMask)
                if (dlgMaskT != null)
                {
                    var mDraw = AccessTools.DeclaredMethod(dlgMaskT, "DoWindowContents");
                    if (mDraw != null) { h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreChooseMaskDraw)) { priority = Priority.First }); patched++; }
                }
                // 3) Sync ApplyMask / EngageExternalHost / DisengageExternalHost / UI DoSwap
                if (mApplyMask != null) { h.Patch(mApplyMask, prefix: new HarmonyMethod(me, nameof(PreApplyMask)) { priority = Priority.First }); patched++; }
                if (mEngage != null) { h.Patch(mEngage, prefix: new HarmonyMethod(me, nameof(PreEngage)) { priority = Priority.First }); patched++; }
                if (mDisengage != null) { h.Patch(mDisengage, prefix: new HarmonyMethod(me, nameof(PreDisengage)) { priority = Priority.First }); patched++; }
                if (mDoSwap != null)
                {
                    h.Patch(mDoSwap,
                        prefix: new HarmonyMethod(me, nameof(PreDoSwap)) { priority = Priority.First },
                        transpiler: new HarmonyMethod(me, nameof(TranspileStripWindowCheck)));
                    patched++;
                }
                // 4) Replace State.Tick in MP to strip per-PC Find.WindowStack branch
                var mTick = AccessTools.DeclaredMethod(stateT, "Tick");
                if (mTick != null && mCheckTimeSwap != null)
                {
                    h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(PreStateTick)) { priority = Priority.First });
                    patched++;
                }
                // 5) Prevent local window drag position from diverging on save
                var mExpose = AccessTools.DeclaredMethod(stateT, "ExposeData");
                if (mExpose != null && fBtnPos != null)
                {
                    h.Patch(mExpose, prefix: new HarmonyMethod(me, nameof(PreExposeResetBtnPos)));
                    patched++;
                }

                Log.Message($"{Tag}Patched {patched} MojaveMask hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreLockSettingsDialog(Window __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            Messages.Message("Mojave Mask settings are locked during an active multiplayer session.", MessageTypeDefOf.RejectInput, historical: false);
            __instance?.Close(false);
            return false;
        }

        private static bool PreChooseMaskDraw(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsHosting) return true;
            __instance?.Close(false);
            return false;
        }

        private static bool PreApplyMask(StorytellerDef mask)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSyncApply) return true;
            SyncApplyMask(mask);
            return false;
        }

        private static void SyncApplyMask(StorytellerDef mask)
        {
            if (mask == null || mApplyMask == null) return;
            inSyncApply = true;
            try
            {
                mApplyMask.Invoke(null, new object[] { mask });
                if (dlgMaskT != null && Find.WindowStack != null)
                {
                    var open = Find.WindowStack.Windows.Where(w => dlgMaskT.IsInstanceOfType(w)).ToList();
                    foreach (var w in open) w.Close(false);
                }
            }
            finally { inSyncApply = false; }
        }

        private static bool PreEngage(string key)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSyncEngage) return true;
            SyncEngageExternal(key);
            return false;
        }

        private static void SyncEngageExternal(string key)
        {
            if (string.IsNullOrEmpty(key) || mEngage == null) return;
            inSyncEngage = true;
            try { mEngage.Invoke(null, new object[] { key }); }
            finally { inSyncEngage = false; }
        }

        private static bool PreDisengage()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSyncDisengage) return true;
            SyncDisengageExternal();
            return false;
        }

        private static void SyncDisengageExternal()
        {
            if (mDisengage == null) return;
            inSyncDisengage = true;
            try { mDisengage.Invoke(null, null); }
            finally { inSyncDisengage = false; }
        }

        private static bool PreDoSwap(bool blind)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSyncSwap) return true;
            SyncDoSwap(blind);
            return false;
        }

        private static void SyncDoSwap(bool blind)
        {
            if (mDoSwap == null) return;
            inSyncSwap = true;
            try { mDoSwap.Invoke(null, new object[] { blind }); }
            finally { inSyncSwap = false; }
        }

        private static bool PreStateTick()
        {
            if (!MP.IsInMultiplayer) return true;
            if (pIsEngineActive != null && !(bool)pIsEngineActive.GetValue(null)) return false;
            if (fPendingSwap != null && (bool)fPendingSwap.GetValue(null))
            {
                fPendingSwap.SetValue(null, false);
                bool blind = fPendingBlind != null && (bool)fPendingBlind.GetValue(null);
                mDoSwap?.Invoke(null, new object[] { blind });
            }
            else if (Find.TickManager.TicksGame % 60 == 0)
            {
                mCheckTimeSwap?.Invoke(null, null);
            }
            return false;
        }

        private static bool AnyAbsorbWindowUnlessMp(IEnumerable<Window> windows, Func<Window, bool> pred)
        {
            if (MP.IsInMultiplayer) return false;
            return windows.Any(pred);
        }

        private static IEnumerable<CodeInstruction> TranspileStripWindowCheck(IEnumerable<CodeInstruction> instructions)
        {
            var mAny = typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == nameof(Enumerable.Any) && m.GetParameters().Length == 2)
                ?.MakeGenericMethod(typeof(Window));
            var mRep = AccessTools.Method(typeof(ProactiveW3_MojaveMask), nameof(AnyAbsorbWindowUnlessMp));
            foreach (var ci in instructions)
            {
                if (mAny != null && ci.Calls(mAny))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = mRep;
                }
                yield return ci;
            }
        }

        private static void PreExposeResetBtnPos()
        {
            if (MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving)
                fBtnPos.SetValue(null, Vector2.zero);
        }
    }

    // =========================================================================
    // P0 #2. Romina Ready (ferny.rominaready)
    //        Window_ReadyButton -> State.OnButtonClicked() and
    //        Window_PauseButton -> State.TogglePaused() mutate sim-read
    //        isReady / isPaused unsynced locally, and ExposeData saves local drag coords.
    // =========================================================================
    [MpCompatFor("ferny.rominaready")]
    internal class ProactiveW3_RominaReadyButtons
    {
        private const string Tag = "[MPCompat - ProactiveW3 RominaReady] ";
        private static Type stateT;
        private static FieldInfo fBtnPos, fPausePos;
        private static MethodInfo mOnClicked, mTogglePaused;
        private static bool inSyncClick, inSyncPause;

        public ProactiveW3_RominaReadyButtons(ModContentPack mod)
        {
            try
            {
                stateT = AccessTools.TypeByName("RominaReady.State");
                if (stateT == null) return;
                fBtnPos = AccessTools.Field(stateT, "buttonWindowPosition");
                fPausePos = AccessTools.Field(stateT, "pauseButtonWindowPosition");
                mOnClicked = AccessTools.DeclaredMethod(stateT, "OnButtonClicked");
                mTogglePaused = AccessTools.DeclaredMethod(stateT, "TogglePaused");

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_RominaReadyButtons);
                int patched = 0;

                MP.RegisterSyncMethod(me, nameof(SyncOnButtonClicked));
                MP.RegisterSyncMethod(me, nameof(SyncTogglePaused));

                if (mOnClicked != null) { h.Patch(mOnClicked, prefix: new HarmonyMethod(me, nameof(PreOnClicked)) { priority = Priority.First }); patched++; }
                if (mTogglePaused != null) { h.Patch(mTogglePaused, prefix: new HarmonyMethod(me, nameof(PreTogglePaused)) { priority = Priority.First }); patched++; }
                var mExpose = AccessTools.DeclaredMethod(stateT, "ExposeData");
                if (mExpose != null) { h.Patch(mExpose, prefix: new HarmonyMethod(me, nameof(PreExposeResetPositions))); patched++; }

                Log.Message($"{Tag}Patched {patched} RominaReady button sync & position hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreOnClicked()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSyncClick) return true;
            SyncOnButtonClicked();
            return false;
        }

        private static void SyncOnButtonClicked()
        {
            if (mOnClicked == null) return;
            inSyncClick = true;
            try { mOnClicked.Invoke(null, null); }
            finally { inSyncClick = false; }
        }

        private static bool PreTogglePaused()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSyncPause) return true;
            SyncTogglePaused();
            return false;
        }

        private static void SyncTogglePaused()
        {
            if (mTogglePaused == null) return;
            inSyncPause = true;
            try { mTogglePaused.Invoke(null, null); }
            finally { inSyncPause = false; }
        }

        private static void PreExposeResetPositions()
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving) return;
            fBtnPos?.SetValue(null, Vector2.zero);
            fPausePos?.SetValue(null, Vector2.zero);
        }
    }

    // =========================================================================
    // P0 #3–#5. CVN Mechanoid Warfare Core (shunthewitch.cvnmechanoidwarfarecore)
    //           Reinforcement.dll & Reinforcement_VF.dll:
    //           - CompFireSupportTileTargetter.CallReinforcementOnWorldTile / CallFireSupportOnWorldTile
    //           - CompUseEffect_CallReinforcement.DoEffect (+ Find.CurrentMap in DoRaidOnTarget/ActivateEvent)
    //           - CompUseEffect_FireSupport.DoEffect
    // =========================================================================
    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    internal class ProactiveW3_CvnReinforcement
    {
        private const string Tag = "[MPCompat - ProactiveW3 CVN Reinforcement] ";
        private static readonly List<Type> TileTargetterTypes = new();
        private static readonly List<Type> CallReinfTypes = new();
        private static readonly List<Type> FireSuppTypes = new();

        public ProactiveW3_CvnReinforcement(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_CvnReinforcement);
                int patched = 0;

                MP.RegisterSyncMethod(me, nameof(SyncTileReinforcement)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncTileFireSupport)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncUseCallReinforcement)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncUseFireSupport)).CancelIfAnyArgNull();

                // Scan ALL loaded Reinforcement assemblies (both Reinforcement.dll and Reinforcement_VF.dll)
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var an = asm.GetName().Name;
                    if (an != "Reinforcement" && an != "Reinforcement_VF") continue;

                    var tTile = asm.GetType("Reinforcement.CompFireSupportTileTargetter");
                    if (tTile != null)
                    {
                        TileTargetterTypes.Add(tTile);
                        var mCR = AccessTools.DeclaredMethod(tTile, "CallReinforcementOnWorldTile", new[] { typeof(Pawn) });
                        var mFS = AccessTools.DeclaredMethod(tTile, "CallFireSupportOnWorldTile", new[] { typeof(Pawn) });
                        if (mCR != null) { h.Patch(mCR, prefix: new HarmonyMethod(me, nameof(PreCallReinfWorldTile)) { priority = Priority.First }); patched++; }
                        if (mFS != null) { h.Patch(mFS, prefix: new HarmonyMethod(me, nameof(PreCallFireSupportWorldTile)) { priority = Priority.First }); patched++; }
                    }

                    var tReinf = asm.GetType("Reinforcement.CompUseEffect_CallReinforcement");
                    if (tReinf != null)
                    {
                        CallReinfTypes.Add(tReinf);
                        var mDo = AccessTools.DeclaredMethod(tReinf, "DoEffect", new[] { typeof(Pawn) });
                        var mRaid = AccessTools.DeclaredMethod(tReinf, "DoRaidOnTarget", new[] { typeof(IntVec3), typeof(Map) });
                        var mAct = AccessTools.DeclaredMethod(tReinf, "ActivateEvent");
                        if (mDo != null) { h.Patch(mDo, prefix: new HarmonyMethod(me, nameof(PreUseCallReinfDoEffect)) { priority = Priority.First }); patched++; }
                        if (mRaid != null) { h.Patch(mRaid, transpiler: new HarmonyMethod(me, nameof(TranspileRaidCurrentMap))); patched++; }
                        if (mAct != null) { h.Patch(mAct, transpiler: new HarmonyMethod(me, nameof(TranspileActivateCurrentMap))); patched++; }
                    }

                    var tFire = asm.GetType("Reinforcement.CompUseEffect_FireSupport");
                    if (tFire != null)
                    {
                        FireSuppTypes.Add(tFire);
                        var mDo = AccessTools.DeclaredMethod(tFire, "DoEffect", new[] { typeof(Pawn) });
                        if (mDo != null) { h.Patch(mDo, prefix: new HarmonyMethod(me, nameof(PreUseFireSuppDoEffect)) { priority = Priority.First }); patched++; }
                    }
                }

                Log.Message($"{Tag}Patched {patched} CVN Reinforcement hooks across {TileTargetterTypes.Count}/{CallReinfTypes.Count}/{FireSuppTypes.Count} assemblies.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreCallReinfWorldTile(ThingComp __instance, Pawn usedPawn)
        {
            if (!MP.IsInMultiplayer || __instance?.parent == null) return true;
            if (!MP.IsHosting) return false;
            var t = __instance.GetType();
            var mAllied = AccessTools.Method(t, "AlliedPawnOnMap", new[] { typeof(Map) });
            var mParams = AccessTools.Method(t, "GetTargetingParameterReinforcement");
            var mVal = AccessTools.Method(t, "ValidateGlobalTarget", new[] { typeof(GlobalTargetInfo) });
            if (mAllied == null || mParams == null) return false;

            var parent = __instance.parent;
            CameraJumper.TryJump(CameraJumper.GetWorldTarget(usedPawn));
            Func<GlobalTargetInfo, bool> validator = mVal == null ? null : (g => mVal.Invoke(__instance, new object[] { g }) is true);
            Find.WorldTargeter.BeginTargeting(g =>
            {
                if (g.WorldObject is MapParent { HasMap: true } mp)
                {
                    var allied = mAllied.Invoke(__instance, new object[] { mp.Map }) as Pawn;
                    if (allied != null)
                    {
                        CameraJumper.TryJump(allied);
                        var tp = mParams.Invoke(__instance, null) as TargetingParameters;
                        Find.Targeter.BeginTargeting(tp, x =>
                        {
                            if (Find.CurrentMap == mp.Map && x.Cell.InBounds(mp.Map))
                                SyncTileReinforcement(parent, usedPawn, mp.Map.uniqueID, x.Cell);
                        });
                    }
                }
                return false;
            }, canTargetTiles: true, null, closeWorldTabWhenFinished: false, null, null, validator);
            return false;
        }

        private static void SyncTileReinforcement(ThingWithComps parent, Pawn usedPawn, int targetMapId, IntVec3 cell)
        {
            var targetMap = Find.Maps?.FirstOrDefault(m => m.uniqueID == targetMapId);
            if (parent == null || parent.Destroyed || targetMap == null || !cell.InBounds(targetMap)) return;
            var comp = parent.AllComps?.FirstOrDefault(c => TileTargetterTypes.Contains(c.GetType()));
            if (comp == null) return;
            var t = comp.GetType();
            AccessTools.Method(t, "DoRaidOnTarget", new[] { typeof(IntVec3), typeof(Map) })?.Invoke(comp, new object[] { cell, targetMap });
            var fCall = AccessTools.Field(t, "compCallReinforcement");
            var callComp = fCall?.GetValue(comp);
            var callProps = callComp != null ? AccessTools.Property(callComp.GetType(), "Props")?.GetValue(callComp) : null;
            var effDef = callProps != null ? AccessTools.Field(callProps.GetType(), "effecterOnTarget")?.GetValue(callProps) as EffecterDef : null;
            if (effDef != null) { var e = effDef.Spawn(cell, targetMap); e.Cleanup(); }
            SoundDefOf.Click.PlayOneShotOnCamera();
            var props = AccessTools.Property(t, "Props")?.GetValue(comp);
            if (props != null && AccessTools.Field(props.GetType(), "isDestroySelfAfterUse")?.GetValue(props) is true && !parent.Destroyed)
                parent.Destroy();
        }

        private static bool PreCallFireSupportWorldTile(ThingComp __instance, Pawn usedPawn)
        {
            if (!MP.IsInMultiplayer || __instance?.parent == null) return true;
            if (!MP.IsHosting) return false;
            var t = __instance.GetType();
            var mAllied = AccessTools.Method(t, "AlliedPawnOnMap", new[] { typeof(Map) });
            var mParams = AccessTools.Method(t, "GetTargetingParameters", new[] { typeof(float) });
            var mVal = AccessTools.Method(t, "ValidateGlobalTarget", new[] { typeof(GlobalTargetInfo) });
            var props = AccessTools.Property(t, "Props")?.GetValue(__instance);
            float radius = props != null && AccessTools.Field(props.GetType(), "radius")?.GetValue(props) is float r ? r : 5f;
            if (mAllied == null || mParams == null) return false;

            var parent = __instance.parent;
            CameraJumper.TryJump(CameraJumper.GetWorldTarget(usedPawn));
            Func<GlobalTargetInfo, bool> validator = mVal == null ? null : (g => mVal.Invoke(__instance, new object[] { g }) is true);
            Find.WorldTargeter.BeginTargeting(g =>
            {
                if (g.WorldObject is MapParent { HasMap: true } mp)
                {
                    var allied = mAllied.Invoke(__instance, new object[] { mp.Map }) as Pawn;
                    if (allied != null)
                    {
                        CameraJumper.TryJump(allied);
                        var tp = mParams.Invoke(__instance, new object[] { radius }) as TargetingParameters;
                        Find.Targeter.BeginTargeting(tp, x =>
                        {
                            if (Find.CurrentMap == mp.Map && x.Cell.InBounds(mp.Map))
                                SyncTileFireSupport(parent, usedPawn, mp.Map.uniqueID, x.Cell);
                        });
                    }
                }
                return false;
            }, canTargetTiles: true, null, closeWorldTabWhenFinished: false, null, null, validator);
            return false;
        }

        private static void SyncTileFireSupport(ThingWithComps parent, Pawn usedPawn, int targetMapId, IntVec3 cell)
        {
            var targetMap = Find.Maps?.FirstOrDefault(m => m.uniqueID == targetMapId);
            if (parent == null || parent.Destroyed || targetMap == null || !cell.InBounds(targetMap)) return;
            var comp = parent.AllComps?.FirstOrDefault(c => TileTargetterTypes.Contains(c.GetType()));
            if (comp == null) return;
            var t = comp.GetType();
            var fFire = AccessTools.Field(t, "compFireSupport");
            var fireComp = fFire?.GetValue(comp);
            var fireProps = fireComp != null ? AccessTools.Property(fireComp.GetType(), "Props")?.GetValue(fireComp) : null;
            var fireDef = fireProps != null ? AccessTools.Field(fireProps.GetType(), "fireSupportThing")?.GetValue(fireProps) as ThingDef : null;
            if (fireDef != null)
            {
                var fs = ThingMaker.MakeThing(fireDef);
                AccessTools.Field(fs.GetType(), "instigator")?.SetValue(fs, usedPawn);
                GenSpawn.Spawn(fs, cell, targetMap);
            }
            var effDef = fireProps != null ? AccessTools.Field(fireProps.GetType(), "effecterOnTarget")?.GetValue(fireProps) as EffecterDef : null;
            if (effDef != null) effDef.Spawn(cell, targetMap);
            SoundDefOf.Click.PlayOneShotOnCamera();
            var props = AccessTools.Property(t, "Props")?.GetValue(comp);
            if (props != null && AccessTools.Field(props.GetType(), "isDestroySelfAfterUse")?.GetValue(props) is true && !parent.Destroyed)
                parent.Destroy();
        }

        private static bool PreUseCallReinfDoEffect(ThingComp __instance, Pawn usedBy)
        {
            if (!MP.IsInMultiplayer || __instance?.parent == null) return true;
            var t = __instance.GetType();
            var props = AccessTools.Property(t, "Props")?.GetValue(__instance);
            if (props == null) return true;
            if (AccessTools.Field(props.GetType(), "isEdgeSpawn")?.GetValue(props) is true) return true;

            // Non-edge spawn: run self-effecter deterministically on all peers, open targeter only on host
            var effSelf = AccessTools.Field(props.GetType(), "effecterOnSelf")?.GetValue(props) as EffecterDef;
            if (effSelf != null && usedBy != null && usedBy.MapHeld != null)
            {
                var e = effSelf.Spawn(usedBy.PositionHeld, usedBy.MapHeld);
                e.Cleanup();
            }
            if (MP.IsHosting)
            {
                var targetMap = __instance.parent.MapHeld ?? usedBy?.MapHeld;
                var mParams = AccessTools.Method(t, "GetTargetingParameters");
                var tp = mParams?.Invoke(__instance, null) as TargetingParameters;
                var parent = __instance.parent;
                if (tp != null && targetMap != null)
                {
                    if (Find.CurrentMap != targetMap)
                        CameraJumper.TryJump(parent.PositionHeld, targetMap, CameraJumper.MovementMode.Cut);
                    Find.Targeter.BeginTargeting(tp, x =>
                    {
                        if (Find.CurrentMap == targetMap && x.Cell.InBounds(targetMap))
                            SyncUseCallReinforcement(parent, usedBy, x.Cell);
                    });
                }
            }
            return false;
        }

        private static void SyncUseCallReinforcement(ThingWithComps parent, Pawn usedBy, IntVec3 cell)
        {
            if (parent == null || parent.Destroyed) return;
            var map = parent.MapHeld ?? usedBy?.MapHeld;
            if (map == null || !Find.Maps.Contains(map) || !cell.InBounds(map)) return;
            var comp = parent.AllComps?.FirstOrDefault(c => CallReinfTypes.Contains(c.GetType()));
            if (comp == null) return;
            var t = comp.GetType();
            AccessTools.Method(t, "DoRaidOnTarget", new[] { typeof(IntVec3), typeof(Map) })?.Invoke(comp, new object[] { cell, map });
            var props = AccessTools.Property(t, "Props")?.GetValue(comp);
            var effDef = props != null ? AccessTools.Field(props.GetType(), "effecterOnTarget")?.GetValue(props) as EffecterDef : null;
            if (effDef != null) { var e = effDef.Spawn(cell, map); e.Cleanup(); }
            SoundDefOf.Click.PlayOneShotOnCamera();
            if (props != null && AccessTools.Field(props.GetType(), "isDestroySelfAfterUse")?.GetValue(props) is true && !parent.Destroyed)
                parent.Destroy();
        }

        private static bool PreUseFireSuppDoEffect(ThingComp __instance, Pawn usedBy)
        {
            if (!MP.IsInMultiplayer || __instance?.parent == null) return true;
            if (!MP.IsHosting) return false;
            var t = __instance.GetType();
            var props = AccessTools.Property(t, "Props")?.GetValue(__instance);
            float radius = props != null && AccessTools.Field(props.GetType(), "radius")?.GetValue(props) is float r ? r : 5f;
            var mParams = AccessTools.Method(t, "GetTargetingParameters", new[] { typeof(float) });
            var tp = mParams?.Invoke(__instance, new object[] { radius }) as TargetingParameters;
            var targetMap = usedBy?.MapHeld ?? __instance.parent.MapHeld;
            var parent = __instance.parent;
            if (tp != null && targetMap != null)
            {
                if (Find.CurrentMap != targetMap)
                    CameraJumper.TryJump(parent.PositionHeld, targetMap, CameraJumper.MovementMode.Cut);
                Find.Targeter.BeginTargeting(tp, x =>
                {
                    if (Find.CurrentMap == targetMap && x.Cell.InBounds(targetMap))
                        SyncUseFireSupport(parent, usedBy, x.Cell);
                });
            }
            return false;
        }

        private static void SyncUseFireSupport(ThingWithComps parent, Pawn usedBy, IntVec3 cell)
        {
            if (parent == null || parent.Destroyed) return;
            var map = usedBy?.MapHeld ?? parent.MapHeld;
            if (map == null || !Find.Maps.Contains(map) || !cell.InBounds(map)) return;
            var comp = parent.AllComps?.FirstOrDefault(c => FireSuppTypes.Contains(c.GetType()));
            if (comp == null) return;
            var t = comp.GetType();
            var props = AccessTools.Property(t, "Props")?.GetValue(comp);
            var fireDef = props != null ? AccessTools.Field(props.GetType(), "fireSupportThing")?.GetValue(props) as ThingDef : null;
            if (fireDef != null)
            {
                var fs = ThingMaker.MakeThing(fireDef);
                AccessTools.Field(fs.GetType(), "instigator")?.SetValue(fs, usedBy);
                GenSpawn.Spawn(fs, cell, map);
            }
            var effDef = props != null ? AccessTools.Field(props.GetType(), "effecterOnTarget")?.GetValue(props) as EffecterDef : null;
            if (effDef != null) effDef.Spawn(cell, map);
            SoundDefOf.Click.PlayOneShotOnCamera();
            if (props != null && AccessTools.Field(props.GetType(), "isDestroySelfAfterUse")?.GetValue(props) is true && !parent.Destroyed)
                parent.Destroy();
        }

        private static IEnumerable<CodeInstruction> TranspileRaidCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            var mCurMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            foreach (var ci in instructions)
            {
                if (ci.Calls(mCurMap))
                {
                    var rep = new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return rep;
                }
                else
                    yield return ci;
            }
        }

        private static Map MapOfComp(ThingComp comp) => comp?.parent?.MapHeld ?? Find.AnyPlayerHomeMap;

        private static IEnumerable<CodeInstruction> TranspileActivateCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            var mCurMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var mHelper = AccessTools.Method(typeof(ProactiveW3_CvnReinforcement), nameof(MapOfComp));
            foreach (var ci in instructions)
            {
                if (ci.Calls(mCurMap))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    yield return new CodeInstruction(OpCodes.Call, mHelper);
                }
                else
                    yield return ci;
            }
        }
    }

    // =========================================================================
    // P0 #6. BioReactor (mlie.bioreactor)
    //        JobDriver_EnterBioReactor opens unsynced confirmation modal when
    //        !isPlayerEjectable && FreeColonists <= 1; confirm DeSpawns pawn
    //        and calls pod.TryAcceptThing unsynced.
    // =========================================================================
    [MpCompatFor("mlie.bioreactor")]
    internal class ProactiveW3_BioReactor
    {
        private const string Tag = "[MPCompat - ProactiveW3 BioReactor] ";
        private static Type podType;
        private static MethodInfo mTryAccept;

        public ProactiveW3_BioReactor(ModContentPack mod)
        {
            try
            {
                var drvT = AccessTools.TypeByName("BioReactor.JobDriver_EnterBioReactor");
                podType = AccessTools.TypeByName("BioReactor.Building_BioReactor");
                if (drvT == null || podType == null) return;
                mTryAccept = AccessTools.Method(podType, "TryAcceptThing", new[] { typeof(Thing), typeof(bool) })
                    ?? AccessTools.Method(podType, "TryAcceptThing", new[] { typeof(Thing) });
                var mToils = AccessTools.DeclaredMethod(drvT, "MakeNewToils");
                if (mToils == null || mTryAccept == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_BioReactor);
                MP.RegisterSyncMethod(me, nameof(SyncEnterBioReactor)).CancelIfAnyArgNull();
                h.Patch(mToils, postfix: new HarmonyMethod(me, nameof(PostMakeNewToils)));
                Log.Message($"{Tag}Patched JobDriver_EnterBioReactor confirmation modal sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<Toil> PostMakeNewToils(IEnumerable<Toil> __result, JobDriver __instance)
        {
            var list = __result.ToList();
            if (MP.IsInMultiplayer && list.Count > 0)
            {
                var last = list[list.Count - 1];
                var drv = __instance;
                last.initAction = () =>
                {
                    var actor = drv.pawn;
                    var pod = actor?.CurJob?.targetA.Thing;
                    if (actor == null || pod == null || !podType.IsInstanceOfType(pod)) return;
                    if (!pod.def.building.isPlayerEjectable && actor.Map != null && actor.Map.mapPawns.FreeColonistsSpawnedOrInPlayerEjectablePodsCount <= 1)
                    {
                        if (MP.IsHosting)
                        {
                            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                                "CasketWarning".Translate(actor.Named("PAWN")).AdjustedFor(actor),
                                () => SyncEnterBioReactor(actor, pod)));
                        }
                    }
                    else
                    {
                        DoAccept(actor, pod);
                    }
                };
            }
            return list;
        }

        private static void DoAccept(Pawn actor, Thing pod)
        {
            if (actor == null || !actor.Spawned || actor.Destroyed || pod == null || pod.Destroyed) return;
            var map = actor.Map;
            var pos = actor.Position;
            actor.DeSpawn(DestroyMode.Vanish);
            var pars = mTryAccept.GetParameters();
            object res = pars.Length == 2
                ? mTryAccept.Invoke(pod, new object[] { actor, true })
                : mTryAccept.Invoke(pod, new object[] { actor });
            if (res is bool ok && !ok && !actor.Spawned && !actor.Destroyed && map != null && Find.Maps.Contains(map))
                GenSpawn.Spawn(actor, pos, map);
        }

        private static void SyncEnterBioReactor(Pawn actor, Thing pod) => DoAccept(actor, pod);
    }

    // =========================================================================
    // P0 #7. Big & Small Framework (redmattis.betterprerequisites)
    //        CompProperties_IncorporateEffect.IncorporateGenes opens Dialog_PickGenes
    //        on all peers; Accept() calls GainGene unsynced.
    // =========================================================================
    [MpCompatFor("redmattis.betterprerequisites")]
    internal class ProactiveW3_BigAndSmallPickGenes
    {
        private const string Tag = "[MPCompat - ProactiveW3 BigAndSmall PickGenes] ";
        private static Type dlgT, scalerT;
        private static FieldInfo fCaster, fSelectedGene;
        private static MethodInfo mGainGene, mInvalidateLater;

        public ProactiveW3_BigAndSmallPickGenes(ModContentPack mod)
        {
            try
            {
                dlgT = AccessTools.TypeByName("BigAndSmall.Dialog_PickGenes");
                scalerT = AccessTools.TypeByName("BigAndSmall.HumanoidPawnScaler");
                if (dlgT == null) return;
                fCaster = AccessTools.Field(dlgT, "caster");
                fSelectedGene = AccessTools.Field(dlgT, "selectedGene");
                mGainGene = AccessTools.DeclaredMethod(dlgT, "GainGene", new[] { typeof(Pawn), typeof(GeneDef) });
                mInvalidateLater = scalerT == null ? null : AccessTools.Method(scalerT, "GetInvalidateLater", new[] { typeof(Pawn) });
                var mAccept = AccessTools.DeclaredMethod(dlgT, "Accept");
                var mDraw = AccessTools.DeclaredMethod(dlgT, "DoWindowContents");
                if (mAccept == null || mGainGene == null || fCaster == null || fSelectedGene == null) return;

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_BigAndSmallPickGenes);
                MP.RegisterSyncMethod(me, nameof(SyncPickGene)).CancelIfAnyArgNull();
                h.Patch(mAccept, prefix: new HarmonyMethod(me, nameof(PreAccept)) { priority = Priority.First });
                if (mDraw != null) h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreDrawHostOnly)) { priority = Priority.First });
                Log.Message($"{Tag}Patched Dialog_PickGenes host-only & synced Accept.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreDrawHostOnly(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsHosting) return true;
            __instance?.Close(false);
            return false;
        }

        private static bool PreAccept(Window __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return true;
            var caster = fCaster.GetValue(__instance) as Pawn;
            var gene = fSelectedGene.GetValue(__instance) as GeneDef;
            if (caster != null && gene != null)
            {
                SyncPickGene(caster, gene);
                __instance.Close(false);
            }
            return false;
        }

        private static void SyncPickGene(Pawn caster, GeneDef gene)
        {
            if (caster == null || caster.Destroyed || caster.genes == null || gene == null) return;
            mGainGene.Invoke(null, new object[] { caster, gene });
            mInvalidateLater?.Invoke(null, new object[] { caster });
        }
    }

    // =========================================================================
    // P0 #8 + P1 #10. Vanilla Gravship Expanded (vanillaexpanded.gravship)
    //                 - QuestPart_SpawnThingInteractive opens unsynced Targeter
    //                 - Window_RenameAsteroid mutates saved spaceMapParent.Name unsynced
    // =========================================================================
    [MpCompatFor("vanillaexpanded.gravship")]
    internal class ProactiveW3_VanillaGravshipExpanded
    {
        private const string Tag = "[MPCompat - ProactiveW3 VGE Gravship] ";
        private static readonly Queue<Action> TargeterQueue = new();
        private static readonly List<(int questId, int partIdx, int mapId)> PendingSpawns = new();
        private static Action activeOpen;
        private static Type qpT, defOfT, renameWinT;
        private static FieldInfo fInSignal, fMapParent, fMapParentOfPawn, fThing, fSpawned, fFactionForSpot, fDefDamaged, fRenameWorldObj;
        private static PropertyInfo pMapParent;
        private static MethodInfo mCanLandHere, mSpawnThingAt;

        public ProactiveW3_VanillaGravshipExpanded(ModContentPack mod)
        {
            try
            {
                qpT = AccessTools.TypeByName("VanillaGravshipExpanded.QuestPart_SpawnThingInteractive");
                defOfT = AccessTools.TypeByName("VanillaGravshipExpanded.VGEDefOf");
                renameWinT = AccessTools.TypeByName("VanillaGravshipExpanded.Window_RenameAsteroid");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_VanillaGravshipExpanded);
                int patched = 0;

                if (qpT != null)
                {
                    fInSignal = AccessTools.Field(qpT, "inSignal");
                    fMapParent = AccessTools.Field(qpT, "mapParent");
                    fMapParentOfPawn = AccessTools.Field(qpT, "mapParentOfPawn");
                    fThing = AccessTools.Field(qpT, "thing");
                    fSpawned = AccessTools.Field(qpT, "spawned");
                    fFactionForSpot = AccessTools.Field(qpT, "factionForFindingSpot");
                    pMapParent = AccessTools.Property(qpT, "MapParent");
                    mCanLandHere = AccessTools.Method(qpT, "CanLandHere");
                    mSpawnThingAt = AccessTools.DeclaredMethod(qpT, "SpawnThingAt");
                    fDefDamaged = defOfT == null ? null : AccessTools.Field(defOfT, "VGE_StartingGravjumperDamaged");

                    var mNotify = AccessTools.DeclaredMethod(qpT, "Notify_QuestSignalReceived");
                    if (mNotify != null && mSpawnThingAt != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSpawnThingInteractive));
                        h.Patch(mNotify, prefix: new HarmonyMethod(me, nameof(PreNotifyQuestSignal)) { priority = Priority.First });
                        h.Patch(AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootUpdate)), postfix: new HarmonyMethod(me, nameof(DrainQueue)));
                        h.Patch(AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"), postfix: new HarmonyMethod(me, nameof(PostExposePendingSpawns)));
                        h.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), postfix: new HarmonyMethod(me, nameof(PostFinalizeRestoreSpawns)));
                        patched++;
                    }
                }

                if (renameWinT != null)
                {
                    fRenameWorldObj = AccessTools.Field(renameWinT, "worldObject");
                    var mDraw = AccessTools.DeclaredMethod(renameWinT, "DoWindowContents");
                    if (mDraw != null && fRenameWorldObj != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRenameAsteroid)).CancelIfAnyArgNull();
                        h.Patch(mDraw,
                            prefix: new HarmonyMethod(me, nameof(PreRenameDraw)) { priority = Priority.First },
                            postfix: new HarmonyMethod(me, nameof(PostRenameDraw)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} VanillaGravshipExpanded hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostExposePendingSpawns()
        {
            if (!MP.IsInMultiplayer && Scribe.mode != LoadSaveMode.LoadingVars) return;
            var qIds = PendingSpawns.Select(x => x.questId).ToList();
            var pIdxs = PendingSpawns.Select(x => x.partIdx).ToList();
            var mIds = PendingSpawns.Select(x => x.mapId).ToList();
            Scribe_Collections.Look(ref qIds, "MPCompat_VGE_PendingQuestIds", LookMode.Value);
            Scribe_Collections.Look(ref pIdxs, "MPCompat_VGE_PendingPartIdxs", LookMode.Value);
            Scribe_Collections.Look(ref mIds, "MPCompat_VGE_PendingMapIds", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                PendingSpawns.Clear();
                if (qIds != null && pIdxs != null && mIds != null)
                {
                    int n = Math.Min(qIds.Count, Math.Min(pIdxs.Count, mIds.Count));
                    for (int i = 0; i < n; i++) PendingSpawns.Add((qIds[i], pIdxs[i], mIds[i]));
                }
            }
        }

        private static void PostFinalizeRestoreSpawns()
        {
            TargeterQueue.Clear();
            activeOpen = null;
            if (!MP.IsInMultiplayer || !MP.IsHosting) return;
            foreach (var entry in PendingSpawns.ToList())
                EnqueueHostTargeter(entry.questId, entry.partIdx, entry.mapId);
        }

        private static void EnqueueHostTargeter(int questId, int partIdx, int mapId)
        {
            TargeterQueue.Enqueue(() =>
            {
                var quest = Find.QuestManager?.QuestsListForReading?.FirstOrDefault(q => q.id == questId);
                var qp = (quest != null && partIdx >= 0 && partIdx < quest.PartsListForReading.Count) ? quest.PartsListForReading[partIdx] : null;
                var map = Find.Maps?.FirstOrDefault(m => m.uniqueID == mapId);
                if (qp == null || !qpT.IsInstanceOfType(qp) || (bool)(fSpawned?.GetValue(qp) ?? false) || map == null)
                {
                    activeOpen = null;
                    return;
                }
                var damagedDef = fDefDamaged?.GetValue(null) as ThingDef;
                bool picked = false;
                if (Find.CurrentMap != map)
                    CameraJumper.TryJump(map.Center, map, CameraJumper.MovementMode.Cut);
                var tp = new TargetingParameters
                {
                    canTargetLocations = true,
                    validator = t => mCanLandHere == null || damagedDef == null || (bool)mCanLandHere.Invoke(qp, new object[] { t.Cell, map, damagedDef })
                };
                Find.WindowStack.WindowOfType<MainTabWindow_Quests>()?.Close();
                Find.Targeter.BeginTargeting(tp, t =>
                {
                    if (Find.CurrentMap != map || !t.Cell.InBounds(map)) return;
                    picked = true;
                    activeOpen = null;
                    SyncSpawnThingInteractive(questId, partIdx, map.uniqueID, t.Cell);
                }, null, () =>
                {
                    activeOpen = null;
                    if (!picked) SyncSpawnThingInteractive(questId, partIdx, map.uniqueID, IntVec3.Invalid);
                });
            });
        }

        private static void DrainQueue()
        {
            if (!MP.IsInMultiplayer || !MP.IsHosting || Find.Targeter == null || Find.Targeter.IsTargeting) return;
            if (activeOpen == null && TargeterQueue.Count > 0) activeOpen = TargeterQueue.Dequeue();
            activeOpen?.Invoke();
        }

        private static bool PreNotifyQuestSignal(QuestPart __instance, Signal signal)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var inSig = fInSignal?.GetValue(__instance) as string;
            if (signal.tag != inSig) return true;

            var mp = pMapParent?.GetValue(__instance) as MapParent;
            if (mp == null || mp.Destroyed)
            {
                fMapParentOfPawn?.SetValue(__instance, null);
                mp = __instance.quest?.TryFindNewSuitableMapParentForRetarget();
                fMapParent?.SetValue(__instance, mp);
            }
            var map = mp?.Map;
            if (map == null) return false;

            int questId = __instance.quest?.id ?? -1;
            int partIdx = __instance.quest?.PartsListForReading.IndexOf(__instance) ?? -1;
            if (questId >= 0 && partIdx >= 0 && !PendingSpawns.Any(x => x.questId == questId && x.partIdx == partIdx))
                PendingSpawns.Add((questId, partIdx, map.uniqueID));

            if (MP.IsHosting && questId >= 0 && partIdx >= 0)
                EnqueueHostTargeter(questId, partIdx, map.uniqueID);
            return false;
        }

        private static void SyncSpawnThingInteractive(int questId, int partIdx, int mapId, IntVec3 cell)
        {
            PendingSpawns.RemoveAll(x => x.questId == questId && x.partIdx == partIdx);
            var map = Find.Maps?.FirstOrDefault(m => m.uniqueID == mapId);
            if (map == null) return;
            var quest = Find.QuestManager?.QuestsListForReading?.FirstOrDefault(q => q.id == questId);
            if (quest == null || partIdx < 0 || partIdx >= quest.PartsListForReading.Count) return;
            var qp = quest.PartsListForReading[partIdx];
            if (qp == null || !qpT.IsInstanceOfType(qp)) return;
            if (fSpawned != null && (bool)fSpawned.GetValue(qp)) return;

            IntVec3 spawnCell = cell.IsValid && cell.InBounds(map) ? cell : IntVec3.Invalid;
            if (!spawnCell.IsValid)
            {
                var damagedDef = fDefDamaged?.GetValue(null) as ThingDef;
                var thing = fThing?.GetValue(qp) as Thing;
                var fac = fFactionForSpot?.GetValue(qp) as Faction;
                if (CellFinder.TryFindRandomCell(map, c => DropCellFinder.IsGoodDropSpot(c, map, false, false)
                    && (mCanLandHere == null || damagedDef == null || (bool)mCanLandHere.Invoke(qp, new object[] { c, map, damagedDef })), out var res))
                    spawnCell = res;
                else if (thing != null && DropCellFinder.FindSafeLandingSpot(out res, fac, map, 35, 15, 25, thing.def.size))
                    spawnCell = res;
                else
                    spawnCell = DropCellFinder.RandomDropSpot(map);
            }
            mSpawnThingAt.Invoke(qp, new object[] { spawnCell, map });
        }

        private static bool PreRenameDraw(Window __instance, out string __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer) return true;
            if (!MP.IsHosting) { __instance?.Close(false); return false; }
            if (fRenameWorldObj.GetValue(__instance) is SpaceMapParent smp) __state = smp.Name;
            return true;
        }

        private static void PostRenameDraw(Window __instance, string __state)
        {
            if (!MP.IsInMultiplayer || !MP.IsHosting) return;
            if (fRenameWorldObj.GetValue(__instance) is SpaceMapParent smp && smp.Name != __state)
            {
                string chosen = smp.Name;
                smp.Name = __state;
                SyncRenameAsteroid(smp, chosen);
            }
        }

        private static void SyncRenameAsteroid(WorldObject wo, string newName)
        {
            if (wo is SpaceMapParent smp && !smp.Destroyed)
                smp.Name = newName;
        }
    }

    // =========================================================================
    // P0 #9. Vanilla Quests Expanded - The Ancients (vanillaquestsexpanded.ancients)
    //        - Building_ArchogenInjector.HandleSuccessOutcome opens Window_GeneChoice
    //        - Building_ArchogenInjector.OnAccept opens Window_ArchiteInjection
    //          (ConfirmInjection / CancelProcess unsynced)
    // =========================================================================
    [MpCompatFor("vanillaquestsexpanded.ancients")]
    internal class ProactiveW3_VqeAncientsInjector
    {
        private const string Tag = "[MPCompat - ProactiveW3 VQE Ancients] ";
        private static readonly Dictionary<int, (Building injector, Pawn pawn, List<GeneDef> allArchite)> PendingChoices = new();
        private static Type injT, winChoiceT, winInjT;
        private static FieldInfo fOnGenesSelected, fSelectedArchite, fSelectedSide, fGenArchite, fGenSide;
        private static MethodInfo mAddRandSide, mPostSuccess;

        public ProactiveW3_VqeAncientsInjector(ModContentPack mod)
        {
            try
            {
                injT = AccessTools.TypeByName("VanillaQuestsExpandedAncients.Building_ArchogenInjector");
                winChoiceT = AccessTools.TypeByName("VanillaQuestsExpandedAncients.Window_GeneChoice");
                winInjT = AccessTools.TypeByName("VanillaQuestsExpandedAncients.Window_ArchiteInjection");
                if (injT == null) return;

                fGenArchite = AccessTools.Field(injT, "generatedArchiteGene");
                fGenSide = AccessTools.Field(injT, "generatedSideEffectGene");
                mAddRandSide = AccessTools.DeclaredMethod(injT, "AddRandomSideEffectGene", new[] { typeof(Pawn) });
                mPostSuccess = AccessTools.DeclaredMethod(injT, "PostGeneSelectionSuccess", new[] { typeof(Pawn) });

                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_VqeAncientsInjector);
                int patched = 0;

                var mConfirm = AccessTools.DeclaredMethod(injT, "ConfirmInjection");
                var mCancel = AccessTools.DeclaredMethod(injT, "CancelProcess");
                mGetFilteredGenes = AccessTools.DeclaredMethod(injT, "GetFilteredGenes", new[] { typeof(Pawn), typeof(bool) });
                if (mConfirm != null) { MP.RegisterSyncMethod(mConfirm); patched++; }
                if (mCancel != null) { MP.RegisterSyncMethod(mCancel); patched++; }

                if (winInjT != null)
                {
                    var mDrawInj = AccessTools.DeclaredMethod(winInjT, "DoWindowContents");
                    if (mDrawInj != null) { h.Patch(mDrawInj, prefix: new HarmonyMethod(me, nameof(PreHostOnlyWindow)) { priority = Priority.First }); patched++; }
                }

                if (winChoiceT != null)
                {
                    fOnGenesSelected = AccessTools.Field(winChoiceT, "onGenesSelected");
                    fSelectedArchite = AccessTools.Field(winChoiceT, "selectedArchiteGene");
                    fSelectedSide = AccessTools.Field(winChoiceT, "selectedSideEffectGene");
                    var mHandle = AccessTools.DeclaredMethod(injT, "HandleSuccessOutcome", new[] { typeof(Pawn) });
                    var mDrawChoice = AccessTools.DeclaredMethod(winChoiceT, "DoWindowContents");
                    if (mHandle != null && mDrawChoice != null && fOnGenesSelected != null)
                    {
                        // Do NOT use CancelIfAnyArgNull: null archite/sideEffect selects random branch deterministically.
                        MP.RegisterSyncMethod(me, nameof(SyncGeneChoice));
                        h.Patch(mHandle, prefix: new HarmonyMethod(me, nameof(PreHandleSuccess)), finalizer: new HarmonyMethod(me, nameof(FinHandleSuccess)));
                        h.Patch(mDrawChoice, prefix: new HarmonyMethod(me, nameof(PreHostOnlyWindow)) { priority = Priority.First });
                        h.Patch(AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add)), prefix: new HarmonyMethod(me, nameof(PreInterceptGeneChoiceWindow)));
                        h.Patch(AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"), postfix: new HarmonyMethod(me, nameof(PostExposePendingChoices)));
                        h.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)), postfix: new HarmonyMethod(me, nameof(PostFinalizeRestoreChoices)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} Building_ArchogenInjector hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        // Vlad List 2 Row 69 polish: use Building_ArchogenInjector.GetFilteredGenes so prerequisite & IsValidGeneForInjection match 100%
        private static MethodInfo mGetFilteredGenes;

        [ThreadStatic] private static Building activeInjector;

        private static List<GeneDef> GetArchitePool(Building inj, Pawn pawn)
        {
            if (mGetFilteredGenes != null && inj != null && pawn != null)
            {
                if (mGetFilteredGenes.Invoke(inj, new object[] { pawn, true }) is List<GeneDef> filtered)
                    return filtered;
            }
            return DefDatabase<GeneDef>.AllDefsListForReading.Where(g => g.biostatArc > 0 && (pawn?.genes == null || !pawn.genes.HasActiveGene(g))).ToList();
        }
        [ThreadStatic] private static Pawn activePawn;

        private static List<Thing> scribeInjectors = new();
        private static List<Pawn> scribePawns = new();

        private static void PostExposePendingChoices()
        {
            if (!MP.IsInMultiplayer && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                scribeInjectors = PendingChoices.Values.Select(v => (Thing)v.injector).ToList();
                scribePawns = PendingChoices.Values.Select(v => v.pawn).ToList();
            }
            Scribe_Collections.Look(ref scribeInjectors, "MPCompat_VQEA_PendingInjectors", LookMode.Reference);
            Scribe_Collections.Look(ref scribePawns, "MPCompat_VQEA_PendingPawns", LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                PendingChoices.Clear();
                if (scribeInjectors != null && scribePawns != null)
                {
                    int n = Math.Min(scribeInjectors.Count, scribePawns.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (scribeInjectors[i] is Building b && !b.Destroyed && scribePawns[i] is Pawn p && !p.Destroyed)
                        {
                            PendingChoices[b.thingIDNumber] = (b, p, GetArchitePool(b, p));
                        }
                    }
                }
            }
        }

        private static void PostFinalizeRestoreChoices()
        {
            if (!MP.IsInMultiplayer || !MP.IsHosting || PendingChoices.Count == 0) return;
            var ctor = winChoiceT?.GetConstructor(new[] { typeof(List<GeneDef>), typeof(List<GeneDef>), typeof(Action<GeneDef, GeneDef>) });
            if (ctor == null) return;
            foreach (var kv in PendingChoices.Values.ToList())
            {
                var inj = kv.injector;
                var pawn = kv.pawn;
                if (inj == null || inj.Destroyed || pawn == null || pawn.Destroyed) continue;
                var archChoices = kv.allArchite.Take(2).ToList();
                var sideChoices = new List<GeneDef>();
                var win = ctor.Invoke(new object[] { archChoices, sideChoices, (Action<GeneDef, GeneDef>)((a, s) => SyncGeneChoice(inj, pawn, a, s)) }) as Window;
                if (win != null) Find.WindowStack?.Add(win);
            }
        }

        private static void PreHandleSuccess(Building __instance, Pawn pawn)
        {
            activeInjector = __instance;
            activePawn = pawn;
        }

        private static void FinHandleSuccess()
        {
            activeInjector = null;
            activePawn = null;
        }

        private static bool PreInterceptGeneChoiceWindow(Window window)
        {
            if (!MP.IsInMultiplayer || window == null || !winChoiceT.IsInstanceOfType(window)) return true;
            if (activeInjector == null || activePawn == null) return true;

            var inj = activeInjector;
            var pawn = activePawn;
            var origCb = fOnGenesSelected.GetValue(window) as Action<GeneDef, GeneDef>;
            var allArchite = GetArchitePool(inj, pawn);
            PendingChoices[inj.thingIDNumber] = (inj, pawn, allArchite);

            if (!MP.IsHosting) return false;

            fOnGenesSelected.SetValue(window, (Action<GeneDef, GeneDef>)((arch, side) =>
            {
                SyncGeneChoice(inj, pawn, arch, side);
            }));
            return true;
        }

        private static bool PreHostOnlyWindow(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsHosting) return true;
            __instance?.Close(false);
            return false;
        }

        private static void SyncGeneChoice(Building injector, Pawn pawn, GeneDef selectedArchite, GeneDef selectedSideEffect)
        {
            if (injector == null || injector.Destroyed || pawn == null || pawn.Destroyed || pawn.genes == null) return;
            if (!PendingChoices.TryGetValue(injector.thingIDNumber, out var entry)) return;
            PendingChoices.Remove(injector.thingIDNumber);

            if (selectedArchite != null)
            {
                pawn.genes.AddGene(selectedArchite, xenogene: true);
                fGenArchite?.SetValue(injector, selectedArchite);
            }
            else if (entry.allArchite.Any())
            {
                var g = entry.allArchite.RandomElement();
                pawn.genes.AddGene(g, xenogene: true);
                fGenArchite?.SetValue(injector, g);
            }
            if (selectedSideEffect != null)
            {
                pawn.genes.AddGene(selectedSideEffect, xenogene: true);
                fGenSide?.SetValue(injector, selectedSideEffect);
            }
            else
            {
                mAddRandSide?.Invoke(injector, new object[] { pawn });
            }
            mPostSuccess?.Invoke(injector, new object[] { pawn });
        }
    }

    // =========================================================================
    // P1 #1. Vehicle Framework (smashphil.vehicleframework)
    //        VehicleRegionDirtyer.ConsumeDirtyCells iterates ConcurrentSet<IntVec3>
    //        in CPU-core-count-dependent bucket order. Sort by (z, x) in MP.
    // =========================================================================
    [MpCompatFor("smashphil.vehicleframework")]
    internal class ProactiveW3_VehicleRegionOrder
    {
        private const string Tag = "[MPCompat - ProactiveW3 VehicleRegions] ";
        private static FieldInfo fDirtyCells;
        private static MethodInfo mClear;

        public ProactiveW3_VehicleRegionOrder(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Vehicles.VehicleRegionDirtyer");
                if (t == null) return;
                fDirtyCells = AccessTools.Field(t, "dirtyCells");
                var mConsume = AccessTools.DeclaredMethod(t, "ConsumeDirtyCells");
                if (fDirtyCells == null || mConsume == null) return;
                mClear = AccessTools.Method(fDirtyCells.FieldType, "Clear");

                MpCompat.harmony.Patch(mConsume, prefix: new HarmonyMethod(typeof(ProactiveW3_VehicleRegionOrder), nameof(PreConsumeDirtyCells)) { priority = Priority.First });
                Log.Message($"{Tag}Patched VehicleRegionDirtyer.ConsumeDirtyCells deterministic (z,x) sort.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreConsumeDirtyCells(object __instance, ref IEnumerable<IntVec3> __result)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var set = fDirtyCells.GetValue(__instance);
            if (set is not IEnumerable<KeyValuePair<IntVec3, byte>> kvps) return true;
            var list = new List<IntVec3>();
            foreach (var kv in kvps) list.Add(kv.Key);
            mClear?.Invoke(set, null);
            list.Sort((a, b) => a.z != b.z ? a.z.CompareTo(b.z) : a.x.CompareTo(b.x));
            __result = list;
            return false;
        }
    }

    // =========================================================================
    // P1 #2 & #3. CoreCLR string.GetHashCode() determinism:
    //             - CustomBaseFramework.DistrictSpec.Bauweise
    //             - ReGrowthCore.WorldGenStep_Pollution_GenerateFresh_Patch.Postfix
    // =========================================================================
    [MpCompatFor("evileyeguy.custombaseframework")]
    internal class ProactiveW3_CbfDistrictHash
    {
        private const string Tag = "[MPCompat - ProactiveW3 CBF Hash] ";

        public ProactiveW3_CbfDistrictHash(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("CustomBaseFramework.DistrictSpec");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "Bauweise");
                if (m == null) return;
                MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(Wave1PlatformDeterminism.TranspileStringGetHashCodeToStable)));
                Log.Message($"{Tag}Patched DistrictSpec.Bauweise stable string hash.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }
    }

    [MpCompatFor("regrowth.botr.core")]
    internal class ProactiveW3_ReGrowthPollutionHash
    {
        private const string Tag = "[MPCompat - ProactiveW3 ReGrowth Hash] ";

        public ProactiveW3_ReGrowthPollutionHash(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("ReGrowthCore.WorldGenStep_Pollution_GenerateFresh_Patch");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "Postfix");
                if (m == null) return;
                MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(Wave1PlatformDeterminism.TranspileStringGetHashCodeToStable)));
                Log.Message($"{Tag}Patched WorldGenStep_Pollution_GenerateFresh_Patch.Postfix stable string hash.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }
    }

    // =========================================================================
    // P1 #4. Trader Ships (automatic.traderships)
    //        QuestPart_ShipsTradeRequest.Notify_QuestSignalReceived calls
    //        MakeTraderShip(Find.CurrentMap) when requester == null.
    // =========================================================================
    [MpCompatFor("automatic.traderships")]
    internal class ProactiveW3_TraderShipsQuestMap
    {
        private const string Tag = "[MPCompat - ProactiveW3 TraderShips Quest] ";
        private static FieldInfo fInSignal, fRequester, fMap;
        private static MethodInfo mMakeShip;

        public ProactiveW3_TraderShipsQuestMap(ModContentPack mod)
        {
            try
            {
                var qpT = AccessTools.TypeByName("TraderShips.Quest.QuestPart_ShipsTradeRequest");
                var incT = AccessTools.TypeByName("TraderShips.IncidentWorkerTraderShip");
                if (qpT == null || incT == null) return;
                fInSignal = AccessTools.Field(qpT, "inSignal");
                fRequester = AccessTools.Field(qpT, "requester");
                fMap = AccessTools.Field(qpT, "map");
                mMakeShip = AccessTools.Method(incT, "MakeTraderShip", new[] { typeof(Map) });
                var mNotify = AccessTools.DeclaredMethod(qpT, "Notify_QuestSignalReceived");
                if (mNotify == null || fRequester == null || mMakeShip == null) return;

                MpCompat.harmony.Patch(mNotify, prefix: new HarmonyMethod(typeof(ProactiveW3_TraderShipsQuestMap), nameof(PreNotify)) { priority = Priority.First });
                Log.Message($"{Tag}Patched QuestPart_ShipsTradeRequest deterministic map fallback.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreNotify(object __instance, Signal signal)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var inSig = fInSignal?.GetValue(__instance) as string;
            if (signal.tag != inSig) return;
            if (fRequester.GetValue(__instance) != null) return;
            var map = (fMap?.GetValue(__instance) as Map) ?? Find.AnyPlayerHomeMap;
            if (map != null)
                fRequester.SetValue(__instance, mMakeShip.Invoke(null, new object[] { map }));
        }
    }

    // =========================================================================
    // P1 #5. Fortified Framework (aoba.framework)
    //        IncidentWorker_FieldLaunchSite.HomeMapFor returns Find.CurrentMap
    //        when parms.forced && parms.target is World.
    // =========================================================================
    [MpCompatFor("aoba.framework")]
    internal class ProactiveW3_FortifiedFieldLaunchHomeMap
    {
        private const string Tag = "[MPCompat - ProactiveW3 Fortified HomeMap] ";

        public ProactiveW3_FortifiedFieldLaunchHomeMap(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Fortified.IncidentWorker_FieldLaunchSite");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "HomeMapFor", new[] { typeof(IncidentParms) });
                if (m == null) return;
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(ProactiveW3_FortifiedFieldLaunchHomeMap), nameof(PreHomeMapFor)) { priority = Priority.First });
                Log.Message($"{Tag}Patched IncidentWorker_FieldLaunchSite.HomeMapFor deterministic World fallback.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreHomeMapFor(IncidentParms parms, ref Map __result)
        {
            if (!MP.IsInMultiplayer || parms == null) return true;
            if (parms.forced && parms.target is World)
            {
                __result = Find.AnyPlayerHomeMap;
                return false;
            }
            return true;
        }
    }

    // =========================================================================
    // P1 #7. Faction Territories 2 (jaeger972.factionterritories2)
    //        DefinitionEditorSetting / DefinitionEffects mutate definitionTuning
    //        and SiteEffectDef in place mid-session without syncing.
    // =========================================================================
    [MpCompatFor("jaeger972.factionterritories2")]
    internal class ProactiveW3_HegemonyDefEditorLock
    {
        private const string Tag = "[MPCompat - ProactiveW3 Hegemony DefEditor] ";

        public ProactiveW3_HegemonyDefEditorLock(ModContentPack mod)
        {
            try
            {
                var setT = AccessTools.TypeByName("FactionTerritories2.DefinitionEditorSetting");
                var effT = AccessTools.TypeByName("FactionTerritories2.DefinitionEffects");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_HegemonyDefEditorLock);
                int patched = 0;

                if (setT != null)
                {
                    var mDraw = AccessTools.DeclaredMethod(setT, "DrawControl");
                    if (mDraw != null) { h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First }); patched++; }
                }
                if (effT != null)
                {
                    foreach (var name in new[] { "Save", "Reset", "ResetAll" })
                    {
                        var m = AccessTools.DeclaredMethod(effT, name);
                        if (m != null) { h.Patch(m, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First }); patched++; }
                    }
                }
                Log.Message($"{Tag}Patched {patched} DefinitionEffects MP lock hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool BlockInMp() => !MP.IsInMultiplayer;
    }

    // =========================================================================
    // P1 #8. RimDark 40k Framework Core (phonicmas.rimdark.frameworkcore)
    //        ModSettingTab_CoreCustomization & ModSettingTab_CoreMain edit
    //        sim-read Core40kModSettings fields mid-session. Lock in MP.
    // =========================================================================
    [MpCompatFor("phonicmas.rimdark.frameworkcore")]
    internal class ProactiveW3_Core40kSettingsLock
    {
        private const string Tag = "[MPCompat - ProactiveW3 Core40k Settings] ";

        public ProactiveW3_Core40kSettingsLock(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_Core40kSettingsLock);
                int patched = 0;
                foreach (var tn in new[] { "Core40k.ModSettingTab_CoreCustomization", "Core40k.ModSettingTab_CoreMain" })
                {
                    var t = AccessTools.TypeByName(tn);
                    var m = t == null ? null : AccessTools.DeclaredMethod(t, "DrawTab");
                    if (m != null) { h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreLockedTab)) { priority = Priority.First }); patched++; }
                }
                Log.Message($"{Tag}Patched {patched} Core40k ModSettingTab MP lock hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreLockedTab(Rect inRect)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(inRect, "Core40k gameplay settings are locked during an active multiplayer session to prevent desyncs.");
            return false;
        }
    }

    // =========================================================================
    // P1 #9. Snap Out! (weilbyte.snapout)
    //        - Lock SOMod.DoSettingsWindowContents & Dialog_CalmingSimulator.OpenDifficultyMenu in MP
    //        - Strip per-PC Prefs.DevMode branch from SOSettings.EffectiveDifficulty in MP
    // =========================================================================
    [MpCompatFor("weilbyte.snapout")]
    internal class ProactiveW3_SnapOutSettings
    {
        private const string Tag = "[MPCompat - ProactiveW3 SnapOut] ";
        private static FieldInfo fDifficulty;
        private static MethodInfo mCalcEffDiff;

        public ProactiveW3_SnapOutSettings(ModContentPack mod)
        {
            try
            {
                var modT = AccessTools.TypeByName("SnapOut.SOMod");
                var setT = AccessTools.TypeByName("SnapOut.SOSettings");
                var simT = AccessTools.TypeByName("SnapOut.Dialog_CalmingSimulator");
                var chanceT = AccessTools.TypeByName("SnapOut.CalmingChance");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_SnapOutSettings);
                int patched = 0;

                if (modT != null)
                {
                    var mDraw = AccessTools.DeclaredMethod(modT, "DoSettingsWindowContents");
                    if (mDraw != null) { h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreLockedSettings)) { priority = Priority.First }); patched++; }
                }
                if (simT != null)
                {
                    var mMenu = AccessTools.DeclaredMethod(simT, "OpenDifficultyMenu");
                    if (mMenu != null) { h.Patch(mMenu, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First }); patched++; }
                }
                if (setT != null && chanceT != null)
                {
                    fDifficulty = AccessTools.Field(setT, "Difficulty");
                    var mEff = AccessTools.PropertyGetter(setT, "EffectiveDifficulty");
                    mCalcEffDiff = AccessTools.Method(chanceT, "EffectiveDifficulty");
                    if (fDifficulty != null && mEff != null && mCalcEffDiff != null)
                    {
                        h.Patch(mEff, prefix: new HarmonyMethod(me, nameof(PreEffectiveDifficulty)) { priority = Priority.First });
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched} SnapOut settings & DevMode determinism hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool BlockInMp() => !MP.IsInMultiplayer;

        private static bool PreLockedSettings(Rect inRect)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(inRect, "Snap Out! settings are locked during an active multiplayer session to prevent desyncs.");
            return false;
        }

        private static bool PreEffectiveDifficulty(object __instance, ref object __result)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            __result = mCalcEffDiff.Invoke(null, new[] { fDifficulty.GetValue(__instance), (object)false });
            return false;
        }
    }

    // =========================================================================
    // P1 #11. ChezhouLib (chezhou.chezhoulib.lib)
    //         Dialog_ClLevelRun buttons call Return, Reset, Abort, DraftTeam,
    //         and Level.Queue unsynced. Sync the underlying mutators + host-gate UI.
    // =========================================================================
    [MpCompatFor("chezhou.chezhoulib.lib")]
    internal class ProactiveW3_ChezhouLevelRun
    {
        private const string Tag = "[MPCompat - ProactiveW3 Chezhou LevelRun] ";
        private static Type svcT, subSvcT, compT;
        private static MethodInfo mReset, mAbort, mReturn, mQueue;
        private static bool inSync;

        public ProactiveW3_ChezhouLevelRun(ModContentPack mod)
        {
            try
            {
                svcT = AccessTools.TypeByName("ChezhouLib.CustomMission.Levels.ClLevelService");
                subSvcT = AccessTools.TypeByName("ChezhouLib.CustomMission.Levels.ClLevelSubmapService");
                compT = AccessTools.TypeByName("ChezhouLib.CustomMission.Levels.ClLevelMapComponent");
                var dlgT = AccessTools.TypeByName("ChezhouLib.CustomMission.Levels.Dialog_ClLevelRun");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_ChezhouLevelRun);
                int patched = 0;

                MP.RegisterSyncMethod(me, nameof(SyncAbort));
                MP.RegisterSyncMethod(me, nameof(SyncReset)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(me, nameof(SyncReturn));
                MP.RegisterSyncMethod(me, nameof(SyncQueue));

                if (svcT != null)
                {
                    mAbort = AccessTools.DeclaredMethod(svcT, "Abort", new[] { typeof(string) });
                    mReset = compT == null ? null : AccessTools.DeclaredMethod(svcT, "Reset", new[] { compT });
                    if (mAbort != null) { h.Patch(mAbort, prefix: new HarmonyMethod(me, nameof(PreAbort)) { priority = Priority.First }); patched++; }
                    if (mReset != null) { h.Patch(mReset, prefix: new HarmonyMethod(me, nameof(PreReset)) { priority = Priority.First }); patched++; }
                }
                if (subSvcT != null && compT != null)
                {
                    mReturn = AccessTools.DeclaredMethod(subSvcT, "Return", new[] { compT, typeof(string), compT, typeof(string) });
                    if (mReturn != null) { h.Patch(mReturn, prefix: new HarmonyMethod(me, nameof(PreReturn)) { priority = Priority.First }); patched++; }
                }
                if (compT != null)
                {
                    mQueue = AccessTools.DeclaredMethod(compT, "Queue", new[] { typeof(string), typeof(string), typeof(Pawn) });
                    if (mQueue != null) { h.Patch(mQueue, prefix: new HarmonyMethod(me, nameof(PreQueue)) { priority = Priority.First }); patched++; }
                }
                if (dlgT != null)
                {
                    var mDraft = AccessTools.DeclaredMethod(dlgT, "DraftTeam");
                    if (mDraft != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDraftMapTeam)).CancelIfAnyArgNull();
                        h.Patch(mDraft, prefix: new HarmonyMethod(me, nameof(PreDraftTeam)) { priority = Priority.First });
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched} Dialog_ClLevelRun sync hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreAbort(string instanceId)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSync) return true;
            SyncAbort(instanceId);
            return false;
        }
        private static void SyncAbort(string instanceId)
        {
            if (string.IsNullOrEmpty(instanceId) || mAbort == null) return;
            inSync = true;
            try { mAbort.Invoke(null, new object[] { instanceId }); }
            finally { inSync = false; }
        }

        private static bool PreReset(MapComponent level)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSync || level?.map == null) return true;
            SyncReset(level.map);
            return false;
        }
        private static void SyncReset(Map map)
        {
            var comp = map?.GetComponent(compT);
            if (comp == null || mReset == null) return;
            inSync = true;
            try { mReset.Invoke(null, new object[] { comp }); }
            finally { inSync = false; }
        }

        private static bool PreReturn(MapComponent room, string reason, MapComponent caller, string target)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSync || room?.map == null) return true;
            SyncReturn(room.map, reason, caller?.map?.uniqueID ?? -1, target);
            return false;
        }
        private static void SyncReturn(Map roomMap, string reason, int callerMapId, string target)
        {
            var room = roomMap?.GetComponent(compT);
            var callerMap = callerMapId >= 0 ? Find.Maps?.FirstOrDefault(m => m.uniqueID == callerMapId) : null;
            var caller = callerMap?.GetComponent(compT);
            if (room == null || mReturn == null) return;
            inSync = true;
            try { mReturn.Invoke(null, new object[] { room, reason, caller, target }); }
            finally { inSync = false; }
        }

        private static bool PreQueue(MapComponent __instance, string target, string action, Pawn actor)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || inSync || __instance?.map == null) return true;
            SyncQueue(__instance.map, target, action, actor);
            return false;
        }
        private static void SyncQueue(Map map, string target, string action, Pawn actor)
        {
            var comp = map?.GetComponent(compT);
            if (comp == null || mQueue == null) return;
            inSync = true;
            try { mQueue.Invoke(comp, new object[] { target, action, actor }); }
            finally { inSync = false; }
        }

        private static bool PreDraftTeam(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance == null) return true;
            var level = AccessTools.Property(__instance.GetType(), "Level")?.GetValue(__instance) as MapComponent;
            if (level?.map != null) SyncDraftMapTeam(level.map);
            return false;
        }
        private static void SyncDraftMapTeam(Map map)
        {
            var comp = map?.GetComponent(compT);
            if (comp == null) return;
            if (AccessTools.Property(compT, "Team")?.GetValue(comp) is IEnumerable team)
            {
                foreach (var item in team)
                {
                    var pawn = AccessTools.Property(item.GetType(), "Pawn")?.GetValue(item) as Pawn;
                    if (pawn != null && pawn.Spawned && pawn.Map == map && !pawn.Dead && pawn.drafter != null)
                        pawn.drafter.Drafted = true;
                }
            }
        }
    }

    // =========================================================================
    // P1 #13. Worldbuilder (ferny.worldbuilder)
    //         - CompAbilityEffect_OpenStoryLibrary.Apply opens on all peers
    //         - Window_StoryLibrary.ApplyDrop reorders saved worldStories unsynced
    // =========================================================================
    [MpCompatFor("ferny.worldbuilder")]
    internal class ProactiveW3_WorldbuilderStoryLibrary
    {
        private const string Tag = "[MPCompat - ProactiveW3 Worldbuilder] ";

        public ProactiveW3_WorldbuilderStoryLibrary(ModContentPack mod)
        {
            try
            {
                var abT = AccessTools.TypeByName("Worldbuilder.CompAbilityEffect_OpenStoryLibrary");
                var winT = AccessTools.TypeByName("Worldbuilder.Window_StoryLibrary");
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_WorldbuilderStoryLibrary);
                int patched = 0;

                if (abT != null)
                {
                    var mApply = AccessTools.DeclaredMethod(abT, "Apply", new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) })
                        ?? AccessTools.DeclaredMethod(abT, "Apply");
                    if (mApply != null) { h.Patch(mApply, prefix: new HarmonyMethod(me, nameof(PreApplyIssuerOnly)) { priority = Priority.First }); patched++; }
                }
                if (winT != null)
                {
                    var mDrop = AccessTools.DeclaredMethod(winT, "ApplyDrop");
                    if (mDrop != null) { h.Patch(mDrop, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First }); patched++; }
                }
                Log.Message($"{Tag}Patched {patched} Worldbuilder StoryLibrary hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreApplyIssuerOnly() => !MP.IsInMultiplayer || (MP.IsExecutingSyncCommand ? MP.IsExecutingSyncCommandIssuedBySelf : MP.IsHosting);
        private static bool BlockInMp() => !MP.IsInMultiplayer;
    }

    // =========================================================================
    // P1 #14 + Vlad List 2 Row 99. Mid-saver Saver (owlchemist.midsaversaver)
    //         Block all one-time load/tick/expose repair hooks, BodyDef_Mapper,
    //         and mod settings page in MP so host & joiner never diverge.
    // =========================================================================
    [MpCompatFor("owlchemist.midsaversaver")]
    internal class ProactiveW3_MidSaverSaver
    {
        private const string Tag = "[MPCompat - ProactiveW3 MidSaverSaver] ";

        public ProactiveW3_MidSaverSaver(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(ProactiveW3_MidSaverSaver);
                int patched = 0;

                void Block(string typeName, string methodName)
                {
                    var m = AccessTools.DeclaredMethod(typeName + ":" + methodName);
                    if (m != null)
                    {
                        h.Patch(m, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First });
                        patched++;
                    }
                }

                Block("MidsaverSaver.MidSaverSaverUtility", "CheckMissingMineables");
                Block("MidsaverSaver.RunFixesAfterGameLoads", "Postfix");
                Block("MidsaverSaver.CheckWorldObjects", "Postfix");
                Block("MidsaverSaver.Patch_ExposeThingFilter", "Postfix");
                Block("MidsaverSaver.Patch_GameConditionManager_ExposeData", "Postfix");
                // Patch_SectionAt.Prefix returns bool (Harmony prefix on MapDrawer.SectionAt); must return true so SectionAt runs!
                var mSecAt = AccessTools.DeclaredMethod("MidsaverSaver.Patch_SectionAt:Prefix");
                if (mSecAt != null)
                {
                    h.Patch(mSecAt, prefix: new HarmonyMethod(me, nameof(PreBypassBoolPrefix)) { priority = Priority.First });
                    patched++;
                }
                Block("MidsaverSaver.BodyDef_Mapper", "FinalizeInit");
                Block("MidsaverSaver.BodyDef_Mapper", "ExposeData");

                var mSettings = AccessTools.DeclaredMethod("MidsaverSaver.Mod_MidSaverSaver:DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mSettings != null)
                {
                    h.Patch(mSettings, prefix: new HarmonyMethod(me, nameof(PreSettingsLock)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched} Mid-saver Saver MP guards.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool BlockInMp() => !MP.IsInMultiplayer;
        private static bool PreBypassBoolPrefix(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = true;
            return false;
        }

        private static bool PreSettingsLock(Rect inRect)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(inRect, "Mid-saver Saver settings and one-time repairs are disabled in Multiplayer.");
            return false;
        }
    }
}
