using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>Combat Extended (CETeam.CombatExtended) — Host-synced session settings</summary>
    /// <remarks>
    /// CombatExtended.Settings holds ~34 simulation-affecting settings (including enableCIWS and fasterRepeatShots,
    /// whose C# field initializers disagree with their ExposeData defaults, causing silent divergence between peers
    /// with vs without a saved CE config file).
    /// Fix: save Host's simulation settings in a GameComponent with forceSave:true, apply them to Controller.settings
    /// on every peer in MP (refreshing AmmoInjector if enableAmmoSystem changed), sync mid-game edits on
    /// Controller.WriteSettings(), and restore each peer's backed-up local settings on MemoryUtility.ClearAllMapsAndWorld.
    /// Visual, tooltip, debug, and boot-time autopatcher settings stay local to each PC.
    /// </remarks>
    [MpCompatFor("ceteam.combatextended")]
    public class CombatExtendedSettingsSync
    {
        private const string LogPrefix = "[MPCompat - CE SettingsSync] ";

        internal static volatile bool Active;

        internal static readonly (string name, bool defaultVal)[] BoolFieldSpecs =
        {
            ("bipodMechanics", true),                         // bit 0
            ("autosetup", true),                              // bit 1
            ("createCasingsFilth", true),                     // bit 2
            ("allowMeleeHunting", false),                     // bit 3
            ("smokeEffects", true),                           // bit 4
            ("mergeExplosions", true),                        // bit 5
            ("turretsBreakShields", true),                    // bit 6
            ("partialstats", true),                           // bit 7
            ("requireArtilleryMarkerForOffMapArtillery", true), // bit 8
            ("enableArcOfFire", false),                       // bit 9
            ("enableCIWS", true),                             // bit 10 (ExposeData default=true, field init=false)
            ("fragmentsFromWalls", false),                    // bit 11
            ("fragmentsFromWallsReflected", false),           // bit 12
            ("midBurstRetarget", true),                       // bit 13
            ("fasterRepeatShots", false),                     // bit 14 (ExposeData default=false, field init=true)
            ("suppressionCausesRunning", true),               // bit 15
            ("variedHumanHeight", false),                     // bit 16
            ("enableAmmoSystem", true),                       // bit 17
            ("autoReloadOnChangeAmmo", true),                 // bit 18
            ("autoTakeAmmo", true),                           // bit 19
            ("reuseNeolithicProjectiles", true),              // bit 20
            ("forbiddenNeolithicProjectiles", true),          // bit 21
            ("realisticCookOff", true),                       // bit 22
            ("stuckArrowsAsFlecks", true),                    // bit 23
            ("patchArmorDamage", true),                       // bit 24
            ("hitRandomVehicleComponents", true),             // bit 25
            ("fragmentsFromVehicles", false),                 // bit 26
        };

        private const int EnableAmmoSystemBit = 17;

        internal struct SettingsSnapshot
        {
            public long boolBits;
            public int opportunisticReloadMode;
            public int secondsAfterFightToOpportunisticReload;
            public float opportunisticReloadSafeDistance;
            public float fragmentsFromWallsIntensity;
            public float explosionPenMultiplier;
            public float explosionFalloffFactor;
            public float medicineSearchRadius;

            public static SettingsSnapshot Defaults()
            {
                long bits = 0;
                for (int i = 0; i < BoolFieldSpecs.Length; i++)
                {
                    if (BoolFieldSpecs[i].defaultVal)
                        bits |= 1L << i;
                }
                return new SettingsSnapshot
                {
                    boolBits = bits,
                    opportunisticReloadMode = 2, // OpportunisticReloadMode.Any
                    secondsAfterFightToOpportunisticReload = 5,
                    opportunisticReloadSafeDistance = 12.9f,
                    fragmentsFromWallsIntensity = 1f,
                    explosionPenMultiplier = 1f,
                    explosionFalloffFactor = 1f,
                    medicineSearchRadius = 5f,
                };
            }

            public bool EqualsSnapshot(in SettingsSnapshot other)
                => boolBits == other.boolBits
                   && opportunisticReloadMode == other.opportunisticReloadMode
                   && secondsAfterFightToOpportunisticReload == other.secondsAfterFightToOpportunisticReload
                   && opportunisticReloadSafeDistance == other.opportunisticReloadSafeDistance
                   && fragmentsFromWallsIntensity == other.fragmentsFromWallsIntensity
                   && explosionPenMultiplier == other.explosionPenMultiplier
                   && explosionFalloffFactor == other.explosionFalloffFactor
                   && medicineSearchRadius == other.medicineSearchRadius;
        }

        private static FieldInfo controllerSettingsField;
        private static FieldInfo[] boolFields;
        private static Type reloadModeEnumType;
        private static FieldInfo reloadModeField;
        private static FieldInfo secondsAfterFightField;
        private static FieldInfo reloadSafeDistField;
        private static FieldInfo wallFragIntensityField;
        private static FieldInfo explosionPenMultField;
        private static FieldInfo explosionFalloffField;
        private static FieldInfo medicineSearchRadiusField;
        private static FieldInfo lastAmmoSystemStatusField;

        private static MethodInfo ammoInjectorInjectM;
        private static MethodInfo ammoInjectorCaliberRecipesM;

        private static bool localBackupSaved;
        private static SettingsSnapshot localBackup;
        private static bool inClientSettingsUi;
        private static bool errorLogged;

        private struct SwapState
        {
            public bool swapped;
            public SettingsSnapshot simSnap;
        }

        public CombatExtendedSettingsSync(ModContentPack mod)
        {
            var controllerType = AccessTools.TypeByName("CombatExtended.Controller");
            var settingsType = AccessTools.TypeByName("CombatExtended.Settings");
            reloadModeEnumType = AccessTools.TypeByName("CombatExtended.OpportunisticReloadMode");

            if (controllerType == null || settingsType == null)
            {
                Log.Warning(LogPrefix + "CombatExtended.Controller or Settings not found, settings sync skipped");
                return;
            }

            controllerSettingsField = AccessTools.DeclaredField(controllerType, "settings");
            if (controllerSettingsField == null)
            {
                Log.Warning(LogPrefix + "CombatExtended.Controller.settings field not found, settings sync skipped");
                return;
            }

            boolFields = new FieldInfo[BoolFieldSpecs.Length];
            int resolvedCount = 0;
            for (int i = 0; i < BoolFieldSpecs.Length; i++)
            {
                var f = AccessTools.DeclaredField(settingsType, BoolFieldSpecs[i].name);
                if (f != null && f.FieldType == typeof(bool))
                {
                    boolFields[i] = f;
                    resolvedCount++;
                }
            }

            reloadModeField = AccessTools.DeclaredField(settingsType, "opportunisticReloadMode");
            secondsAfterFightField = AccessTools.DeclaredField(settingsType, "secondsAfterFightToOpportunisticReload");
            reloadSafeDistField = AccessTools.DeclaredField(settingsType, "opportunisticReloadSafeDistance");
            wallFragIntensityField = AccessTools.DeclaredField(settingsType, "fragmentsFromWallsIntensity");
            explosionPenMultField = AccessTools.DeclaredField(settingsType, "explosionPenMultiplier");
            explosionFalloffField = AccessTools.DeclaredField(settingsType, "explosionFalloffFactor");
            medicineSearchRadiusField = AccessTools.DeclaredField(settingsType, "medicineSearchRadius");
            lastAmmoSystemStatusField = AccessTools.DeclaredField(settingsType, "lastAmmoSystemStatus");

            if (reloadModeField != null) resolvedCount++;
            if (secondsAfterFightField != null) resolvedCount++;
            if (reloadSafeDistField != null) resolvedCount++;
            if (wallFragIntensityField != null) resolvedCount++;
            if (explosionPenMultField != null) resolvedCount++;
            if (explosionFalloffField != null) resolvedCount++;
            if (medicineSearchRadiusField != null) resolvedCount++;

            var ammoInjectorType = AccessTools.TypeByName("CombatExtended.AmmoInjector");
            if (ammoInjectorType != null)
            {
                ammoInjectorInjectM = AccessTools.DeclaredMethod(ammoInjectorType, "Inject", Type.EmptyTypes);
                ammoInjectorCaliberRecipesM = AccessTools.DeclaredMethod(ammoInjectorType, "AddRemoveCaliberFromGunRecipes", Type.EmptyTypes);
            }

            var h = MpCompat.harmony;
            var self = typeof(CombatExtendedSettingsSync);

            var doSettingsUi = AccessTools.DeclaredMethod(controllerType, "DoSettingsWindowContents", new[] { typeof(Rect) });
            if (doSettingsUi != null)
                h.Patch(doSettingsUi,
                    prefix: new HarmonyMethod(self, nameof(PreDoSettingsWindowContents)),
                    finalizer: new HarmonyMethod(self, nameof(FinDoSettingsWindowContents)));

            var ammoStatusChanged = AccessTools.DeclaredMethod(settingsType, "LastAmmoSystemStatusChanged", Type.EmptyTypes);
            if (ammoStatusChanged != null)
                h.Patch(ammoStatusChanged, prefix: new HarmonyMethod(self, nameof(PreLastAmmoSystemStatusChanged)));

            var writeSettings = AccessTools.DeclaredMethod(controllerType, "WriteSettings", Type.EmptyTypes)
                                ?? AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings), Type.EmptyTypes);
            if (writeSettings != null)
                h.Patch(writeSettings,
                    prefix: new HarmonyMethod(self, nameof(PreWriteSettings)),
                    finalizer: new HarmonyMethod(self, nameof(FinWriteSettings)));

            var clearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, prefix: new HarmonyMethod(self, nameof(PreClearAllMapsAndWorld)));

            MP.RegisterSyncMethod(self, nameof(SyncedSetSettings));

            Active = true;
            Log.Message($"{LogPrefix}host-synced session settings active for {resolvedCount} Combat Extended simulation field(s)");
        }

        internal static bool TryReadFromSettings(out SettingsSnapshot snap)
        {
            snap = SettingsSnapshot.Defaults();
            object s = controllerSettingsField?.GetValue(null);
            if (s == null)
                return false;

            long bits = 0;
            for (int i = 0; i < boolFields.Length; i++)
            {
                var f = boolFields[i];
                bool val = f != null ? (bool)f.GetValue(s) : BoolFieldSpecs[i].defaultVal;
                if (val)
                    bits |= 1L << i;
            }
            snap.boolBits = bits;

            if (reloadModeField != null)
                snap.opportunisticReloadMode = Convert.ToInt32(reloadModeField.GetValue(s));
            if (secondsAfterFightField != null)
                snap.secondsAfterFightToOpportunisticReload = (int)secondsAfterFightField.GetValue(s);
            if (reloadSafeDistField != null)
                snap.opportunisticReloadSafeDistance = (float)reloadSafeDistField.GetValue(s);
            if (wallFragIntensityField != null)
                snap.fragmentsFromWallsIntensity = (float)wallFragIntensityField.GetValue(s);
            if (explosionPenMultField != null)
                snap.explosionPenMultiplier = (float)explosionPenMultField.GetValue(s);
            if (explosionFalloffField != null)
                snap.explosionFalloffFactor = (float)explosionFalloffField.GetValue(s);
            if (medicineSearchRadiusField != null)
                snap.medicineSearchRadius = (float)medicineSearchRadiusField.GetValue(s);

            return true;
        }

        internal static void ApplyToSettings(in SettingsSnapshot snap, bool saveLocalBackupIfNeeded, bool refreshAmmoInjector = true)
        {
            object s = controllerSettingsField?.GetValue(null);
            if (s == null)
                return;

            if (saveLocalBackupIfNeeded && !localBackupSaved && TryReadFromSettings(out var current))
            {
                localBackup = current;
                localBackupSaved = true;
            }

            bool prevAmmoEnabled = boolFields[EnableAmmoSystemBit] != null && (bool)boolFields[EnableAmmoSystemBit].GetValue(s);

            for (int i = 0; i < boolFields.Length; i++)
            {
                var f = boolFields[i];
                if (f != null)
                    f.SetValue(s, (snap.boolBits & (1L << i)) != 0);
            }

            if (reloadModeField != null && reloadModeEnumType != null)
                reloadModeField.SetValue(s, Enum.ToObject(reloadModeEnumType, snap.opportunisticReloadMode));
            if (secondsAfterFightField != null)
                secondsAfterFightField.SetValue(s, snap.secondsAfterFightToOpportunisticReload);
            if (reloadSafeDistField != null)
                reloadSafeDistField.SetValue(s, snap.opportunisticReloadSafeDistance);
            if (wallFragIntensityField != null)
                wallFragIntensityField.SetValue(s, snap.fragmentsFromWallsIntensity);
            if (explosionPenMultField != null)
                explosionPenMultField.SetValue(s, snap.explosionPenMultiplier);
            if (explosionFalloffField != null)
                explosionFalloffField.SetValue(s, snap.explosionFalloffFactor);
            if (medicineSearchRadiusField != null)
                medicineSearchRadiusField.SetValue(s, snap.medicineSearchRadius);

            bool newAmmoEnabled = (snap.boolBits & (1L << EnableAmmoSystemBit)) != 0;
            if (lastAmmoSystemStatusField != null)
                lastAmmoSystemStatusField.SetValue(s, newAmmoEnabled);

            if (refreshAmmoInjector && prevAmmoEnabled != newAmmoEnabled)
            {
                try
                {
                    ammoInjectorInjectM?.Invoke(null, null);
                    ammoInjectorCaliberRecipesM?.Invoke(null, null);
                }
                catch (Exception e)
                {
                    LogErrorOnce("AmmoInjector refresh", e);
                }
            }
        }

        private static void PreClearAllMapsAndWorld()
        {
            CombatExtendedSyncedSettings.Instance = null;
            inClientSettingsUi = false;
            if (!localBackupSaved)
                return;

            try
            {
                ApplyToSettings(in localBackup, saveLocalBackupIfNeeded: false);
            }
            catch (Exception e)
            {
                LogErrorOnce("restore local settings on ClearAllMapsAndWorld", e);
            }
            finally
            {
                localBackupSaved = false;
            }
        }

        private static bool IsCeController(Mod instance)
            => instance == null || instance.GetType().FullName == "CombatExtended.Controller";

        private static void PreDoSettingsWindowContents(Mod __instance, out SwapState __state)
        {
            __state = default;
            try
            {
                if (!Active || Current.Game == null || !MP.IsInMultiplayer || MP.IsHosting || !localBackupSaved)
                    return;
                if (!IsCeController(__instance))
                    return;
                if (!TryReadFromSettings(out var simSnap))
                    return;

                ApplyToSettings(in localBackup, saveLocalBackupIfNeeded: false, refreshAmmoInjector: false);
                inClientSettingsUi = true;
                __state = new SwapState { swapped = true, simSnap = simSnap };
            }
            catch (Exception e)
            {
                inClientSettingsUi = false;
                LogErrorOnce("PreDoSettingsWindowContents", e);
            }
        }

        private static Exception FinDoSettingsWindowContents(SwapState __state, Exception __exception)
        {
            if (!__state.swapped)
                return __exception;

            inClientSettingsUi = false;
            try
            {
                if (TryReadFromSettings(out var editedLocal))
                    localBackup = editedLocal;
                ApplyToSettings(in __state.simSnap, saveLocalBackupIfNeeded: false, refreshAmmoInjector: false);
            }
            catch (Exception e)
            {
                LogErrorOnce("FinDoSettingsWindowContents", e);
            }
            return __exception;
        }

        private static bool PreLastAmmoSystemStatusChanged(object __instance)
        {
            if (!inClientSettingsUi)
                return true;

            if (__instance != null && lastAmmoSystemStatusField != null && boolFields?[EnableAmmoSystemBit] != null)
                lastAmmoSystemStatusField.SetValue(__instance, (bool)boolFields[EnableAmmoSystemBit].GetValue(__instance));
            return false;
        }

        private static void PreWriteSettings(Mod __instance, out SwapState __state)
        {
            __state = default;
            try
            {
                if (!Active || Current.Game == null || !MP.IsInMultiplayer || MP.IsHosting || !localBackupSaved)
                    return;
                if (!IsCeController(__instance))
                    return;
                if (!TryReadFromSettings(out var simSnap))
                    return;

                // Connected MP client: write the client's own localBackup sim settings to disk XML,
                // never the Host's synced session settings.
                ApplyToSettings(in localBackup, saveLocalBackupIfNeeded: false, refreshAmmoInjector: false);
                __state = new SwapState { swapped = true, simSnap = simSnap };
            }
            catch (Exception e)
            {
                LogErrorOnce("PreWriteSettings", e);
            }
        }

        private static Exception FinWriteSettings(Mod __instance, SwapState __state, Exception __exception)
        {
            try
            {
                if (__state.swapped)
                {
                    ApplyToSettings(in __state.simSnap, saveLocalBackupIfNeeded: false, refreshAmmoInjector: false);
                    return __exception;
                }

                if (!Active || Current.Game == null)
                    return __exception;
                if (!IsCeController(__instance))
                    return __exception;

                var synced = CombatExtendedSyncedSettings.Instance;
                if (!MP.IsInMultiplayer)
                {
                    synced?.CaptureLocal();
                    return __exception;
                }

                // Connected MP clients never overwrite localBackup with Host's synced settings or push session settings.
                if (!MP.IsHosting)
                    return __exception;

                if (!TryReadFromSettings(out var current))
                    return __exception;

                if (synced != null && synced.captured && synced.ToSnapshot().EqualsSnapshot(in current))
                    return __exception;

                // Host intentionally changed CE sim settings in MP: update backup and broadcast to peers.
                localBackup = current;
                localBackupSaved = true;

                if (!MP.InInterface || synced == null)
                    return __exception;

                SyncedSetSettings(
                    current.boolBits,
                    current.opportunisticReloadMode,
                    current.secondsAfterFightToOpportunisticReload,
                    current.opportunisticReloadSafeDistance,
                    current.fragmentsFromWallsIntensity,
                    current.explosionPenMultiplier,
                    current.explosionFalloffFactor,
                    current.medicineSearchRadius);
            }
            catch (Exception e)
            {
                LogErrorOnce("FinWriteSettings", e);
            }
            return __exception;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncedSetSettings(
            long boolBits,
            int opportunisticReloadMode,
            int secondsAfterFightToOpportunisticReload,
            float opportunisticReloadSafeDistance,
            float fragmentsFromWallsIntensity,
            float explosionPenMultiplier,
            float explosionFalloffFactor,
            float medicineSearchRadius)
        {
            var synced = CombatExtendedSyncedSettings.Instance;
            if (synced == null)
                return;

            var snap = new SettingsSnapshot
            {
                boolBits = boolBits,
                opportunisticReloadMode = opportunisticReloadMode,
                secondsAfterFightToOpportunisticReload = secondsAfterFightToOpportunisticReload,
                opportunisticReloadSafeDistance = opportunisticReloadSafeDistance,
                fragmentsFromWallsIntensity = fragmentsFromWallsIntensity,
                explosionPenMultiplier = explosionPenMultiplier,
                explosionFalloffFactor = explosionFalloffFactor,
                medicineSearchRadius = medicineSearchRadius,
            };

            synced.ApplySnapshot(in snap);
            synced.captured = true;
            ApplyToSettings(in snap, saveLocalBackupIfNeeded: true);
        }

        private static void LogErrorOnce(string context, Exception e)
        {
            if (errorLogged)
                return;
            errorLogged = true;
            Log.Error($"{LogPrefix}{context} failed: {e}");
        }
    }

    /// <summary>Host-synced Combat Extended simulation settings saved with the game. Inert unless Combat Extended is loaded.</summary>
    public class CombatExtendedSyncedSettings : GameComponent
    {
        public static CombatExtendedSyncedSettings Instance;

        public bool captured;
        private readonly bool[] boolVals;
        private int opportunisticReloadMode = 2;
        private int secondsAfterFightToOpportunisticReload = 5;
        private float opportunisticReloadSafeDistance = 12.9f;
        private float fragmentsFromWallsIntensity = 1f;
        private float explosionPenMultiplier = 1f;
        private float explosionFalloffFactor = 1f;
        private float medicineSearchRadius = 5f;

        public CombatExtendedSyncedSettings(Game game)
        {
            var specs = CombatExtendedSettingsSync.BoolFieldSpecs;
            boolVals = new bool[specs.Length];
            for (int i = 0; i < specs.Length; i++)
                boolVals[i] = specs[i].defaultVal;
        }

        internal CombatExtendedSettingsSync.SettingsSnapshot ToSnapshot()
        {
            long bits = 0;
            for (int i = 0; i < boolVals.Length; i++)
            {
                if (boolVals[i])
                    bits |= 1L << i;
            }
            return new CombatExtendedSettingsSync.SettingsSnapshot
            {
                boolBits = bits,
                opportunisticReloadMode = opportunisticReloadMode,
                secondsAfterFightToOpportunisticReload = secondsAfterFightToOpportunisticReload,
                opportunisticReloadSafeDistance = opportunisticReloadSafeDistance,
                fragmentsFromWallsIntensity = fragmentsFromWallsIntensity,
                explosionPenMultiplier = explosionPenMultiplier,
                explosionFalloffFactor = explosionFalloffFactor,
                medicineSearchRadius = medicineSearchRadius,
            };
        }

        internal void ApplySnapshot(in CombatExtendedSettingsSync.SettingsSnapshot snap)
        {
            for (int i = 0; i < boolVals.Length; i++)
                boolVals[i] = (snap.boolBits & (1L << i)) != 0;
            opportunisticReloadMode = snap.opportunisticReloadMode;
            secondsAfterFightToOpportunisticReload = snap.secondsAfterFightToOpportunisticReload;
            opportunisticReloadSafeDistance = snap.opportunisticReloadSafeDistance;
            fragmentsFromWallsIntensity = snap.fragmentsFromWallsIntensity;
            explosionPenMultiplier = snap.explosionPenMultiplier;
            explosionFalloffFactor = snap.explosionFalloffFactor;
            medicineSearchRadius = snap.medicineSearchRadius;
        }

        public void CaptureLocal()
        {
            if (!CombatExtendedSettingsSync.TryReadFromSettings(out var snap))
                return;
            ApplySnapshot(in snap);
            captured = true;
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            Instance = this;
            if (!CombatExtendedSettingsSync.Active)
                return;

            if (!MP.IsInMultiplayer || (!captured && MP.IsHosting))
            {
                CaptureLocal();
            }
            else if (!captured)
            {
                captured = true;
                Log.Message("[MPCompat - CE SettingsSync] no saved CE settings in this MP save, applying deterministic CE defaults on every peer");
            }

            if (MP.IsInMultiplayer && captured)
            {
                var snap = ToSnapshot();
                CombatExtendedSettingsSync.ApplyToSettings(in snap, saveLocalBackupIfNeeded: true);
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            if (!CombatExtendedSettingsSync.Active)
                return;

            Scribe_Values.Look(ref captured, "captured", false, true);
            var specs = CombatExtendedSettingsSync.BoolFieldSpecs;
            for (int i = 0; i < specs.Length; i++)
            {
                bool v = boolVals[i];
                Scribe_Values.Look(ref v, specs[i].name, specs[i].defaultVal, true);
                boolVals[i] = v;
            }
            Scribe_Values.Look(ref opportunisticReloadMode, "opportunisticReloadMode", 2, true);
            Scribe_Values.Look(ref secondsAfterFightToOpportunisticReload, "secondsAfterFightToOpportunisticReload", 5, true);
            Scribe_Values.Look(ref opportunisticReloadSafeDistance, "opportunisticReloadSafeDistance", 12.9f, true);
            Scribe_Values.Look(ref fragmentsFromWallsIntensity, "fragmentsFromWallsIntensity", 1f, true);
            Scribe_Values.Look(ref explosionPenMultiplier, "explosionPenMultiplier", 1f, true);
            Scribe_Values.Look(ref explosionFalloffFactor, "explosionFalloffFactor", 1f, true);
            Scribe_Values.Look(ref medicineSearchRadius, "medicineSearchRadius", 5f, true);
        }
    }
}
