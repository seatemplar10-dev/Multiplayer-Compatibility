using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Field v2 New C# Mods MP Guards (2026-12-26)
    //   1. senilia.bulletsounds (3806470380) — main-thread guard + isolate PlayOneShot Rand,
    //      drain ExplosionReverbDelay in MP TickManagerUpdate, and reset all static audio caches
    //   2. assssssqwww.visualtweaks (3835938747) — isolate OverlayMapComponent.Notify* &
    //      ShieldHitFleckPatches Rand, lock unsynced saved ShieldOverrideGameComponent UI mutations
    //      in MP, and reset static caches/refs
    //   3. tk421storm.hatshots (3848833161) — reset LostHeadgear & Diag static caches across loads/resyncs
    //   4. hubilie.vvegaragedoorpathingfix (3850592655) — sync manual vehicle path-rebuild gizmo + reset pendingDespawns
    // =========================================================================

    [MpCompatFor("senilia.bulletsounds")]
    internal class FieldV2BulletSounds
    {
        private const string Tag = "[MPCompat - BulletSounds] ";

        private static FieldInfo loudTailUntilTickField;
        private static FieldInfo tailBudgetLastPlayField;
        private static FieldInfo lastUiSoundTickField;
        private static FieldInfo minigunLastPlayTickField;
        private static FieldInfo smallCalLastPlayTickField;
        private static FieldInfo meleeLastTickField;
        private static FieldInfo[] reverbTickFields;
        private static FieldInfo lastReverbTickField;
        private static FieldInfo lastReverbCellField;
        private static FieldInfo ceReverbLastPlayedTickField;
        private static FieldInfo stickyContextField;
        private static FieldInfo stickyContextExpireTickField;
        private static FieldInfo diagLastSampleTickField;
        private static FieldInfo diagLastReportTickField;
        private static FieldInfo explosionDelayItemsField;
        private static MethodInfo explosionDelayTickMethod;

        public FieldV2BulletSounds(ModContentPack mod)
        {
            try
            {
                var vacType = AccessTools.TypeByName("Senilia.BulletSounds.SoundStarter_PlayOneShot_VacuumNoTail");
                if (vacType == null)
                {
                    Log.Warning(Tag + "SoundStarter_PlayOneShot_VacuumNoTail not found; skipped.");
                    return;
                }

                // Combined Priority.First guard: skip worker-thread PlayOneShot before BulletSounds runs
                // (so vanilla PlayOneShot hits its own IsInMainThread return without racing Verse.Rand),
                // and bracket main-thread execution with Rand.PushState/PopState in MP.
                var prefixMethod = AccessTools.DeclaredMethod(vacType, "Prefix", new[] { typeof(SoundDef), typeof(SoundInfo) });
                bool randWrapped = false;
                if (prefixMethod != null)
                {
                    MpCompat.harmony.Patch(
                        prefixMethod,
                        prefix: new HarmonyMethod(typeof(FieldV2BulletSounds), nameof(PreVacGuard)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(FieldV2BulletSounds), nameof(FinVacGuard)));
                    randWrapped = true;
                }
                else
                {
                    Log.Warning(Tag + "SoundStarter_PlayOneShot_VacuumNoTail.Prefix not found.");
                }

                loudTailUntilTickField = AccessTools.Field(vacType, "loudTailUntilTick");
                tailBudgetLastPlayField = AccessTools.Field(vacType, "tailBudgetLastPlay");
                lastUiSoundTickField = AccessTools.Field(vacType, "lastUiSoundTick");
                minigunLastPlayTickField = AccessTools.Field(vacType, "minigunLastPlayTick");
                smallCalLastPlayTickField = AccessTools.Field(vacType, "smallCalLastPlayTick");

                var meleeCtxType = AccessTools.TypeByName("Senilia.BulletSounds.MeleeCastContext");
                meleeLastTickField = meleeCtxType == null ? null : AccessTools.Field(meleeCtxType, "lastTick");

                var reverbType = AccessTools.TypeByName("Senilia.BulletSounds.GenExplosion_GlobalReverb");
                if (reverbType != null)
                {
                    reverbTickFields = new[]
                    {
                        AccessTools.Field(reverbType, "smallLastPlayTick"),
                        AccessTools.Field(reverbType, "midLastPlayTick"),
                        AccessTools.Field(reverbType, "heavyLastPlayTick"),
                        AccessTools.Field(reverbType, "CESmallLastPlayTick"),
                        AccessTools.Field(reverbType, "CEMidLastPlayTick"),
                        AccessTools.Field(reverbType, "CEHeavyLastPlayTick"),
                        AccessTools.Field(reverbType, "CELastPlayTick"),
                    };
                    lastReverbTickField = AccessTools.Field(reverbType, "lastReverbTick");
                    lastReverbCellField = AccessTools.Field(reverbType, "lastReverbCell");
                }

                var ceReverbType = AccessTools.TypeByName("Senilia.BulletSounds.GenExplosionCE_GlobalReverb");
                ceReverbLastPlayedTickField = ceReverbType == null ? null : AccessTools.Field(ceReverbType, "lastPlayedTick");

                var projCeType = AccessTools.TypeByName("Senilia.BulletSounds.ProjectileCEContext");
                if (projCeType != null)
                {
                    stickyContextField = AccessTools.Field(projCeType, "StickyContext");
                    stickyContextExpireTickField = AccessTools.Field(projCeType, "StickyContextExpireTick");
                }

                var diagType = AccessTools.TypeByName("Senilia.BulletSounds.SoundDiagnostics");
                if (diagType != null)
                {
                    diagLastSampleTickField = AccessTools.Field(diagType, "lastSampleTick");
                    diagLastReportTickField = AccessTools.Field(diagType, "lastReportTick");
                }

                // Multiplayer replaces TickManagerUpdate and never calls TickManager.DoSingleTick,
                // so ExplosionReverbDelay.Items would otherwise accumulate forever in MP. Drain it on
                // TickManager.TickManagerUpdate (main thread only, Rand-isolated) and clear on reset.
                bool delayPumpHooked = false;
                var delayType = AccessTools.TypeByName("Senilia.BulletSounds.ExplosionReverbDelay");
                if (delayType != null)
                {
                    explosionDelayItemsField = AccessTools.Field(delayType, "Items");
                    explosionDelayTickMethod = AccessTools.DeclaredMethod(delayType, "Tick", Type.EmptyTypes);
                    var tickMgrUpdate = AccessTools.DeclaredMethod(typeof(TickManager), nameof(TickManager.TickManagerUpdate), Type.EmptyTypes);
                    if (explosionDelayTickMethod != null && tickMgrUpdate != null)
                    {
                        MpCompat.harmony.Patch(
                            tickMgrUpdate,
                            postfix: new HarmonyMethod(typeof(FieldV2BulletSounds), nameof(PostTickManagerUpdate)));
                        delayPumpHooked = true;
                    }
                }

                Track2SMF.RegisterReset(ResetTickThrottles);
                Log.Message(Tag + $"randWrapped={randWrapped}, delayPump={delayPumpHooked}, static audio resets registered.");
            }
            catch (Exception e)
            {
                Log.Error(Tag + "init failed: " + e);
            }
        }

        private static bool PreVacGuard(out bool __state, ref bool __result)
        {
            __state = false;
            if (!MP.IsInMultiplayer)
                return true;
            if (!UnityData.IsInMainThread)
            {
                __result = true;
                return false;
            }
            Rand.PushState();
            __state = true;
            return true;
        }

        private static void FinVacGuard(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static void PostTickManagerUpdate()
        {
            if (!MP.IsInMultiplayer || !UnityData.IsInMainThread || explosionDelayTickMethod == null)
                return;
            if (explosionDelayItemsField != null
                && explosionDelayItemsField.GetValue(null) is ICollection col
                && col.Count == 0)
                return;

            Rand.PushState();
            try
            {
                explosionDelayTickMethod.Invoke(null, null);
            }
            catch
            {
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static void ResetTickThrottles()
        {
            try { loudTailUntilTickField?.SetValue(null, -1); } catch { }
            try { tailBudgetLastPlayField?.SetValue(null, -9999); } catch { }
            try { lastUiSoundTickField?.SetValue(null, -9999); } catch { }
            try { minigunLastPlayTickField?.SetValue(null, -9999); } catch { }
            try { smallCalLastPlayTickField?.SetValue(null, -9999); } catch { }
            try { meleeLastTickField?.SetValue(null, -1); } catch { }
            if (reverbTickFields != null)
            {
                for (int i = 0; i < reverbTickFields.Length; i++)
                {
                    try { reverbTickFields[i]?.SetValue(null, -9999); } catch { }
                }
            }
            try { lastReverbTickField?.SetValue(null, -9999); } catch { }
            try { lastReverbCellField?.SetValue(null, IntVec3.Invalid); } catch { }
            try { ceReverbLastPlayedTickField?.SetValue(null, -9999); } catch { }
            try { stickyContextField?.SetValue(null, null); } catch { }
            try { stickyContextExpireTickField?.SetValue(null, -1); } catch { }
            try { diagLastSampleTickField?.SetValue(null, -9999); } catch { }
            try { diagLastReportTickField?.SetValue(null, -9999); } catch { }
            Track2SMF.ClearFieldCollection(explosionDelayItemsField);
        }
    }

    [MpCompatFor("assssssqwww.visualtweaks")]
    internal class FieldV2VisualTweaks
    {
        private const string Tag = "[MPCompat - VisualTweaks] ";

        private static FieldInfo ceSpawnedThisTickField;
        private static FieldInfo ceDedupTickField;
        private static FieldInfo vacuumBreachesByMapField;
        private static FieldInfo shieldCachedGameField;
        private static FieldInfo shieldCachedCompField;
        private static FieldInfo mechSparkInstigatorField;
        private static FieldInfo buildingImpactBulletTargetField;
        private static FieldInfo repulsorImpactCompField;
        private static FieldInfo repulsorImpactProjField;
        private static FieldInfo repulsorBreakCompField;

        public FieldV2VisualTweaks(ModContentPack mod)
        {
            try
            {
                int wrapped = 0;

                // Isolate all OverlayMapComponent.Notify* visual overlay spawns (7 layers calling Rand + 5 FleckMaker.Static calls).
                var overlayType = AccessTools.TypeByName("VisualTweaks.OverlayMapComponent");
                if (overlayType != null)
                {
                    var methods = AccessTools.GetDeclaredMethods(overlayType);
                    for (int i = 0; i < methods.Count; i++)
                    {
                        var m = methods[i];
                        if (m != null && !m.IsGenericMethod && m.Name.StartsWith("Notify", StringComparison.Ordinal))
                        {
                            if (Track2SMF.PatchPushPopRandMp(m, "VisualTweaks OverlayMapComponent." + m.Name))
                                wrapped++;
                        }
                    }
                }
                else
                {
                    Log.Warning(Tag + "OverlayMapComponent not found.");
                }

                // Isolate ShieldHitFleckPatches.Static so per-client personalShieldDisableHitFlash never skips shared-RNG FleckMaker.Static.
                bool fleckGateWrapped = false;
                var fleckPatchType = AccessTools.TypeByName("VisualTweaks.ShieldHitFleckPatches");
                if (fleckPatchType != null)
                {
                    var staticGate = AccessTools.DeclaredMethod(fleckPatchType, "Static",
                        new[] { typeof(Vector3), typeof(Map), typeof(FleckDef), typeof(float), typeof(object) });
                    if (staticGate != null)
                    {
                        fleckGateWrapped = Track2SMF.PatchPushPopRandMp(staticGate, "VisualTweaks ShieldHitFleckPatches.Static");
                        if (fleckGateWrapped)
                            wrapped++;
                    }
                }

                // Block unsynced local UI mutations to saved ShieldOverrideGameComponent in MP
                // (type-scope VisualTweaksSettings remain local and unaffected).
                int overrideLocks = 0;
                var shieldOverridePatchesType = AccessTools.TypeByName("VisualTweaks.ShieldOverridePatches");
                if (shieldOverridePatchesType != null)
                {
                    var getGizmosPost = AccessTools.DeclaredMethod(shieldOverridePatchesType, "GetGizmosPostfix");
                    if (getGizmosPost != null)
                    {
                        MpCompat.harmony.Patch(getGizmosPost, prefix: new HarmonyMethod(typeof(FieldV2VisualTweaks), nameof(BlockInMultiplayer)));
                        overrideLocks++;
                    }
                    var openFor = AccessTools.DeclaredMethod(shieldOverridePatchesType, "OpenFor");
                    if (openFor != null)
                    {
                        MpCompat.harmony.Patch(openFor, prefix: new HarmonyMethod(typeof(FieldV2VisualTweaks), nameof(BlockInMultiplayer)));
                        overrideLocks++;
                    }
                }

                var shieldOverrideCompType = AccessTools.TypeByName("VisualTweaks.ShieldOverrideGameComponent");
                if (shieldOverrideCompType != null)
                {
                    var clearAll = AccessTools.DeclaredMethod(shieldOverrideCompType, "ClearAll", Type.EmptyTypes);
                    if (clearAll != null)
                    {
                        MpCompat.harmony.Patch(clearAll, prefix: new HarmonyMethod(typeof(FieldV2VisualTweaks), nameof(BlockInMultiplayer)));
                        overrideLocks++;
                    }
                    shieldCachedGameField = AccessTools.Field(shieldOverrideCompType, "cachedGame");
                    shieldCachedCompField = AccessTools.Field(shieldOverrideCompType, "cachedComponent");
                }

                var ceExpType = AccessTools.TypeByName("VisualTweaks.CombatExtendedExplosionCompat");
                if (ceExpType != null)
                {
                    ceSpawnedThisTickField = AccessTools.Field(ceExpType, "spawnedThisTick");
                    ceDedupTickField = AccessTools.Field(ceExpType, "dedupTick");
                }

                var vacType = AccessTools.TypeByName("VisualTweaks.VacuumBreaches");
                vacuumBreachesByMapField = vacType == null ? null : AccessTools.Field(vacType, "byMap");

                var mechSparkType = AccessTools.TypeByName("VisualTweaks.MechSparkPatches");
                mechSparkInstigatorField = mechSparkType == null ? null : AccessTools.Field(mechSparkType, "s_instigator");

                var bldgImpactType = AccessTools.TypeByName("VisualTweaks.BuildingImpactPatches");
                buildingImpactBulletTargetField = bldgImpactType == null ? null : AccessTools.Field(bldgImpactType, "s_bulletTarget");

                var repulsorType = AccessTools.TypeByName("VisualTweaks.VefRepulsorShieldCompat");
                if (repulsorType != null)
                {
                    repulsorImpactCompField = AccessTools.Field(repulsorType, "pendingImpactComp");
                    repulsorImpactProjField = AccessTools.Field(repulsorType, "pendingImpactProjectile");
                    repulsorBreakCompField = AccessTools.Field(repulsorType, "pendingBreakComp");
                }

                Track2SMF.RegisterReset(ClearStaticCaches);
                Log.Message(Tag + $"wrapped {wrapped} visual Rand entry points (fleckGate={fleckGateWrapped}), shieldOverrideLocks={overrideLocks}, static cache resets registered.");
            }
            catch (Exception e)
            {
                Log.Error(Tag + "init failed: " + e);
            }
        }

        private static bool BlockInMultiplayer()
        {
            return !MP.IsInMultiplayer;
        }

        private static void ClearStaticCaches()
        {
            Track2SMF.ClearFieldCollection(ceSpawnedThisTickField);
            try { ceDedupTickField?.SetValue(null, -1); } catch { }
            Track2SMF.ClearFieldCollection(vacuumBreachesByMapField);
            try { shieldCachedGameField?.SetValue(null, null); } catch { }
            try { shieldCachedCompField?.SetValue(null, null); } catch { }
            try { mechSparkInstigatorField?.SetValue(null, null); } catch { }
            try { buildingImpactBulletTargetField?.SetValue(null, null); } catch { }
            try { repulsorImpactCompField?.SetValue(null, null); } catch { }
            try { repulsorImpactProjField?.SetValue(null, null); } catch { }
            try { repulsorBreakCompField?.SetValue(null, null); } catch { }
        }
    }

    [MpCompatFor("tk421storm.hatshots")]
    internal class FieldV2Hatshots
    {
        private const string Tag = "[MPCompat - Hatshots] ";

        private static FieldInfo notedField;
        private static FieldInfo tickField;
        private static FieldInfo diagReportedField;

        public FieldV2Hatshots(ModContentPack mod)
        {
            try
            {
                var lostType = AccessTools.TypeByName("TKS_Hatshots.LostHeadgear");
                if (lostType != null)
                {
                    notedField = AccessTools.Field(lostType, "noted");
                    tickField = AccessTools.Field(lostType, "tick");
                }
                else
                {
                    Log.Warning(Tag + "TKS_Hatshots.LostHeadgear not found.");
                }

                var diagType = AccessTools.TypeByName("TKS_Hatshots.Diag");
                diagReportedField = diagType == null ? null : AccessTools.Field(diagType, "reported");

                Track2SMF.RegisterReset(ClearStaticCaches);
                Log.Message(Tag + $"static cache resets registered (noted={notedField != null}, tick={tickField != null}, diag={diagReportedField != null}).");
            }
            catch (Exception e)
            {
                Log.Error(Tag + "init failed: " + e);
            }
        }

        private static void ClearStaticCaches()
        {
            Track2SMF.ClearFieldCollection(notedField);
            try { tickField?.SetValue(null, -1); } catch { }
            Track2SMF.ClearFieldCollection(diagReportedField);
        }
    }

    [MpCompatFor("hubilie.vvegaragedoorpathingfix")]
    internal class FieldV2VveGaragePathFix
    {
        private const string Tag = "[MPCompat - VVEGaragePathFix] ";

        private static MethodInfo rebuildMethod;
        private static Type vehiclePawnType;
        private static FieldInfo pendingDespawnsField;

        public FieldV2VveGaragePathFix(ModContentPack mod)
        {
            try
            {
                var watcherType = AccessTools.TypeByName("VVEGaragePathFix.GarageDoorWatcher");
                if (watcherType == null)
                {
                    Log.Warning(Tag + "VVEGaragePathFix.GarageDoorWatcher not found; skipped.");
                    return;
                }

                vehiclePawnType = AccessTools.TypeByName("Vehicles.VehiclePawn");
                rebuildMethod = AccessTools.DeclaredMethod(watcherType, "RebuildForVehicle");
                pendingDespawnsField = AccessTools.Field(watcherType, "pendingDespawns");

                bool synced = false;
                if (rebuildMethod != null)
                {
                    var sm = MP.RegisterSyncMethod(typeof(FieldV2VveGaragePathFix), nameof(SyncRebuildForVehicle));
                    sm.CancelIfAnyArgNull();
                    MpCompat.harmony.Patch(rebuildMethod,
                        prefix: new HarmonyMethod(typeof(FieldV2VveGaragePathFix), nameof(PreRebuildForVehicle)));
                    synced = true;
                }
                else
                {
                    Log.Warning(Tag + "GarageDoorWatcher.RebuildForVehicle not found.");
                }

                Track2SMF.RegisterReset(() => Track2SMF.ClearFieldCollection(pendingDespawnsField));
                Log.Message(Tag + $"synced RebuildForVehicle={synced}, pendingDespawns reset={pendingDespawnsField != null}.");
            }
            catch (Exception e)
            {
                Log.Error(Tag + "init failed: " + e);
            }
        }

        private static bool PreRebuildForVehicle(Map __0, Pawn __1)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (__0 != null && __1 != null)
                SyncRebuildForVehicle(__0, __1);
            return false;
        }

        private static void SyncRebuildForVehicle(Map map, Pawn vehicle)
        {
            if (map == null || vehicle == null || !vehicle.Spawned || vehicle.Map != map)
                return;
            if (vehiclePawnType != null && !vehiclePawnType.IsInstanceOfType(vehicle))
                return;
            rebuildMethod?.Invoke(null, new object[] { map, vehicle });
        }
    }
}
